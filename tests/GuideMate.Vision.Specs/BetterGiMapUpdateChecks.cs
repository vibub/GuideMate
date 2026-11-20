using GuideMate.Core;
using GuideMate.Vision;

internal static class BetterGiMapUpdateChecks
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "GuideMate-map-update-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var update = await BuiltInMapAssets.CheckForUpdateAsync(null, default)
                ?? throw new Exception("NuGet 没有比随引基础版本更新的正式地图包。");
            Check(await BuiltInMapAssets.CheckForUpdateAsync(update.Version, default) == null, "同版本不会提示重复下载");

            var baseline = await BuiltInMapAssets.EnsureAsync(root, null, default);
            Check((await BuiltInMapAssets.FindCachedAsync(root, default))?.Directory == baseline,
                "现有基础地图可继续离线读取");
            var resources = Path.Combine(root, "MapResources");
            try
            {
                await BuiltInMapAssets.DownloadUpdateAsync(root, update with { PackageSize = 1 },
                    _ => throw new Exception("大小错误的包不应加载"), null, default);
                throw new Exception("预期拒绝与 NuGet 大小不符的地图包");
            }
            catch (InvalidDataException)
            {
                Check(Directory.EnumerateFileSystemEntries(resources).SequenceEqual([baseline]), "失败的下载不留下暂存目录或可见新版");
            }

            await BuiltInMapAssets.DownloadUpdateAsync(root, update, directory =>
            {
                using var locator = new MapLocator(directory);
                Check(Directory.EnumerateDirectories(resources, "BetterGI-*").SequenceEqual([baseline]), "验证完成前只有旧版目录可见");
            }, null, default);
            var cached = await BuiltInMapAssets.FindCachedAsync(root, default)
                ?? throw new Exception("下载后未找到经过验证的离线缓存");
            Check(cached.Version == update.Version, $"成功安装 NuGet 地图 {cached.Version} 并离线读取");
            Check(Directory.GetFiles(cached.Directory).Length == 3, "离线缓存仅含两份特征和校验信息");

            var newer = new Version(update.Version.Major, update.Version.Minor, update.Version.Build + 1);
            Directory.CreateDirectory(Path.Combine(resources, $"BetterGI-{newer}-{Guid.NewGuid():N}"));
            Check((await BuiltInMapAssets.ResolveAsync(root, null, default)).Directory == cached.Directory,
                "更高版本缓存不完整时仍使用完整的地图");
            await File.WriteAllTextAsync(Path.Combine(cached.Directory, BuiltInMapAssets.DescriptorsFile), "corrupt");
            Check((await BuiltInMapAssets.ResolveAsync(root, null, default)).Directory == baseline,
                "新版特征损坏后回退到旧版缓存");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
        Console.WriteLine("PASS " + name);
    }
}
