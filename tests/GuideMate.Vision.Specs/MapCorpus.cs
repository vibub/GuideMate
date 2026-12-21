using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

internal static class MapCorpus
{
    private sealed record Frame(string File, string Group, string Split, string Sha256, string? Expected, int[]? Hud,
        double[]? Anchor, double[]? World, double? Heading, int[]? OverlapHud = null);
    private sealed record LayerSample(string Layer, int X, int Y, int Side);
    private sealed record LayerPair(LayerSample A, LayerSample B);
    private sealed record SwitchFrame(string File, string Sha256, string Bvid, int Part, int Ms, string Expected);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // 位置由清单固定，与运行中的候选投票、索引密度及识别结果无关。仅在本地生成合成 HUD。
    public static async Task PrepareLayerProbesAsync(string manifest, string packageFile, string output)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        var package = doc.RootElement.GetProperty("package");
        await using var input = File.OpenRead(packageFile);
        if (input.Length != package.GetProperty("bytes").GetInt64()
            || Convert.ToBase64String(await SHA512.HashDataAsync(input)) != package.GetProperty("sha512").GetString())
            throw new InvalidDataException("地图包与测试清单不符。");
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
            throw new IOException("楼层抽查需要空的测试输出目录。");
        Directory.CreateDirectory(output);
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var frames = new List<Frame>();
        var offsets = new List<Frame>();
        // 两张分层图的圆心在世界坐标上重合。直接固定各自的底图像素，避免用待测的
        // 世界坐标换算去生成自己的预期结果。每个方向都从空白跟踪状态开始。
        var pairs = doc.RootElement.GetProperty("switchProbes").Deserialize<LayerPair[]>(Json)!;
        var samples = pairs.SelectMany(p => new[] { p.A, p.B }).Distinct().ToLookup(s => s.Layer);
        var aligned = new Dictionary<LayerSample, Frame>();
        foreach (var item in doc.RootElement.GetProperty("probeCenters").EnumerateObject())
        {
            var id = item.Name;
            if (!id.StartsWith("Teyvat/LayeredMap_", StringComparison.Ordinal)
                || id[7..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                throw new InvalidDataException(id);
            var source = zip.GetEntry($"contentFiles/any/any/Assets/Map/{id}_gray.webp")
                ?? throw new InvalidDataException("缺少分层底图：" + id);
            using var buffer = new MemoryStream();
            await using (var stream = source.Open()) await stream.CopyToAsync(buffer);
            using var atlas = Cv2.ImDecode(buffer.ToArray(), ImreadModes.Color);
            var x = item.Value[0].GetInt32();
            var y = item.Value[1].GetInt32();
            frames.Add(WriteProbe(output, id, atlas, x, y, 300, 142, ""));
            offsets.Add(WriteProbe(output, id, atlas, x + 39, y - 25, 284, 118, "-0"));
            offsets.Add(WriteProbe(output, id, atlas, x - 43, y + 29, 316, 162, "-1"));
            foreach (var s in samples[id])
            {
                if (s.Side <= 0 || s.Side % 2 != 0 || s.X < s.Side / 2 || s.X + s.Side / 2 > atlas.Width
                    || s.Y < s.Side / 2 || s.Y + s.Side / 2 > atlas.Height)
                    throw new InvalidDataException("跨层抽查区域超出范围：" + id);
                aligned.Add(s, WriteProbe(output, id, atlas, s.X, s.Y, s.Side, 142, "", $"switch-{aligned.Count}-"));
            }
        }
        await File.WriteAllTextAsync(Path.Combine(output, "frames.json"), JsonSerializer.Serialize(frames));
        await File.WriteAllTextAsync(Path.Combine(output, "offsets.json"), JsonSerializer.Serialize(offsets));
        var switches = new List<object>();
        for (var i = 0; i < pairs.Length; i++)
        {
            var pair = pairs[i];
            foreach (var part in new[] { 1, 2 })
            foreach (var ms in new[] { 0, 100, 1000, 1100, 1200, 1300, 1400 })
            {
                // 连续回放工具会另跑一遍，在 1000 ms 处将最后一张原层画面替换为黑帧。
                var sample = aligned[(ms <= 1000) == (part == 1) ? pair.A : pair.B];
                switches.Add(new { sample.File, Bvid = $"switch-{i}", Part = part, Ms = ms, sample.Sha256, sample.Expected });
            }
        }
        await File.WriteAllTextAsync(Path.Combine(output, "switches.json"), JsonSerializer.Serialize(switches));
        Console.WriteLine($"已生成 {frames.Count} 张定点楼层抽查图、{offsets.Count} 张偏移抽查图、{pairs.Length} 对同坐标楼层。");
    }

    private static Frame WriteProbe(string output, string id, Mat atlas, int x, int y, int side, int size, string suffix, string prefix = "")
    {
        var shifted = suffix.Length > 0;
        var center = shifted ? new Point(122, 92) : new Point(117, 86);
        var radius = size / 2;
        var hudRect = new Rect(center.X - radius, center.Y - radius, size, size);
        x = Math.Clamp(x, side / 2, atlas.Width - side / 2);
        y = Math.Clamp(y, side / 2, atlas.Height - side / 2);
        using var crop = new Mat(atlas, new Rect(x - side / 2, y - side / 2, side, side));
        using var scaled = new Mat();
        Cv2.Resize(crop, scaled, hudRect.Size, interpolation: InterpolationFlags.Area);
        if (shifted)
        {
            // 偏移组同时改变底色、缩放、遮挡和 JPEG 质量，独立于定点组评分。
            var rows = scaled.AsRows<Vec3b>();
            for (var j = 0; j < size; j++)
            {
                var row = rows[j];
                for (var i = 0; i < size; i++)
                {
                    var value = row[i].Item0;
                    row[i] = new((byte)(value * .88 + 20), (byte)(value * .84 + 18), (byte)(value * .82 + 14));
                }
            }
        }
        using var mask = new Mat(size, size, MatType.CV_8UC1, Scalar.Black);
        Cv2.Circle(mask, new(radius, radius), radius - 1, Scalar.White, -1);
        using var frame = new Mat(720, 1280, MatType.CV_8UC3, Scalar.All(shifted ? 50 : 40));
        using var hud = new Mat(frame, hudRect);
        scaled.CopyTo(hud, mask);
        Cv2.Circle(frame, center, radius - 1, Scalar.All(shifted ? 211 : 215), 2);
        Point At(int dx, int dy) => new(center.X + dx, center.Y + dy);
        Cv2.FillPoly(frame, [new[] { At(0, -10), At(8, 9), At(0, 4), At(-8, 9) }], new Scalar(255, 220, 20));
        Point[] icons = shifted ? [At(38, -16), At(-24, 9), At(-17, -28), At(18, 29)] : [At(-35, -26), At(34, -16), At(19, 31)];
        foreach (var point in icons) Cv2.Circle(frame, point, 4, Scalar.All(shifted ? 245 : 255), -1);
        Cv2.ImEncode(".jpg", frame, out var jpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, shifted ? 83 : 88)]);
        using var decoded = Cv2.ImDecode(jpeg, ImreadModes.Color);
        Cv2.ImEncode(".png", decoded, out var bytes);
        var file = prefix + id[7..] + suffix + ".png";
        File.WriteAllBytes(Path.Combine(output, file), bytes);
        return new(file, id, shifted ? "offsets" : "atlas", Convert.ToHexString(SHA256.HashData(bytes)), id,
            [hudRect.X, hudRect.Y, size, size], [center.X, center.Y], [x, y], null);
    }

    public static void CheckOverlap(string manifest)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var samples = JsonSerializer.Deserialize<SwitchFrame[]>(File.ReadAllText(manifest), Json)!;
        var attempts = 0; var compared = 0; var self = 0;
        MinimapOverlap? Read(SwitchFrame frame)
        {
            var bytes = File.ReadAllBytes(Path.Combine(root, frame.File));
            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(frame.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("分层截图与清单不符：" + frame.File);
            using var image = Cv2.ImDecode(bytes, ImreadModes.Color);
            // 对照 WriteProbe 中的同坐标切换图。直接提供正确裁切，绕过底图及历史层的保护。
            return MinimapOverlap.Read(image, new(46, 15, 142, 142));
        }
        foreach (var pair in samples.GroupBy(f => (f.Bvid, f.Part)))
        {
            var first = pair.Single(f => f.Ms == 0);
            var second = pair.Single(f => f.Ms == 1100);
            if (first.Expected == second.Expected) throw new InvalidDataException("预期两张不同楼层的图片。");
            attempts++;
            var a = Read(first); var b = Read(second);
            if (a?.ProjectTo(a) != null) self++;
            if (a == null || b == null) continue;
            compared++;
            if (a.ProjectTo(b) != null) throw new InvalidDataException($"跨层误投影 {first.File} → {second.File}");
        }
        if (attempts == 0 || compared < attempts * .7 || self < attempts * .7)
            throw new InvalidDataException($"相对位置样本不足，{attempts} 个方向、{compared} 对提取成功、{self} 个自身匹配。");
        Console.WriteLine($"相对位置：{attempts} 个方向、{compared} 对提取成功、{self} 个自身匹配，无跨层误投影。");
    }

    public static async Task PrepareAtlasAsync(string manifest, string profile)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
        var package = doc.RootElement.GetProperty("package");
        var version = Version.Parse(package.GetProperty("version").GetString()!);
        var existing = await BuiltInMapAssets.FindCachedAsync(profile, default);
        if (existing?.Version == version && existing.Maps.Count == package.GetProperty("maps").GetInt32())
        {
            if (doc.RootElement.TryGetProperty("probeCenters", out _) && !existing.HasLayerLayout)
                throw new IOException("此目录为旧格式索引。请为分层基准另选空的隔离目录。");
            return;
        }
        if (Directory.Exists(profile) && Directory.EnumerateFileSystemEntries(profile).Any())
            throw new IOException("请为此基准指定空的隔离资料目录。");
        var update = new BuiltInMapAssets.MapUpdate(version, package.GetProperty("bytes").GetInt64(),
            package.GetProperty("sha512").GetString()!);
        await BuiltInMapAssets.DownloadMultiMapUpdateAsync(profile, update, MapAtlasSet.BuildAssets, null, default);
    }

    public static async Task RunAsync(string manifest, string profile, string mode, string? ablation)
    {
        using var process = Process.GetCurrentProcess();
        var startup = Stopwatch.GetTimestamp();
        var pairedHud = mode.StartsWith("dual-hud-", StringComparison.Ordinal);
        var hudHeight = MapHudSimulation.Height(pairedHud ? mode[5..] : mode);
        if (hudHeight == 0 && mode is not ("single" or "game" or "dual" or "diagnose" or "overlap" or "crop" or "insets"))
            throw new ArgumentException("Choose single, game, dual, diagnose, overlap, crop, insets, hud-<height> or dual-hud-<height> (720/1080/1440).");
        var json = File.ReadAllText(manifest);
        var samples = mode == "insets" ? InsetCrops(json) : JsonSerializer.Deserialize<Frame[]>(json, Json)!;
        var root = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var assets = await BuiltInMapAssets.FindCachedAsync(profile, default)
            ?? throw new InvalidDataException("缺少已校验的地图资源。");
        if (assets.Version != new Version(1, 0, 28) || assets.Maps.Count != 284)
            throw new InvalidDataException("v1 基准需要 BetterGI 1.0.28 的 284 张地图。");
        if (ablation is not (null or "--without-spatial" or "--without-rim" or "--without-priority"))
            throw new ArgumentException("Unknown ablation: " + ablation);
        var verifiedMs = Stopwatch.GetElapsedTime(startup).TotalMilliseconds;
        using var atlas = new MapAtlasSet(assets.Directory, assets.Maps)
        {
            UseSpatialVotes = ablation != "--without-spatial", UseHudRim = ablation != "--without-rim",
            UseCandidatePriority = ablation != "--without-priority"
        };
        atlas.WarmUpScenes();
        var surface = atlas.GetLocator(BuiltInMapAssets.SurfaceMap.Id);
        process.Refresh();
        var ready = Stopwatch.GetTimestamp();
        var readyCpu = process.TotalProcessorTime;
        var readyWorkingSet = process.WorkingSet64;
        var allocated = GC.GetTotalAllocatedBytes();
        foreach (var sample in samples)
        {
            var png = File.ReadAllBytes(Path.Combine(root, sample.File));
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
            if (!hash.Equals(sample.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("样本哈希与固定清单不符：" + sample.File);
            using var frame = Cv2.ImDecode(png, ImreadModes.Color);
            if (frame.Empty()) throw new InvalidDataException(sample.File);
            // 在计时前缩放整张视频帧。游戏入口不接收原片的选区或箭心。
            using var window = hudHeight > 0 ? MapHudSimulation.Create(frame, hudHeight) : null;
            string ProbeGame(bool diagnose) => Probe(window!, sample with { Hud = null, Anchor = null }, atlas,
                true, diagnose, hudHeight: hudHeight);
            if (mode == "dual" || pairedHud)
            {
                // 两路共享索引并同时起跑，攻略端始终接收未经缩放的原图。
                using var go = new Barrier(2);
                var pair = await Task.WhenAll(new[] { false, true }.Select(game => Task.Run(() =>
                {
                    go.SignalAndWait();
                    return game && window != null ? ProbeGame(false) : Probe(frame, sample, atlas, game, false);
                })));
                foreach (var row in pair) Console.WriteLine(row);
            }
            else if (window != null) Console.WriteLine(ProbeGame(true));
            else if (mode is "crop" or "insets")
            {
                if (sample.Hud is not [var x, var y, var width, var height])
                    throw new InvalidDataException("手动选区回放缺少固定裁切：" + sample.File);
                using var cropped = new Mat(frame, new Rect(x, y, width, height));
                Console.WriteLine(Probe(cropped, sample, atlas, false, true, automatic: false));
            }
            else if (mode == "overlap") await ProbeOverlapAsync(frame, sample, atlas, root);
            else Console.WriteLine(Probe(frame, sample, atlas, mode == "game", mode is "diagnose" or "game"));
        }
        var replay = Stopwatch.GetElapsedTime(ready);
        process.Refresh();
        var cpu = process.TotalProcessorTime;
        const int mib = 1024 * 1024;
        Console.Error.WriteLine($"输入 {samples.Length} 张，地图 {assets.Version} / {assets.Maps.Count} 张，进程峰值工作集 {process.PeakWorkingSet64 / mib} MiB。");
        // JSONL 标准输出仍然只有逐帧记录。标准错误的统计不包含调用方、浏览器及游戏进程。
        Console.Error.WriteLine(JsonSerializer.Serialize(new
        {
            verifiedMs, atlas.ReadSamplesMs, atlas.BuildSamplesMs, surface.ReadMs, surface.DecodeMs, surface.BuildMs,
            atlas.IdleLayerBytes, atlas.TerrainBytes,
            readyMs = Stopwatch.GetElapsedTime(startup, ready).TotalMilliseconds,
            readyMiB = readyWorkingSet / mib, replayMs = replay.TotalMilliseconds,
            replayCpuMs = (cpu - readyCpu).TotalMilliseconds, processCpuMs = cpu.TotalMilliseconds,
            replayAllocatedMiB = (GC.GetTotalAllocatedBytes() - allocated) / mib,
            finalMiB = process.WorkingSet64 / mib, peakMiB = process.PeakWorkingSet64 / mib,
            finalPrivateMiB = process.PrivateMemorySize64 / mib, threads = process.Threads.Count
        }));
    }

    // 每对相邻楼层的两个方向各取一次起点。沿用 WriteProbe 的固定箭心，逐步裁掉外圈，
    // 模拟只剩共用墙面的选区。清单中的楼层仅用于外部评分，搜索入口不接收提示。
    private static Frame[] InsetCrops(string json)
    {
        var starts = JsonSerializer.Deserialize<SwitchFrame[]>(json, Json)!.Where(f => f.Ms == 0).ToArray();
        return (from size in new[] { 142, 130, 118, 112, 106, 100 }
                from start in starts
                select new Frame(start.File, size.ToString(), $"{start.Bvid}/{start.Part}", start.Sha256, start.Expected,
                    [117 - size / 2, 86 - size / 2, size, size], null, null, null)).ToArray();
    }

    private static async Task ProbeOverlapAsync(Mat image, Frame frame, MapAtlasSet atlas, string root)
    {
        if (!string.IsNullOrEmpty(frame.Expected)) return;
        var hit = atlas.Search(image, true, false, null);
        var measured = hit.FailureStage == "terrain" ? hit.EvidenceRegion?.Region : null;
        if (measured == null && frame.OverlapHud == null) return;
        // 用原片同一时刻和 600 ms 后的画面模拟另一侧的小 HUD。分别给定正确裁切和
        // 让游戏侧从整帧独立重找，不能视为真实游戏输入或绝对楼层真值。
        var region = frame.OverlapHud is [var x, var y, var w, var h] ? new Rect(x, y, w, h) : measured!.Value;
        var guideView = measured is { } detected ? MinimapOverlap.Read(image, detected, fullFrame: true) : null;
        var manualView = frame.OverlapHud == null ? guideView : MinimapOverlap.Read(image, region);
        MinimapOverlap? initialGame = null;
        void Compare(Mat other, int delay, string sha256)
        {
            using var source = new Mat(other, region);
            using var small = new Mat();
            Cv2.Resize(source, small, new(144, (int)Math.Round(144d * region.Height / region.Width)),
                interpolation: InterpolationFlags.Area);
            Cv2.ImEncode(".jpg", small, out var jpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, 90)]);
            using var game = Cv2.ImDecode(jpeg, ImreadModes.Color);
            var gameView = MinimapOverlap.Read(game, new(0, 0, game.Width, game.Height));
            var at = gameView != null ? manualView?.ProjectTo(gameView) : null;
            MapPoint? delta = null;
            if (at is { } p && gameView!.View.PlayerPixel is { } center)
            {
                var q = gameView.View.ToMinimap(p);
                delta = new((q.X - center.X) * region.Width / game.Width, (q.Y - center.Y) * region.Height / game.Height);
            }
            var inset = MapHudSimulation.Inset(720);
            using var full = MapHudSimulation.Create(other, 720);
            var checkedRegions = new List<MapCropComparison>();
            var search = atlas.Search(full, true, true, null, compared: checkedRegions.Add);
            var found = search is { Ambiguous: false, FailureStage: "terrain", EvidenceRegion: { } candidate }
                ? MinimapOverlap.Read(full, candidate.Region, fullFrame: true) : null;
            var auto = found == null ? null : guideView?.ProjectTo(found);
            if (delay == 0) initialGame = found;
            var retry = initialGame == null ? null : MinimapOverlap.Read(full, initialGame.Region, fullFrame: true);
            var tracked = retry != null && initialGame!.ProjectTo(retry) != null;
            MapPoint? automaticDelta = null;
            if (auto is { } target && found!.View.PlayerPixel is { } anchor)
            {
                var q = found.View.ToMinimap(target);
                automaticDelta = new((q.X - anchor.X) * other.Width / inset.Width,
                    (q.Y - anchor.Y) * other.Height / inset.Height);
            }
            Console.WriteLine(JsonSerializer.Serialize(new { frame.File, frame.Expected, delay, sha256,
                guide = guideView != null, game = gameView != null, delta, automatic = auto != null, automaticDelta,
                search.FailureStage, search.MapId, region.X, region.Y, region.Width, region.Height, frame.OverlapHud,
                widthGame = search.EvidenceRegion?.Region.Width,
                gameDetected = found != null, tracked, recropped = retry != null,
                pairedRetry = retry != null && guideView?.ProjectTo(retry) != null,
                crops = checkedRegions.Select(c => new { c.Crop.Region.X, c.Crop.Region.Y, c.Crop.Region.Width,
                    c.Crop.Region.Height, c.Scale, c.RawPoints, c.MaskedPoints, c.ElapsedMs }) }));
            if ((at != null || auto != null) && frame.Expected == "") throw new InvalidDataException("负例误投影：" + frame.File);
        }
        Compare(image, 0, frame.Sha256);
        if (frame.Expected != null) return;
        var video = Path.Combine(root, "media", Path.GetFileName(Path.GetDirectoryName(frame.File)) + ".mp4");
        var time = int.Parse(Path.GetFileNameWithoutExtension(frame.File)) + 600;
        var png = await VideoAnalysis.PreviewAsync(VideoAnalysis.FindFfmpeg()!, video, time / 1000d);
        using var later = Cv2.ImDecode(png, ImreadModes.Color);
        Compare(later, 600, Convert.ToHexString(SHA256.HashData(png)));
    }

    private static string Probe(Mat image, Frame frame, MapAtlasSet maps, bool game, bool diagnose, bool automatic = true,
        int? hudHeight = null)
    {
        var crops = new List<MapCropComparison>();
        var watch = Stopwatch.StartNew();
        var hit = maps.Search(image, automatic, game, null, () => watch.ElapsedMilliseconds >= 1200, diagnose ? crops.Add : null);
        var ms = watch.Elapsed.TotalMilliseconds;
        var expected = frame.Expected;
        var position = hit.Observation?.Location.Position;
        bool? candidate = string.IsNullOrEmpty(expected) ? null : hit.Candidates.Contains(expected);
        string? croppedMap = null;
        MapPoint? knownFloor = null;
        bool? arrow = null, correctRegion = null, candidateInHud = null;
        double? arrowError = null, error = null, headingError = null;
        if (diagnose && automatic && frame.Hud is { Length: 4 } box)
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
            {
                using var locator = maps.AcquireLocator(expected);
                knownFloor = locator.Value.Locate(crop, playerPixel: anchor)?.Position;
            }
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
            hudHeight, center = hit.Observation is { Region: var area, Location.PlayerPixel: { } atPixel }
                ? new MapPoint(area.X + atPixel.X, area.Y + atPixel.Y) : (MapPoint?)null,
            map = hit.MapId, position, correct = expected == null ? (bool?)null : string.IsNullOrEmpty(expected)
                ? hit.Observation == null : hit.MapId == expected && position.HasValue,
            ms, hit.CropCount, hit.RimMs, hit.ExtractMs, hit.VoteMs, hit.GeometryMs, hit.Diagnostics.LockWaitMs, expired = hit.FailureStage == "expired" || ms >= 1200, hit.FailureStage, hit.Ambiguous,
            candidate, compared = hit.Candidates, candidateInHud, correctRegion, arrow, arrowError, croppedMap, knownFloor,
            crops = diagnose ? crops.Select(c => new { c.Crop.Region.X, c.Crop.Region.Y, c.Crop.Region.Width,
                c.Crop.Region.Height, c.Crop.Player, c.Scale, c.Enhanced, c.UsedChroma, channel = c.Channel.ToString(), c.FeatureWidth, c.CombinedScales, c.RawPoints, c.MaskedPoints, c.ElapsedMs,
                count = c.Maps.Count, c.FirstBatchSize, c.DeferredMaps, c.StrongestInliers, c.Supplemental, c.CandidateMs, c.Layers }) : null,
            hit.UsedContrastRetry, hit.UsedEnlargement, hit.VerifiedNativeDetail,
            worldPixelError = error, headingError });
    }

    private static double Distance(MapPoint a, MapPoint b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
