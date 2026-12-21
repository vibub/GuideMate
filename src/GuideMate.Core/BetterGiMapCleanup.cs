using System.Text.Json;

namespace GuideMate.Core;

public static partial class BuiltInMapAssets
{
    // 旧版随引留下的多份缓存，以及更新时仍被跟随占用的目录，都可在这里重试。
    // 普通查询、离线读取不做清理。延迟清理时重新选取并校验，不能沿用上次的目录。
    public static async Task PruneOldCachesAsync(string dataPath, CancellationToken cancellationToken)
    {
        try
        {
            var root = ResourceRoot(dataPath);
            if (!Directory.Exists(root) || IsLink(root)) return;
            // 只处理校验开始前就存在的目录，避免清理期间发布的同版本新索引被误删。
            var previous = Directory.GetDirectories(root, CachePrefix + "*");
            if (previous.Length < 2) return;
            var latest = await FindCachedAsync(dataPath, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (latest != null) PruneOldCaches(dataPath, latest, previous);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件占用或目录暂时不可访问时保留原状，不影响已安装的地图。
        }
    }

    private static void PruneOldCaches(string dataPath, CachedMap latest, string[] previous)
    {
        var root = ResourceRoot(dataPath);
        try
        {
            if (latest.Version <= BaselineVersion || IsLink(root) || IsLink(latest.Directory)) return;
            using var keep = latest.HoldForTracking();
            foreach (var directory in previous)
            {
                if (string.Equals(directory, latest.Directory, StringComparison.OrdinalIgnoreCase)) continue;
                var baseline = directory == CacheDirectory(dataPath);
                var version = baseline ? BaselineVersion : ReadCacheVersion(directory);
                if (version != null && version <= latest.Version) TryRemoveUnusedCache(directory, baseline);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不能让一次已验证的地图安装变成更新失败。
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void TryRemoveUnusedCache(string directory, bool baseline)
    {
        try { RemoveUnusedCache(directory, baseline); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 清单正在使用、无法辨认或文件被占用时，留到下次检查更新。
        }
    }

    private static void RemoveUnusedCache(string directory, bool baseline)
    {
        if (IsLink(directory)) return;
        var entries = new DirectoryInfo(directory).GetFileSystemInfos();
        if (entries.Any(entry => (entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)) return;

        // 三种已发布格式都是平铺文件。只删实际枚举到且属于该缓存的文件，不按清单拼接删除路径。
        var marker = baseline ? KeypointsFile
            : File.Exists(Path.Combine(directory, MultiMapManifestFile)) ? MultiMapManifestFile : CacheHashes;
        var markerPath = Path.Combine(directory, marker);
        using (var stream = File.Open(markerPath, FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            var owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { marker };
            if (marker == MultiMapManifestFile)
            {
                var manifest = JsonSerializer.Deserialize<MultiMapManifest>(stream);
                if (manifest?.Hashes == null || manifest.Maps == null || manifest.Maps.Any(map => map == null)) return;
                owned.UnionWith(GetMapFiles(manifest.Maps).Where(manifest.Hashes.ContainsKey));
            }
            else
            {
                owned.Add(KeypointsFile);
                owned.Add(DescriptorsFile);
            }
            if (entries.Any(entry => !owned.Contains(entry.Name))) return;
            foreach (var entry in entries)
                if (!entry.Name.Equals(marker, StringComparison.OrdinalIgnoreCase)) entry.Delete();
            File.Delete(markerPath);
        }
        Directory.Delete(directory);
    }
}
