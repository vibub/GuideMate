using System.IO.Compression;
using System.Text.Json;

namespace GuideMate.Core;

public static partial class BuiltInMapAssets
{
    private const string MultiMapManifestFile = "maps-v1.json";
    private const string MoonKeypoints = "MoonCanon_0_1024_SIFT.kp.bin";
    private const string MoonDescriptors = "MoonCanon_0_1024_SIFT.mat.png";
    private static readonly MapAsset MoonMap = new("MoonCanon", "霜月", 17 * 1024, 9 * 1024, MoonKeypoints, MoonDescriptors);

    private static readonly (string Id, string Name, string Image, bool Optional)[] SceneImages =
    [
        ("TempleOfSpace", "空之神殿", "TempleOfSpace/TempleOfSpace_0_1024.png", false),
        ("TheChasm", "层岩巨渊·地下矿区", "TheChasm/TheChasm_0_1024.png", false),
        ("Enkanomiya", "渊下宫", "Enkanomiya/Enkanomiya_0_1024.png", false),
        ("SeaOfBygoneEras", "旧日之海", "SeaOfBygoneEras/SeaOfBygoneEras_0_1024.png", false),
        ("SeaOfBygoneEras/-1", "旧日之海·地下 1 层", "SeaOfBygoneEras/SeaOfBygoneEras_-1_1024.webp", true),
        ("SeaOfBygoneEras/-2", "旧日之海·地下 2 层", "SeaOfBygoneEras/SeaOfBygoneEras_-2_1024.webp", true),
        ("AncientSacredMountain", "远古圣山", "AncientSacredMountain/AncientSacredMountain_0_1024.png", false),
        ("AncientSacredMountain/-1", "远古圣山·地下 1 层", "AncientSacredMountain/AncientSacredMountain_-1_1024.webp", true)
    ];

    private sealed record MapLayer(string LayerId, string Name);
    private sealed record MultiMapManifest(MapAsset[] Maps, Dictionary<string, string> Hashes);

    public static Task DownloadMultiMapUpdateAsync(string dataPath, MapUpdate update,
        Func<string, IReadOnlyList<MapAssetSource>, CancellationToken, IReadOnlyList<MapAsset>> buildAssets,
        IProgress<string>? progress, CancellationToken cancellationToken)
        => DownloadVerifiedUpdateAsync(dataPath, update, async (archive, staging) =>
        {
            IReadOnlyList<MapAssetSource> sources;
            using (var zip = ZipFile.OpenRead(archive))
                sources = await ExtractMapsAsync(zip, staging, cancellationToken).ConfigureAwait(false);
            progress?.Report($"正在建立并验证地图特征 · {sources.Count} 张底图…");
            var maps = (await Task.Run(() => buildAssets(staging, sources, cancellationToken), cancellationToken)
                .ConfigureAwait(false)).ToArray();
            var installed = maps.Select(map => map.Id).ToHashSet(StringComparer.Ordinal);
            if (sources.Any(source => !source.Optional && !installed.Contains(source.Id)) || !HasLayerMaps(maps))
                throw new InvalidDataException("地图包缺少可定位的地图或分层。");

            foreach (var source in sources)
                if (source.ImagePath != null) File.Delete(Path.Combine(staging, source.ImagePath));

            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var relativePath in GetMapFiles(maps))
                hashes.Add(relativePath, await HashFeatureAsync(ResolveCacheFile(staging, relativePath), cancellationToken)
                    .ConfigureAwait(false));
            var manifest = new MultiMapManifest(maps, hashes);
            await File.WriteAllTextAsync(Path.Combine(staging, MultiMapManifestFile), JsonSerializer.Serialize(manifest),
                cancellationToken).ConfigureAwait(false);
        }, progress, cancellationToken);

    private static async Task<IReadOnlyList<MapAssetSource>> ExtractMapsAsync(ZipArchive zip, string staging,
        CancellationToken cancellationToken)
    {
        var sources = new List<MapAssetSource>();
        foreach (var asset in new[] { SurfaceMap, MoonMap })
        {
            await ExtractMapEntryAsync(zip, $"{asset.Id}/{asset.KeypointsPath}", Path.Combine(staging, asset.KeypointsPath),
                cancellationToken).ConfigureAwait(false);
            await ExtractMapEntryAsync(zip, $"{asset.Id}/{asset.DescriptorsPath}", Path.Combine(staging, asset.DescriptorsPath),
                cancellationToken).ConfigureAwait(false);
            sources.Add(new(asset.Id, asset.Name, asset.Width, asset.Height, asset.KeypointsPath, asset.DescriptorsPath, null));
        }

        async Task ExtractImageAsync(string id, string name, string image, bool optional)
        {
            var sourcePath = $"source-{sources.Count}{Path.GetExtension(image)}";
            await ExtractMapEntryAsync(zip, image, Path.Combine(staging, sourcePath), cancellationToken).ConfigureAwait(false);
            sources.Add(new(id, name, 0, 0, null, null, sourcePath, optional));
        }

        foreach (var (id, name, image, optional) in SceneImages)
            if (!optional || zip.GetEntry(MapArchivePrefix + image) != null)
                await ExtractImageAsync(id, name, image, optional).ConfigureAwait(false);

        const string teyvatPrefix = MapArchivePrefix + "Teyvat/";
        var catalogs = zip.Entries.Where(entry => entry.FullName.StartsWith(teyvatPrefix, StringComparison.Ordinal)
            && (entry.Name == "template_match_studio_layers.json"
                || (entry.Name.StartsWith("layer_map_", StringComparison.Ordinal) && entry.Name.EndsWith("_info.json", StringComparison.Ordinal))
                || entry.Name == "layer_map_info_liyue.json"))
            .OrderByDescending(entry => entry.Name == "template_match_studio_layers.json")
            .ThenBy(entry => entry.Name, StringComparer.Ordinal);
        var layers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var catalog in catalogs)
        {
            await using var input = catalog.Open();
            var records = await JsonSerializer.DeserializeAsync<MapLayer[]>(input, cancellationToken: cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidDataException("地图包分层目录为空。");
            foreach (var (layerId, name) in records)
            {
                if (string.IsNullOrEmpty(layerId) || !layerId.StartsWith("LayeredMap_", StringComparison.Ordinal)
                    || layerId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) || !layers.Add(layerId)) continue;
                // 上游灰度分层是定位底图，彩色文件通常是缩小的预览图。
                var gray = $"Teyvat/{layerId}_gray.webp";
                var image = zip.GetEntry(MapArchivePrefix + gray) != null ? gray : $"Teyvat/{layerId}_color.webp";
                if (zip.GetEntry(MapArchivePrefix + image) != null)
                    await ExtractImageAsync($"Teyvat/{layerId}", string.IsNullOrWhiteSpace(name) ? layerId : name,
                        image, optional: true).ConfigureAwait(false);
            }
        }
        return sources;
    }

    private static async Task<MapAsset[]?> ReadCachedMultiMapsAsync(string directory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, MultiMapManifestFile);
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            var manifest = await JsonSerializer.DeserializeAsync<MultiMapManifest>(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (manifest?.Maps == null || manifest.Hashes == null) return null;
            var maps = manifest.Maps;
            if (maps.Any(map => map == null || string.IsNullOrWhiteSpace(map.Id) || string.IsNullOrWhiteSpace(map.Name)
                || string.IsNullOrWhiteSpace(map.KeypointsPath) || string.IsNullOrWhiteSpace(map.DescriptorsPath)
                || map.Width <= 0 || map.Height <= 0)) return null;
            var ids = maps.Select(map => map.Id).ToHashSet(StringComparer.Ordinal);
            if (ids.Count != maps.Length || !ids.Contains(SurfaceMap.Id) || !ids.Contains(MoonMap.Id) || !HasLayerMaps(maps)
                || SceneImages.Any(scene => !scene.Optional && !ids.Contains(scene.Id))) return null;
            var files = GetMapFiles(maps);
            if (files.Length != manifest.Hashes.Count) return null;
            foreach (var name in files)
                if (!manifest.Hashes.TryGetValue(name, out var hash)
                    || !await MatchesAsync(ResolveCacheFile(directory, name), hash, cancellationToken).ConfigureAwait(false))
                    return null;
            return maps;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool HasLayerMaps(IEnumerable<MapAsset> maps)
        => maps.Any(map => map.Id.StartsWith("Teyvat/", StringComparison.Ordinal));

    private static string[] GetMapFiles(IEnumerable<MapAsset> maps)
        => maps.SelectMany(map => new[] { map.KeypointsPath, map.DescriptorsPath, map.SearchDescriptorsPath, map.SearchPointsPath })
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string ResolveCacheFile(string directory, string relativePath)
    {
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(relativePath, root);
        if (Path.IsPathRooted(relativePath) || !fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("地图缓存路径无效。");
        return fullPath;
    }
}
