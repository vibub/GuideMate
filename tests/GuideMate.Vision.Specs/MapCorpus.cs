using System.Diagnostics;
using System.Text.Json;
using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

internal static class MapCorpus
{
    private sealed record Frame(string File, string Group, string Split, string Sha256, string? Expected, int[]? Hud,
        double[]? Anchor, double[]? World, double? Heading);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static async Task PrepareAtlasAsync(string manifest, string profile)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        var package = doc.RootElement.GetProperty("package");
        var version = Version.Parse(package.GetProperty("version").GetString()!);
        var existing = await BuiltInMapAssets.FindCachedAsync(profile, default);
        if (existing?.Version == version && existing.Maps.Count == package.GetProperty("maps").GetInt32()) return;
        if (Directory.Exists(profile) && Directory.EnumerateFileSystemEntries(profile).Any())
            throw new IOException("请为此基准指定空的隔离资料目录。");
        var update = new BuiltInMapAssets.MapUpdate(version, package.GetProperty("bytes").GetInt64(),
            package.GetProperty("sha512").GetString()!);
        await BuiltInMapAssets.DownloadMultiMapUpdateAsync(profile, update, MapAtlasSet.BuildAssets, null, default);
    }

    public static async Task RunAsync(string manifest, string profile, string mode, string? ablation)
    {
        if (mode is not ("single" or "dual" or "diagnose"))
            throw new ArgumentException("Choose single, dual or diagnose.");
        var samples = JsonSerializer.Deserialize<Frame[]>(File.ReadAllText(manifest), Json)!;
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var assets = await BuiltInMapAssets.FindCachedAsync(profile, default)
            ?? throw new InvalidDataException("缺少已校验的地图资源。");
        if (assets.Version != new Version(1, 0, 28) || assets.Maps.Count != 284)
            throw new InvalidDataException("v1 基准需要 BetterGI 1.0.28 的 284 张地图。");
        if (ablation is not (null or "--without-spatial" or "--without-rim"))
            throw new ArgumentException("Unknown ablation: " + ablation);
        using var atlas = new MapAtlasSet(assets.Directory, assets.Maps)
        {
            UseSpatialVotes = ablation != "--without-spatial", UseHudRim = ablation != "--without-rim"
        };
        atlas.WarmUpScenes();
        foreach (var sample in samples)
        {
            var png = File.ReadAllBytes(Path.Combine(root, sample.File));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
            if (!hash.Equals(sample.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("样本哈希与固定清单不符：" + sample.File);
            using var frame = Cv2.ImDecode(png, ImreadModes.Color);
            if (frame.Empty()) throw new InvalidDataException(sample.File);
            if (mode == "dual")
            {
                // 两路从同一已解码画面同时起跑；游戏侧只在游戏 HUD 范围搜索。
                using var go = new Barrier(2);
                var pair = await Task.WhenAll(new[] { false, true }.Select(game => Task.Run(() =>
                {
                    go.SignalAndWait();
                    return Probe(frame, sample, atlas, game, false);
                })));
                foreach (var row in pair) Console.WriteLine(row);
            }
            else Console.WriteLine(Probe(frame, sample, atlas, false, mode == "diagnose"));
        }
        Console.Error.WriteLine($"输入 {samples.Length} 张，地图 {assets.Version} / {assets.Maps.Count} 张，进程峰值工作集 {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MiB。");
    }

    private static string Probe(Mat image, Frame frame, MapAtlasSet maps, bool game, bool diagnose)
    {
        var crops = new List<MapCropComparison>();
        var watch = Stopwatch.StartNew();
        var hit = maps.Search(image, true, game, null, () => watch.ElapsedMilliseconds >= 1200, diagnose ? crops.Add : null);
        var ms = watch.Elapsed.TotalMilliseconds;
        var expected = frame.Expected;
        var position = hit.Observation?.Location.Position;
        bool? candidate = string.IsNullOrEmpty(expected) ? null : hit.Candidates.Contains(expected);
        string? croppedMap = null;
        MapPoint? knownFloor = null;
        bool? arrow = null, correctRegion = null, candidateInHud = null;
        double? arrowError = null, error = null, headingError = null;
        if (diagnose && frame.Hud is { Length: 4 } box)
        {
            var rect = new Rect(box[0], box[1], box[2], box[3]);
            var matching = crops.Where(c =>
            {
                var r = c.Crop.Region;
                var overlap = Rect.Intersect(rect, r);
                return overlap.Width * overlap.Height >= .55 * (rect.Width * rect.Height
                    + r.Width * r.Height - overlap.Width * overlap.Height);
            }).ToArray();
            correctRegion = matching.Length > 0;
            candidateInHud = expected != null && matching.Any(c => c.Maps.Contains(expected));
            using var crop = new Mat(image, rect);
            var anchor = frame.Anchor is { Length: 2 } a ? new MapPoint(a[0] - rect.X, a[1] - rect.Y)
                : new MapPoint(rect.Width / 2d, rect.Height / 2d);
            var detected = ArrowDetector.DetectNear(crop, anchor);
            arrow = detected?.PixelCenter != null;
            if (detected?.PixelCenter is { } pixel && frame.Anchor != null)
                arrowError = Distance(pixel, anchor);
            croppedMap = maps.Search(crop, false, false, null).MapId;
            if (!string.IsNullOrEmpty(expected))
                knownFloor = maps.GetLocator(expected).Locate(crop, playerPixel: anchor)?.Position;
        }
        if (frame.World is { Length: 2 } truth && position.HasValue && hit.MapId == expected)
            error = Distance(new(truth[0], truth[1]), position.Value);
        if (frame.Heading is { } angle && hit.Observation?.Location is { } location)
        {
            using var crop = new Mat(image, hit.Observation.Region);
            if (location.PlayerPixel is { } at && ArrowDetector.DetectNear(crop, at) is { Score: >= .65 } dir)
                headingError = Math.Abs((dir.Angle + Math.Atan2(location.B, location.A) * 180 / Math.PI - angle + 540) % 360 - 180);
        }
        return JsonSerializer.Serialize(new { frame.File, frame.Group, frame.Split, expected, lane = game ? "game" : "guide",
            map = hit.MapId, position, correct = expected == null ? (bool?)null : string.IsNullOrEmpty(expected)
                ? hit.Observation == null : hit.MapId == expected && position.HasValue,
            ms, hit.CropCount, hit.RimMs, hit.ExtractMs, hit.VoteMs, hit.GeometryMs, hit.Diagnostics.LockWaitMs, expired = hit.FailureStage == "expired" || ms >= 1200, hit.FailureStage, hit.Ambiguous,
            candidate, compared = hit.Candidates, candidateInHud, correctRegion, arrow, arrowError, croppedMap, knownFloor,
            worldPixelError = error, headingError });
    }

    private static double Distance(MapPoint a, MapPoint b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
