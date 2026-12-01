using System.IO.Compression;
using System.Security.Cryptography;

namespace GuideMate.Core;

/// <summary>从 NuGet 安装 BetterGI 提瓦特地表特征，包含可离线使用的固定基础版本。</summary>
public static partial class BuiltInMapAssets
{
    public const string Version = "1.0.25";
    public const string KeypointsFile = "Teyvat_0_2048_SIFT.kp.bin";
    public const string DescriptorsFile = "Teyvat_0_2048_SIFT.mat.png";
    public const string PackageUrl = "https://api.nuget.org/v3-flatcontainer/bettergi.assets.map/1.0.25/bettergi.assets.map.1.0.25.nupkg";
    public const string PackageHash = "278EE3542E8C255BF35C70E7CD896F7AB991E1CEEACDD3A4D6326FFD0CE5AAD0";
    private const string MapArchivePrefix = "contentFiles/any/any/Assets/Map/";
    public static MapAsset SurfaceMap { get; } = new("Teyvat", "提瓦特地表", 22 * 2048, 19 * 2048, KeypointsFile, DescriptorsFile);
    private static readonly (string Name, string Hash)[] Files =
    [
        (KeypointsFile, "53A6448EE99EE19261522351E85CBC94FD3D58E61D3C4CA614D78F10B9F0F0F1"),
        (DescriptorsFile, "097148CEBC0F54B72E36FBC829E904185C105D9E1C78B14412251E571F3D9425")
    ];

    private static string ResourceRoot(string dataPath) => Path.Combine(dataPath, "MapResources");

    public static string CacheDirectory(string dataPath) => Path.Combine(ResourceRoot(dataPath), CachePrefix + Version);

    public static async Task<bool> IsReadyAsync(string directory, CancellationToken cancellationToken = default)
    {
        foreach (var (name, hash) in Files)
            if (!await MatchesAsync(Path.Combine(directory, name), hash, cancellationToken).ConfigureAwait(false)) return false;
        return true;
    }

    public static async Task<string> EnsureAsync(string dataPath, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var directory = CacheDirectory(dataPath);
        if (await IsReadyAsync(directory, cancellationToken).ConfigureAwait(false)) return directory;
        Directory.CreateDirectory(directory);
        var download = Path.Combine(directory, ".download-" + Guid.NewGuid().ToString("N") + ".nupkg");
        try
        {
            await DownloadPackageAsync(PackageUrl, 215576403, download, progress, cancellationToken).ConfigureAwait(false);
            progress?.Report("正在校验并安装地图资源…");
            await InstallArchiveAsync(download, directory, cancellationToken).ConfigureAwait(false);
            return directory;
        }
        finally { if (File.Exists(download)) File.Delete(download); }
    }

    public static async Task InstallArchiveAsync(string archivePath, string directory, CancellationToken cancellationToken = default)
    {
        if (!await MatchesAsync(archivePath, PackageHash, cancellationToken))
            throw new InvalidDataException("地图资源包 SHA-256 校验失败，请重新下载。");
        Directory.CreateDirectory(directory);
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var (name, hash) in Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var temporary = Path.Combine(directory, name + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await ExtractFeatureAsync(archive, name, temporary, cancellationToken).ConfigureAwait(false);
                if (!await MatchesAsync(temporary, hash, cancellationToken)) throw new InvalidDataException("地图特征校验失败：" + name);
                File.Move(temporary, Path.Combine(directory, name), true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static async Task DownloadPackageAsync(string url, long size, string path, IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var token = timeout.Token;
        using var client = new HttpClient();
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != size)
            throw new InvalidDataException("地图资源包大小与 NuGet 记录不符。");

        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var output = File.Create(path);
        var buffer = new byte[131072];
        long received = 0;
        var lastPercent = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            received += count;
            if (received > size) throw new InvalidDataException("地图资源包超过预期大小。");
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            var percent = (int)(received * 100d / size);
            if (percent == lastPercent) continue;
            lastPercent = percent;
            progress?.Report($"正在下载地图资源 {percent}% · {received / 1048576d:0.0} / {size / 1048576d:0.0} MiB");
        }
        if (received != size) throw new InvalidDataException("地图资源包下载不完整。");
    }

    private static Task ExtractFeatureAsync(ZipArchive archive, string name, string path, CancellationToken cancellationToken)
        => ExtractMapEntryAsync(archive, "Teyvat/" + name, path, cancellationToken);

    private static async Task ExtractMapEntryAsync(ZipArchive archive, string name, string path, CancellationToken cancellationToken)
    {
        var entry = archive.GetEntry(MapArchivePrefix + name)
            ?? throw new InvalidDataException("地图资源包缺少 " + name);
        await using var source = entry.Open();
        await using var target = File.Create(path);
        await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> HashFeatureAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<bool> MatchesAsync(string path, string hash, CancellationToken cancellationToken)
        => File.Exists(path) && await HashFeatureAsync(path, cancellationToken).ConfigureAwait(false) == hash;
}
