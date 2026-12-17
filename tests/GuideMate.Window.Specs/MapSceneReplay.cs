using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using GuideMate.App;
using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

internal static class MapSceneReplay
{
    private sealed record Frame(string File, string Bvid, int Part, int Ms, string? Sha256, string? Expected);
    private sealed record AgeCase(string Name, Step[] Steps);
    private sealed record Step(string File, int Ms, long AgeMs, string? Pending, string? Shown, string? Sha256);
    private sealed record OverlapProbe(string File, string Sha256, int DelayMs, string LaterSha256);

    // 两侧都走实时识别入口。模拟游戏端只给缩小的整帧，不告知小地图裁切或楼层。
    // 输入是同一段攻略的不同时间点，测的是工作线程和地形投影，不计解码、窗口采集和 UI 调度。
    public static void RunOverlap(string manifest, string profile)
    {
        var probes = JsonSerializer.Deserialize<OverlapProbe[]>(File.ReadAllText(manifest),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (probes.Length == 0) throw new InvalidDataException("缺少相对位置回放样本。");
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var cache = BuiltInMapAssets.FindCachedAsync(profile, default).GetAwaiter().GetResult()
            ?? throw new InvalidDataException("缺少已验证的地图缓存。");
        using var maps = new MapAtlasSet(cache.Directory, cache.Maps);
        maps.WarmUpScenes();
        var main = typeof(MainWindow);
        var laneType = main.GetNestedType("MapLane", BindingFlags.NonPublic)!;
        var frameType = main.GetNestedType("OverlapFrame", BindingFlags.NonPublic)!;
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        var locate = main.GetMethod("LocateMapScene", methods)!;
        var confirm = main.GetMethod("ConfirmOverlap", methods)!;
        var resultType = locate.ReturnType;
        var view = resultType.GetProperty("Overlap")!;
        var state = resultType.GetProperty("MatchState")!;
        var confirmed = confirm.ReturnType.GetProperty("Confirmed")!;
        foreach (var probe in probes)
        {
            using var guide = ReadFrame(root, probe.File, probe.Sha256);
            var media = Path.Combine(root, "media", Path.GetFileName(Path.GetDirectoryName(probe.File)) + ".mp4");
            var ms = int.Parse(Path.GetFileNameWithoutExtension(probe.File)) + probe.DelayMs;
            var png = VideoAnalysis.PreviewAsync(VideoAnalysis.FindFfmpeg()!, media, ms / 1000d).GetAwaiter().GetResult();
            if (!Convert.ToHexString(SHA256.HashData(png)).Equals(probe.LaterSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("延时截图与清单不符：" + probe.File);
            using var later = Cv2.ImDecode(png, ImreadModes.Color);
            using var game = new Mat(720, 1280, MatType.CV_8UC3, Scalar.All(60));
            using var inset = new Mat(game, MapHudSimulation.Inset(game.Height));
            using var blank = new Mat(game.Size(), MatType.CV_8UC3, Scalar.Black);
            var lanes = new[] { Activator.CreateInstance(laneType, true)!, Activator.CreateInstance(laneType, true)! };
            foreach (var lane in lanes) laneType.GetField("LiveCapture")!.SetValue(lane, true);
            laneType.GetField("FixedPlayerCenter")!.SetValue(lanes[1], true);
            try
            {
                object? fix = null;
                MinimapOverlap? lastGuide = null, lastGame = null;
                long lastStamp = 0;
                for (var step = 0; step < 5; step++)
                {
                    Cv2.Resize(step < 2 ? guide : later, inset, inset.Size(), interpolation: InterpolationFlags.Area);
                    var stamp = Environment.TickCount64;
                    var start = Stopwatch.GetTimestamp();
                    var paired = fix != null && stamp - lastStamp <= 500;
                    (object Result, double Elapsed) Sample(int i)
                    {
                        var result = locate.Invoke(null, [lanes[i], 0, i == 0 ? guide : step == 4 ? blank : game,
                            maps, true, false, i == 1, stamp, paired ? (i == 0 ? lastGame : lastGuide) : null])!;
                        return (result, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                    // 任一路异常也要等另一侧退出，不能在原生索引仍被访问时释放。
                    var both = Task.WhenAll(Task.Run(() => Sample(0)), Task.Run(() => Sample(1))).GetAwaiter().GetResult();
                    var (a, guideMs) = both[0];
                    var (b, gameMs) = both[1];
                    if (lanes.Any(lane => laneType.GetField("WorkerLocationTime")!.GetValue(lane) != null))
                        throw new InvalidDataException("缺图样本写入了绝对位置：" + probe.File);
                    var first = (MinimapOverlap?)view.GetValue(a);
                    var second = (MinimapOverlap?)view.GetValue(b);
                    var target = second == null ? null : first?.ProjectTo(second);
                    object Frame(MinimapOverlap terrain) => Activator.CreateInstance(frameType,
                        [terrain, 0, stamp, 0d, System.Drawing.Rectangle.Empty])!;
                    var age = Environment.TickCount64 - stamp;
                    fix = first == null || second == null || age > 500 ? null
                        : confirm.Invoke(null, [fix, Frame(first), Frame(second), target]);
                    (lastGuide, lastGame, lastStamp) = (first, second, stamp);
                    var visible = fix != null && confirmed.GetValue(fix) is true;
                    if (step == 0 && visible || step == 4 && (visible || second != null))
                        throw new InvalidDataException("首次或黑屏时误显示：" + probe.File);
                    var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Console.WriteLine(JsonSerializer.Serialize(new { probe.File, step, paired, visible, age, elapsed, guideMs, gameMs,
                        guideSample = first != null, gameSample = second != null,
                        guide = state.GetValue(a), game = state.GetValue(b), projected = target != null }));
                    if (step < 4 && elapsed < 100) Thread.Sleep((int)(100 - elapsed));
                }
            }
            finally
            {
                foreach (var lane in lanes)
                {
                    ((MinimapTracker)laneType.GetField("Tracker")!.GetValue(lane)!).Dispose();
                    ((MapEvidenceWindow)laneType.GetField("Evidence")!.GetValue(lane)!).Dispose();
                }
            }
        }
    }

    private static Mat ReadFrame(string root, string file, string? sha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, file));
        // 旧版传送清单没有逐步摘要。新清单在解码之前校验，耗时不计入视觉匹配。
        if (sha256 != null && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("样本哈希与固定清单不符：" + file);
        var result = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (!result.Empty()) return result;
        result.Dispose();
        throw new InvalidDataException("无法解码回放帧：" + file);
    }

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
                using var frame = ReadFrame(root, step.File, step.Sha256);
                // 送入状态机的模拟图龄与本机实际耗时分别记录。
                var started = Stopwatch.GetTimestamp();
                var result = locate.Invoke(null, [lane, 0, frame, maps, true, false, true, (long)step.Ms,
                    (Func<long>)(() => step.AgeMs)])!;
                var visionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var shown = (MinimapObservation?)result.GetType().GetProperty("Observation")!.GetValue(result);
                var pending = (MinimapObservation?)type.GetField("PendingRegion")!.GetValue(lane);
                if (shown?.Location.MapId != step.Shown || pending?.Location.MapId != step.Pending)
                    throw new InvalidDataException($"{scenario.Name} {step.Ms} ms: shown={shown?.Location.MapId}, pending={pending?.Location.MapId}");
                Console.WriteLine(JsonSerializer.Serialize(new { scenario.Name, step.Ms, step.AgeMs, visionMs, step.Pending,
                    step.Shown, position = shown?.Location.Position, hint = pending?.Location.Position }));
            }
        }
    }

    public static void Run(string manifest, string profile, bool withoutHistory = false, bool gameAge = false,
        int? hudHeight = null)
    {
        var frames = JsonSerializer.Deserialize<Frame[]>(File.ReadAllText(manifest),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var cache = BuiltInMapAssets.FindCachedAsync(profile, default).GetAwaiter().GetResult()
            ?? throw new InvalidDataException("缺少已验证的地图缓存。");
        using var maps = new MapAtlasSet(cache.Directory, cache.Maps);
        maps.WarmUpScenes();
        var main = typeof(MainWindow);
        var type = main.GetNestedType("MapLane", BindingFlags.NonPublic)!;
        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        var locate = main.GetMethod(gameAge ? "LocateMapSceneAt" : "LocateMapSceneCore", methods)!;
        var delivery = main.GetMethod("CheckMapDeliveryAge", methods)!;
        var pending = main.GetMethod("HasPendingMapSample", methods)!;
        var reset = main.GetMethod("ResetMapLane", methods)!;
        var resetSearch = main.GetMethod("ResetMapSearch", methods)!;
        var resetIfStalled = main.GetMethod("ResetMapSearchIfStalled", methods)!;
        var deferCrop = main.GetMethod("DeferGuideCrop", methods)!;
        var lifetime = (int)main.GetField("GameMapFreshnessMs", methods)!.GetRawConstantValue()!;
        var revision = type.GetField("Revision")!;
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        foreach (var route in frames.GroupBy(f => (f.Bvid, f.Part)))
            foreach (var black in new[] { false, true })
            {
                var lane = Activator.CreateInstance(type, true)!;
                if (gameAge)
                {
                    type.GetField("LiveCapture")!.SetValue(lane, true);
                    type.GetField("FixedPlayerCenter")!.SetValue(lane, true);
                }
                var clock = Environment.TickCount64;
                var nextCapture = clock;
                var first = route.Min(f => f.Ms);
                Rect? region = null;
                OpenCvSharp.Size? windowSize = null;
                try
                {
                    var history = type.GetField("Evidence")?.GetValue(lane) as MapEvidenceWindow;
                    foreach (var f in route.OrderBy(f => f.Ms))
                    {
                        using var source = ReadFrame(root, f.File, f.Sha256);
                        using var simulated = hudHeight is int height ? MapHudSimulation.Create(source, height) : null;
                        var full = simulated ?? source;
                        // 游戏窗口尺寸变化时，正式入口 MapContextReady 会使旧裁切和历史失效。
                        // 同尺寸的跨图传送保持跟踪状态，不能按文件或预期楼层主动重置。
                        var resized = gameAge && windowSize != null && windowSize != full.Size();
                        if (resized)
                        {
                            reset.Invoke(null, [lane]);
                            region = null;
                        }
                        windowSize = full.Size();
                        var blank = black && f.Ms == first + 1000;
                        if (blank) full.SetTo(Scalar.Black);
                        using var cropped = region is { } r ? new Mat(full, r) : null;
                        if (withoutHistory) history?.Clear();
                        // 默认保留原来的固定媒体时钟。游戏侧另测实际计算图龄，串行推进采样时刻，
                        // 上一张处理完才能取得下一张。无桌面采集、预取、调度和绘制开销。
                        var stamp = Math.Max(clock + f.Ms - first, nextCapture);
                        object[] inputs = [lane, revision.GetValue(lane)!, cropped ?? full, maps, true, region != null,
                            gameAge && region == null, stamp];
                        var started = Stopwatch.GetTimestamp();
                        Func<long> age = () => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        var result = locate.Invoke(null, gameAge ? [.. inputs, null, age] : [.. inputs, age])!;
                        long? gameAgeMs = null;
                        if (gameAge)
                        {
                            var elapsed = age();
                            gameAgeMs = elapsed;
                            nextCapture = stamp + Math.Max(80, elapsed);
                            result = delivery.Invoke(null, [lane, result, elapsed, lifetime])!;
                            if (elapsed > 1200 && pending.Invoke(null, [lane, result, stamp, stamp + elapsed]) is false)
                            {
                                reset.Invoke(null, [lane]);
                                region = null;
                            }
                        }
                        var state = result.GetType();
                        var obs = (MinimapObservation?)state.GetProperty("Observation")!.GetValue(result);
                        if (obs != null && gameAgeMs > lifetime) throw new InvalidDataException("游戏侧显示了过期位置");
                        var expected = blank ? "" : f.Expected;
                        if (obs != null && expected != null && obs.Location.MapId != expected)
                            throw new InvalidDataException($"{f.File} 预期 {expected}，实际显示 {obs.Location.MapId}");
                        // 复用正式入口的攻略裁切等待与失锁计时。仅同一来源重搜时保留短时楼层提示。
                        if (obs != null)
                        {
                            type.GetField("FailureSince")!.SetValue(lane, 0L);
                            if (region == null && deferCrop.Invoke(null, [lane, full.Size(), obs.Region, stamp]) is false)
                                region = obs.Region;
                        }
                        else
                        {
                            var waiting = (bool)state.GetProperty("ScenePending")!.GetValue(result)!
                                || gameAge && pending.Invoke(null, [lane, result, stamp, stamp + gameAgeMs!.Value]) is true;
                            if (!waiting && region != null && state.GetProperty("WidenSearch")!.GetValue(result) is true)
                            {
                                resetSearch.Invoke(null, [lane]);
                                region = null;
                            }
                            else if (resetIfStalled.Invoke(null, [lane, stamp, waiting, region != null]) is true)
                                region = null;
                        }
                        var diagnostics = (MapTrackingDiagnostics)state.GetProperty("Diagnostics")!.GetValue(result)!;
                        Console.WriteLine(JsonSerializer.Serialize(new { f.Bvid, f.Part, f.Ms, f.File, f.Sha256, black, expected,
                            gameAgeMs, hudHeight, resized, sampleMs = stamp - clock, cropWidth = cropped?.Width,
                            map = obs?.Location.MapId, position = obs?.Location.Position, regionWidth = obs?.Region.Width,
                            state = state.GetProperty("MatchState")!.GetValue(result),
                            diagnostics.ReferenceAgeMs, diagnostics.LocalFailureState, diagnostics.AbsoluteFailureStage,
                            diagnostics.VerifiedMotion,
                            diagnostics.TemporalMatchMs, diagnostics.LocalMatchMs, diagnostics.GlobalMatchMs,
                            diagnostics.UsedContrastRetry, heading = obs?.Location.PlayerHeading,
                            headingConfidence = obs?.Location.HeadingConfidence,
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
