using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using MapVersion = System.Version;

namespace GuideMate.Core;

public static partial class BuiltInMapAssets
{
    private const string PackageId = "BetterGI.Assets.Map";
    private const string FlatContainer = "https://api.nuget.org/v3-flatcontainer/bettergi.assets.map";
    private const string CachePrefix = "BetterGI-";
    private const string CacheHashes = "features.sha256";
    private static readonly MapVersion BaselineVersion = MapVersion.Parse(Version);
    private static readonly MapVersion MinimumMultiMapVersion = new(1, 0, 28);

    public sealed record CachedMap(MapVersion Version, string Directory)
    {
        public IReadOnlyList<MapAsset> Maps { get; init; } = [SurfaceMap];
        public bool HasMultipleMaps => Maps.Count > 1;
        public bool HasLayerLayout => Maps.Any(map => map.Placement != null);

        // 跟随期间还会按需读取其他楼层。保持清单可读，但不允许清理程序独占它。
        public IDisposable HoldForTracking() => File.OpenRead(Path.Combine(Directory,
            HasMultipleMaps ? MultiMapManifestFile : Version == BaselineVersion ? KeypointsFile : CacheHashes));
    }
    public sealed record MapUpdate(MapVersion Version, long PackageSize, string PackageHash);

    public static async Task<CachedMap> ResolveAsync(string dataPath, IProgress<string>? progress, CancellationToken cancellationToken)
        => await FindCachedAsync(dataPath, cancellationToken).ConfigureAwait(false)
            ?? new(BaselineVersion, await EnsureAsync(dataPath, progress, cancellationToken).ConfigureAwait(false));

    public static async Task<CachedMap?> FindCachedAsync(string dataPath, CancellationToken cancellationToken)
    {
        var root = ResourceRoot(dataPath);
        if (!Directory.Exists(root)) return null;
        var updates = Directory.EnumerateDirectories(root, CachePrefix + "*-*")
            .Select(path => (Path: path, Version: ReadCacheVersion(path)))
            .Where(cache => cache.Version > BaselineVersion)
            .OrderByDescending(cache => cache.Version)
            .ThenByDescending(cache => File.Exists(Path.Combine(cache.Path, MultiMapManifestFile)))
            // 同等完整时优先尝试最近一次安装，避免每次启动都校验多个大目录。
            .ThenByDescending(cache => File.GetLastWriteTimeUtc(Path.Combine(cache.Path, MultiMapManifestFile)));
        CachedMap? fallback = null;
        foreach (var cache in updates)
        {
            // 复制、还原备份会改变文件时间。不能因为旧清单更新，就覆盖同版本已补齐的分层位置。
            if (fallback != null && cache.Version != fallback.Version) return fallback;
            var maps = await ReadCachedMultiMapsAsync(cache.Path, cancellationToken).ConfigureAwait(false);
            if (maps != null)
            {
                var candidate = new CachedMap(cache.Version!, cache.Path) { Maps = maps };
                if (candidate.HasLayerLayout) return candidate;
                if (fallback?.HasMultipleMaps != true) fallback = candidate;
            }
            else if (fallback == null && await VerifyCachedUpdateAsync(cache.Path, cancellationToken).ConfigureAwait(false))
                fallback = new(cache.Version!, cache.Path);
        }
        if (fallback != null) return fallback;

        var baseline = CacheDirectory(dataPath);
        return await IsReadyAsync(baseline, cancellationToken).ConfigureAwait(false) ? new(BaselineVersion, baseline) : null;
    }

    public static async Task<MapUpdate?> CheckForUpdateAsync(MapVersion? currentVersion, CancellationToken cancellationToken,
        bool installMultiMap = false)
    {
        using var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromSeconds(12) };
        using var search = await client.GetFromJsonAsync<JsonDocument>(
            "https://azuresearch-usnc.nuget.org/query?q=packageid%3ABetterGI.Assets.Map&prerelease=false&take=1",
            cancellationToken).ConfigureAwait(false);
        var package = search?.RootElement.GetProperty("data").EnumerateArray().FirstOrDefault() ?? default;
        if (package.ValueKind != JsonValueKind.Object
            || !string.Equals(package.GetProperty("id").GetString(), PackageId, StringComparison.OrdinalIgnoreCase)
            || !MapVersion.TryParse(package.GetProperty("version").GetString(), out var version))
            throw new InvalidDataException("NuGet 未返回有效的 BetterGI 地图版本。");
        var current = currentVersion ?? BaselineVersion;
        if (version < current || (version == current && !installMultiMap)
            || (installMultiMap && version < MinimumMultiMapVersion)) return null;

        // NuGet 的 V2 单包元数据提供包大小和 SHA-512，国内网络也可使用。
        using var response = await client.GetAsync(
            $"https://www.nuget.org/api/v2/Packages(Id='{PackageId}',Version='{version}')",
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var metadata = await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken).ConfigureAwait(false);
        XNamespace data = "http://schemas.microsoft.com/ado/2007/08/dataservices";
        XNamespace meta = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";
        var properties = metadata.Root?.Element(meta + "properties");
        var hash = (string?)properties?.Element(data + "PackageHash");
        if ((string?)properties?.Element(data + "NormalizedVersion") != version.ToString()
            || (string?)properties?.Element(data + "PackageHashAlgorithm") != "SHA512"
            || !long.TryParse((string?)properties?.Element(data + "PackageSize"), out var size)
            || size <= 0
            || hash == null || !Convert.TryFromBase64String(hash, new byte[64], out var bytes) || bytes != 64)
            throw new InvalidDataException("NuGet 未返回有效的地图包大小或 SHA-512 摘要。");
        return new(version, size, hash);
    }

    public static Task<CachedMap> DownloadUpdateAsync(string dataPath, MapUpdate update, Action<string> validateFeatures,
        IProgress<string>? progress, CancellationToken cancellationToken)
        => DownloadVerifiedUpdateAsync(dataPath, update, async (archive, staging) =>
        {
            var hashes = new string[Files.Length];
            using (var zip = ZipFile.OpenRead(archive))
                for (var i = 0; i < Files.Length; i++)
                {
                    var name = Files[i].Name;
                    var path = Path.Combine(staging, name);
                    await ExtractFeatureAsync(zip, name, path, cancellationToken).ConfigureAwait(false);
                    hashes[i] = await HashFeatureAsync(path, cancellationToken).ConfigureAwait(false);
                }

            progress?.Report("正在验证新版地图能否加载…");
            await Task.Run(() => validateFeatures(staging), cancellationToken).ConfigureAwait(false);
            await File.WriteAllLinesAsync(Path.Combine(staging, CacheHashes), hashes, cancellationToken).ConfigureAwait(false);
        }, progress, cancellationToken);

    private static async Task<CachedMap> DownloadVerifiedUpdateAsync(string dataPath, MapUpdate update,
        Func<string, string, Task> prepareCache,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var root = ResourceRoot(dataPath);
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(root, ".download-" + id);
        Directory.CreateDirectory(staging);
        try
        {
            var version = update.Version.ToString();
            var archive = Path.Combine(staging, "map.nupkg");
            await DownloadPackageAsync($"{FlatContainer}/{version}/bettergi.assets.map.{version}.nupkg",
                update.PackageSize, archive, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report("正在校验新版地图资源…");
            await using (var stream = File.OpenRead(archive))
            {
                var digest = Convert.ToBase64String(await SHA512.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                if (digest != update.PackageHash) throw new InvalidDataException("新版地图资源包 SHA-512 校验失败。");
            }

            await prepareCache(archive, staging).ConfigureAwait(false);
            File.Delete(archive);
            var previous = Directory.GetDirectories(root, CachePrefix + "*");
            var destination = Path.Combine(root, $"{CachePrefix}{version}-{id}");
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
            // 发布后按正常离线加载路径复查。若读到的是回退缓存，绝不能据此删除旧版。
            var installed = await FindCachedAsync(dataPath, CancellationToken.None).ConfigureAwait(false);
            if (installed?.Directory != destination)
            {
                TryRemoveUnusedCache(destination, baseline: false);
                throw new InvalidDataException("新版地图未通过缓存校验或已有更完整的地图。");
            }
            PruneOldCaches(dataPath, installed, previous);
            return installed;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static MapVersion? ReadCacheVersion(string path)
    {
        var name = Path.GetFileName(path);
        if (!name.StartsWith(CachePrefix, StringComparison.Ordinal)) return null;
        var parts = name[CachePrefix.Length..].Split('-');
        return parts.Length == 2 && Guid.TryParseExact(parts[1], "N", out _)
            && MapVersion.TryParse(parts[0], out var version) && parts[0] == version.ToString() ? version : null;
    }

    private static async Task<bool> VerifyCachedUpdateAsync(string directory, CancellationToken cancellationToken)
    {
        try
        {
            var hashes = await File.ReadAllLinesAsync(Path.Combine(directory, CacheHashes), cancellationToken).ConfigureAwait(false);
            if (hashes.Length != Files.Length) return false;
            for (var i = 0; i < Files.Length; i++)
                if (!await MatchesAsync(Path.Combine(directory, Files[i].Name), hashes[i], cancellationToken).ConfigureAwait(false))
                    return false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存可能已损坏或被移动，继续查找上一份完整地图。
            return false;
        }
    }
}
