using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;
using System.Diagnostics;
using System.Security.Cryptography;

internal static class BetterGiMapUpdateChecks
{
    public static async Task RunAsync(string? retainedDirectory = null)
    {
        var root = retainedDirectory == null
            ? Path.Combine(Path.GetTempPath(), "GuideMate-map-update-test-" + Guid.NewGuid().ToString("N"))
            : Path.GetFullPath(retainedDirectory);
        if (Directory.Exists(root)) throw new IOException("地图资源测试需要尚未存在的独立目录。");
        var completed = false;
        try
        {
            var legacyVersion = new Version(1, 0, 28);
            var update = await BuiltInMapAssets.CheckForUpdateAsync(legacyVersion, default, installMultiMap: true)
                ?? throw new Exception("NuGet 未返回可安装多地图资源的正式地图包。");
            Check(update.Version >= legacyVersion, "可从同版本或更新的 NuGet 地图包补装多地图资源");
            Check(await BuiltInMapAssets.CheckForUpdateAsync(update.Version, default) == null, "同版本不会提示重复下载");

            var baseline = await BuiltInMapAssets.EnsureAsync(root, null, default);
            Check((await BuiltInMapAssets.FindCachedAsync(root, default))?.Directory == baseline,
                "现有基础地图可继续离线读取");
            var resources = Path.Combine(root, "MapResources");
            var legacy = Path.Combine(resources, $"BetterGI-{update.Version}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(legacy);
            var hashes = new List<string>();
            foreach (var name in new[] { BuiltInMapAssets.KeypointsFile, BuiltInMapAssets.DescriptorsFile })
            {
                var file = Path.Combine(legacy, name);
                File.Copy(Path.Combine(baseline, name), file);
                await using var input = File.OpenRead(file);
                hashes.Add(Convert.ToHexString(await SHA256.HashDataAsync(input)));
            }
            await File.WriteAllLinesAsync(Path.Combine(legacy, "features.sha256"), hashes);
            var oldCache = await BuiltInMapAssets.FindCachedAsync(root, default)
                ?? throw new Exception("未找到旧版地表缓存");
            Check(!oldCache.HasMultipleMaps && oldCache.Directory == legacy, "同版本旧格式缓存只有提瓦特地表");

            var existing = Directory.EnumerateFileSystemEntries(resources).ToHashSet();
            try
            {
                await BuiltInMapAssets.DownloadMultiMapUpdateAsync(root, update with { PackageSize = 1 },
                    (_, _, _) => throw new Exception("大小错误的包不应加载"), null, default);
                throw new Exception("预期拒绝与 NuGet 大小不符的地图包");
            }
            catch (InvalidDataException)
            {
                Check(existing.SetEquals(Directory.EnumerateFileSystemEntries(resources)), "失败的下载不留下暂存目录或可见新版");
            }

            string[] sourceImages = [];
            using var tracking = oldCache.HoldForTracking();
            var installed = await BuiltInMapAssets.DownloadMultiMapUpdateAsync(root, update, (directory, sources, token) =>
            {
                Check(existing.SetEquals(Directory.EnumerateDirectories(resources, "BetterGI-*")), "验证完成前只有旧版目录可见");
                Check(sources.Select(source => source.Id).Distinct().Count() == sources.Count, "上游分层按 LayerId 去重");
                sourceImages = sources.SelectMany(source => source.AlternateImages.Append(source.ImagePath)).OfType<string>().ToArray();
                var timer = Stopwatch.StartNew();
                var maps = MapAtlasSet.BuildAssets(directory, sources, token);
                Console.WriteLine($"Built {maps.Count}/{sources.Count} actual atlases in {timer.Elapsed.TotalSeconds:0.0}s");
                VerifyTextureSamples(directory, sources, maps);
                return maps;
            }, null, default);
            var cached = await BuiltInMapAssets.FindCachedAsync(root, default)
                ?? throw new Exception("下载后未找到经过验证的离线缓存");
            Check(installed.Directory == cached.Directory && !Directory.Exists(baseline) && Directory.Exists(legacy),
                "安装成功清除基础地图，仍在跟随的同版本地表缓存继续可读");
            Check(cached.Version == update.Version && cached.HasMultipleMaps && cached.Directory != legacy,
                $"成功补装 NuGet 地图 {cached.Version}（{cached.Maps.Count} 张），优先离线读取");
            Check(cached.HasLayerLayout && cached.Maps.Any(map => map.Placement != null && map.TerrainContrastPath != null),
                "实际地图包保留楼层配准和地形明暗特征");
            if (cached.Version == legacyVersion)
                Check(cached.Maps.Count(map => map.Placement != null) == 274 && cached.Maps.Sum(map => map.AdditionalTerrains) == 17,
                    "1.0.28 版资源提供 274 个分层范围、17 张额外阶段图");
            var ids = cached.Maps.Select(map => map.Id).ToHashSet();
            Check(ids.IsSupersetOf(["Teyvat", "MoonCanon", "TempleOfSpace", "TheChasm", "Enkanomiya", "SeaOfBygoneEras",
                "AncientSacredMountain", "Teyvat/LayeredMap_3110101", "Teyvat/LayeredMap_3110102"]),
                "独立地图与荒海遗迹地下两层可从实际资源建立定位特征");
            Check(sourceImages.All(name => !File.Exists(Path.Combine(cached.Directory, name)))
                && !File.Exists(Path.Combine(cached.Directory, "map.nupkg")), "离线缓存仅保留定位特征和校验信息");

            var newer = new Version(update.Version.Major, update.Version.Minor, update.Version.Build + 1);
            var incomplete = Directory.CreateDirectory(Path.Combine(resources, $"BetterGI-{newer}-{Guid.NewGuid():N}"));
            Check((await BuiltInMapAssets.ResolveAsync(root, null, default)).Directory == cached.Directory,
                "更高版本缓存不完整时仍使用完整的地图");
            var manifest = Path.Combine(cached.Directory, "maps-v1.json");
            var contents = await File.ReadAllTextAsync(manifest);
            var placement = cached.Maps.First(m => m.Placement != null).Placement!;
            try
            {
                var invalid = contents.Replace(System.Text.Json.JsonSerializer.Serialize(placement),
                    System.Text.Json.JsonSerializer.Serialize(placement with { PixelsPerUnit = 0 }));
                await File.WriteAllTextAsync(manifest, invalid);
                Check((await BuiltInMapAssets.ResolveAsync(root, null, default)).Directory == legacy,
                    "楼层比例损坏后不能使用错误的空间关系，回退至同版本可用缓存");
            }
            finally { await File.WriteAllTextAsync(manifest, contents); }
            var moon = cached.Maps.Single(map => map.Id == "MoonCanon");
            var moonFile = Path.Combine(cached.Directory, moon.DescriptorsPath);
            File.Move(moonFile, moonFile + ".test-backup");
            try
            {
                await File.WriteAllTextAsync(moonFile, "corrupt");
                Check((await BuiltInMapAssets.ResolveAsync(root, null, default)).Directory == legacy,
                    "霜月特征损坏后回退到同版本地表缓存");
            }
            finally { File.Move(moonFile + ".test-backup", moonFile, overwrite: true); }
            tracking.Dispose();
            await BuiltInMapAssets.PruneOldCachesAsync(root, default);
            Check(!Directory.Exists(legacy) && (await BuiltInMapAssets.FindCachedAsync(root, default))?.Directory == cached.Directory,
                "结束跟随后可移除同版本旧缓存并离线加载新地图");
            incomplete.Delete();
            Check(Directory.EnumerateDirectories(resources).Single() == cached.Directory, "最终只保留一份可用地图");
            completed = true;
            if (retainedDirectory != null) Console.WriteLine($"Retained verified test cache: {root}");
        }
        finally
        {
            if ((!completed || retainedDirectory == null) && Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void VerifyTextureSamples(string directory, IReadOnlyList<MapAssetSource> sources,
        IReadOnlyList<MapAsset> maps)
    {
        using var atlases = new MapAtlasSet(directory, maps);
        foreach (var id in new[] { "TempleOfSpace", "TheChasm", "Teyvat/LayeredMap_3110101", "Teyvat/LayeredMap_3110102" })
        {
            var map = maps.Single(entry => entry.Id == id);
            var source = sources.Single(entry => entry.Id == id);
            using var image = Cv2.ImRead(Path.Combine(directory, source.ImagePath!), ImreadModes.Color);
            var candidates = DenseTextureSamples(directory, map);
            var verified = false;
            foreach (var candidate in candidates)
            {
                using var crop = new Mat(image, candidate);
                using var frame = crop.Clone();
                Cv2.FillPoly(frame, [new Point[] { new(120, 108), new(129, 131), new(120, 125), new(111, 131) }],
                    new Scalar(255, 220, 20));
                var result = atlases.Search(frame, automaticRegion: false, gameHud: false, activeMapId: null);
                if (result.MapId != id || result.Observation is not { } observation) continue;
                var position = observation.Location.Position;
                var error = Math.Sqrt(Math.Pow(position.X - candidate.X - 120, 2) + Math.Pow(position.Y - candidate.Y - 120, 2));
                if (error > 5) throw new Exception($"真实底图纹理误定位：{id}，{error:0.0}px");
                Console.WriteLine($"真实底图纹理 {map.Name}，位置误差 {error:0.0}px");
                verified = true;
                break;
            }
            Check(verified, $"从实际 NuGet 底图定位 {map.Name}");
        }
    }

    private static IEnumerable<Rect> DenseTextureSamples(string directory, MapAsset map)
    {
        const int side = 240;
        var patches = new Dictionary<Rect, int>();
        using var keypoints = new BinaryReader(File.OpenRead(Path.Combine(directory, map.KeypointsPath)));
        while (keypoints.BaseStream.Position < keypoints.BaseStream.Length)
        {
            var x = (int)keypoints.ReadSingle();
            var y = (int)keypoints.ReadSingle();
            keypoints.BaseStream.Seek(20, SeekOrigin.Current);
            var patch = new Rect(Math.Min(x / side * side, map.Width - side), Math.Min(y / side * side, map.Height - side), side, side);
            patches[patch] = patches.GetValueOrDefault(patch) + 1;
        }
        return patches.OrderByDescending(pair => pair.Value).Take(8).Select(pair => pair.Key);
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
        Console.WriteLine("PASS " + name);
    }
}
