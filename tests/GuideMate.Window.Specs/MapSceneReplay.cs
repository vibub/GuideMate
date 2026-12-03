using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using GuideMate.App;
using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

internal static class MapSceneReplay
{
    private sealed record Frame(string File, string Bvid, int Part, int Ms);
    private sealed record AgeCase(string Name, Step[] Steps);
    private sealed record Step(string File, int Ms, long AgeMs, string? Pending, string? Shown);

    public static void RunFreshness(string manifest, string profile)
    {
        var cases = JsonSerializer.Deserialize<AgeCase[]>(File.ReadAllText(manifest),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var cache = BuiltInMapAssets.FindCachedAsync(profile, default).GetAwaiter().GetResult()
            ?? throw new InvalidDataException("缺少已验证的地图缓存。");
        using var maps = new MapAtlasSet(cache.Directory, cache.Maps);
        maps.WarmUpScenes();
        var type = typeof(MainWindow).GetNestedType("MapLane", BindingFlags.NonPublic)!;
        var locate = typeof(MainWindow).GetMethod("LocateMapSceneCore", BindingFlags.Static | BindingFlags.NonPublic)!;
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        foreach (var scenario in cases)
        {
            var lane = Activator.CreateInstance(type, true)!;
            type.GetField("LiveCapture")!.SetValue(lane, true);
            type.GetField("FixedPlayerCenter")!.SetValue(lane, true);
            using var tracker = (MinimapTracker)type.GetField("Tracker")!.GetValue(lane)!;
            using var evidence = (MapEvidenceWindow)type.GetField("Evidence")!.GetValue(lane)!;
            foreach (var step in scenario.Steps)
            {
                using var frame = Cv2.ImRead(Path.Combine(root, step.File));
                if (frame.Empty()) throw new FileNotFoundException(step.File);
                var result = locate.Invoke(null, [lane, 0, frame, maps, true, false, true, (long)step.Ms,
                    (Func<long>)(() => step.AgeMs)])!;
                var shown = (MinimapObservation?)result.GetType().GetProperty("Observation")!.GetValue(result);
                var pending = (MinimapObservation?)type.GetField("PendingRegion")!.GetValue(lane);
                if (shown?.Location.MapId != step.Shown || pending?.Location.MapId != step.Pending)
                    throw new InvalidDataException($"{scenario.Name} {step.Ms} ms: shown={shown?.Location.MapId}, pending={pending?.Location.MapId}");
                Console.WriteLine(JsonSerializer.Serialize(new { scenario.Name, step.Ms, step.AgeMs, step.Pending,
                    step.Shown, position = shown?.Location.Position, hint = pending?.Location.Position }));
            }
        }
    }

    public static void Run(string manifest, string profile, bool withoutHistory = false)
    {
        var frames = JsonSerializer.Deserialize<Frame[]>(File.ReadAllText(manifest),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var cache = BuiltInMapAssets.FindCachedAsync(profile, default).GetAwaiter().GetResult()
            ?? throw new InvalidDataException("缺少已验证的地图缓存。");
        using var maps = new MapAtlasSet(cache.Directory, cache.Maps);
        maps.WarmUpScenes();
        var main = typeof(MainWindow);
        var type = main.GetNestedType("MapLane", BindingFlags.NonPublic)!;
        var locate = main.GetMethod("LocateMapSceneCore", BindingFlags.Static | BindingFlags.NonPublic)!;
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        foreach (var route in frames.GroupBy(f => (f.Bvid, f.Part)))
            foreach (var black in new[] { false, true })
            {
                var lane = Activator.CreateInstance(type, true)!;
                var clock = Environment.TickCount64;
                var first = route.Min(f => f.Ms);
                Rect? region = null;
                try
                {
                    var history = type.GetField("Evidence")?.GetValue(lane) as MapEvidenceWindow;
                    foreach (var f in route.OrderBy(f => f.Ms))
                    {
                        using var full = Cv2.ImRead(Path.Combine(root, f.File));
                        if (full.Empty()) throw new FileNotFoundException(f.File);
                        if (black && f.Ms == first + 1000) full.SetTo(Scalar.Black);
                        using var cropped = region is { } r ? new Mat(full, r) : null;
                        if (withoutHistory) history?.Clear();
                        var started = Stopwatch.GetTimestamp();
                        object[] inputs = [lane, 0, cropped ?? full, maps, true, region != null, false, clock + f.Ms - first];
                        // 固定媒体时钟驱动跟踪；当前帧计算的超时按真实耗时独立判断。
                        Func<long> age = () => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        var result = locate.Invoke(null, [.. inputs, age])!;
                        var state = result.GetType();
                        var obs = (MinimapObservation?)state.GetProperty("Observation")!.GetValue(result);
                        if (obs != null) region ??= obs.Region;
                        else if ((bool)state.GetProperty("WidenSearch")!.GetValue(result)!) region = null;
                        Console.WriteLine(JsonSerializer.Serialize(new { f.Bvid, f.Part, f.Ms, black,
                            map = obs?.Location.MapId, position = obs?.Location.Position,
                            state = state.GetProperty("MatchState")!.GetValue(result),
                            visionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds }));
                    }
                }
                finally
                {
                    ((MinimapTracker)type.GetField("Tracker")!.GetValue(lane)!).Dispose();
                    (type.GetField("Evidence")?.GetValue(lane) as IDisposable)?.Dispose();
                }
            }
    }
}
