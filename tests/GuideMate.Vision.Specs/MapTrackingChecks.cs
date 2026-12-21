using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;
using System.Diagnostics;
using System.Text.Json;

internal static class MapTrackingChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("FAILED: " + name);
            Console.WriteLine("PASS map: " + name); checks++;
        }
        using var atlas = new Mat(1000, 1200, MatType.CV_8UC3, new Scalar(90, 110, 70));
        var random = new Random(751);
        for (var i = 0; i < 2500; i++)
        {
            var p = new Point(random.Next(1200), random.Next(1000));
            Cv2.Circle(atlas, p, random.Next(2, 13), new Scalar(random.Next(255), random.Next(255), random.Next(255)), random.Next(1, 3));
        }
        var watch = Stopwatch.StartNew();
        using var locator = new MapLocator(atlas);
        CheckMotionScores(Check);
        CheckColorMotion(locator, Check);
        CheckLayerTone(locator, Check);
        using var guide = new Mat(atlas, new Rect(360, 250, 240, 240));
        using var player = new Mat(atlas, new Rect(410, 280, 240, 240));
        var guideFix = locator.Locate(guide); var playerFix = locator.Locate(player);
        Check(guideFix != null && Distance(guideFix.Position, new(480, 370)) < 2, "攻略独立定位到已知底图坐标");
        Check(playerFix != null && Distance(playerFix.Position, new(530, 400)) < 2, "玩家独立定位到已知底图坐标");
        Check(Distance(playerFix!.ToMinimap(guideFix!.Position), new(70, 90)) < 2, "两路坐标投影到玩家地图");
        using var compressed = new Mat();
        Cv2.Resize(guide, compressed, new(192, 192));
        Cv2.ImEncode(".jpg", compressed, out var jpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, 65)]);
        using var decoded = Cv2.ImDecode(jpeg, ImreadModes.Color);
        var scaled = locator.Locate(decoded);
        Check(scaled != null && Distance(scaled.Position, new(480, 370)) < 3, "缩放与有损压缩后位置一致");
        using var covered = guide.Clone();
        Cv2.Circle(covered, new(120, 120), 18, Scalar.White, -1);
        var masked = locator.Locate(covered);
        Check(masked != null && Distance(masked.Position, new(480, 370)) < 3, "中心玩家图标不影响定位");
        using var coast = guide.Clone();
        Cv2.Rectangle(coast, new Rect(0, 0, 160, 240), new Scalar(90, 110, 70), -1);
        var coastFix = locator.Locate(coast);
        Check(coastFix != null && Distance(coastFix.Position, new(480, 370)) < 3,
            "大面积无纹理海水时以单侧二维地形定位");
        using var narrowStrip = guide.Clone();
        Cv2.Rectangle(narrowStrip, new Rect(0, 0, 180, 240), new Scalar(90, 110, 70), -1);
        Cv2.Rectangle(narrowStrip, new Rect(196, 0, 44, 240), new Scalar(90, 110, 70), -1);
        Check(locator.Locate(narrowStrip) == null, "近乎直线的狭窄地形不能放宽空间分布检查");
        Check(locator.Locate(covered, true) == null, "无玩家箭头的大地图或过场不显示标记");
        using var hud = guide.Clone();
        Cv2.FillPoly(hud, [new Point[] { new(120, 108), new(129, 131), new(120, 125), new(111, 131) }], new Scalar(255, 220, 20));
        Check(locator.Locate(hud, true) != null, "中心玩家箭头存在时可定位小地图");
        using var tracker = new MinimapTracker();
        Check(tracker.Locate(hud, locator, false, false, 0) != null, "连续跟踪首次绝对定位");
        using var moving = new Mat(atlas, new Rect(416, 286, 240, 240));
        using var movingHud = moving.Clone();
        Cv2.FillPoly(movingHud, [new Point[] { new(120, 108), new(129, 131), new(120, 125), new(111, 131) }], new Scalar(255, 220, 20));
        // 超出快速跟踪范围时应由绝对定位恢复，不能复用旧坐标。
        var relocated = tracker.Locate(movingHud, locator, false, false, 400);
        Check(relocated != null && Distance(relocated.Location.Position, new(536, 406)) < 3, "大位移重新定位而非冻结旧坐标");
        using var translated = new Mat(atlas, new Rect(419, 288, 240, 240));
        using var translatedHud = translated.Clone();
        Cv2.FillPoly(translatedHud, [new Point[] { new(120, 108), new(129, 131), new(120, 125), new(111, 131) }], new Scalar(255, 220, 20));
        var fast = tracker.Locate(translatedHud, locator, false, false, 500);
        Check(fast != null && tracker.UsedTemporalMatch && Distance(fast.Location.Position, new(539, 408)) < 2, "地形平移快速更新玩家世界坐标");
        var refreshed = tracker.Locate(translatedHud, locator, false, false, 2000);
        Check(refreshed != null && !tracker.UsedTemporalMatch && Distance(refreshed.Location.Position, new(539, 408)) < 2, "邻域底图重新锚定绝对坐标");
        tracker.Reset();
        Check(tracker.Locate(translatedHud, locator, false, false, 2100) != null && !tracker.UsedTemporalMatch, "切换来源重置跟踪及邻域索引");
        using var blank = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
        Check(locator.Locate(blank) == null, "黑帧不产生位置");
        Check(tracker.Locate(blank, locator, false, false, 2200) == null, "地图消失立即结束快速跟踪");
        using var hudTracker = new MinimapTracker();
        Check(hudTracker.Locate(hud, locator, false, false, 0) != null, "固定中心跟踪先确认原始地图");
        using var hiddenArrow = translated.Clone();
        Cv2.Circle(hiddenArrow, new(120, 120), 18, Scalar.White, -1);
        var withoutArrow = hudTracker.LocateCropped(hiddenArrow, locator, 400, fixedPlayerCenter: true);
        Check(withoutArrow != null && Distance(withoutArrow.Location.Position, new(539, 408)) < 3,
            "游戏箭头遮挡时仍由当前地形更新位置而非沿用旧坐标");
        Check(hudTracker.LocateCropped(blank, locator, 500, fixedPlayerCenter: true) == null,
            "固定中心不能在地图消失后输出旧位置");
        hudTracker.Reset();
        Check(hudTracker.LocateCropped(hiddenArrow, locator, 600, fixedPlayerCenter: true) == null,
            "未锁定地图时不能跳过首次箭头确认");
        using var unrelated = new Mat(240, 240, MatType.CV_8UC3, Scalar.Black);
        for (var i = 0; i < 300; i++) Cv2.Line(unrelated, new(random.Next(240), random.Next(240)), new(random.Next(240), random.Next(240)), Scalar.White, 1);
        Check(locator.Locate(unrelated) == null, "无关场景不产生位置");
        var confirmation = new MapTrackConfirmation();
        var offset = locator.Locate(guide, playerPixel: new(80, 100));
        Check(offset != null && Distance(offset.Position, new(440, 350)) < 2, "裁切偏心玩家使用实际箭头坐标");
        var shifted = new MapLocation(1, 0, 360, 250, 240, 240, 1) { PlayerPixel = new(80, 100) };
        var recropped = new MapLocation(1, 0, 400, 270, 160, 180, 1) { PlayerPixel = new(40, 80) };
        Check(confirmation.Accept(shifted) == null && confirmation.Accept(recropped) != null, "选区改变但玩家世界坐标不变可确认");
        confirmation.Reset();
        using var autoBlank = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
        Check(MinimapDetector.FindCandidates(autoBlank).Count == 0, "自动模式拒绝空画面");
        Cv2.Circle(autoBlank, new(150, 150), 20, new Scalar(255, 220, 20), -1);
        Check(MinimapDetector.FindCandidates(autoBlank).Count == 0, "自动模式拒绝圆形青色图标");
        foreach (var center in new[] { new Point(140, 140), new Point(640, 360) })
        {
            autoBlank.SetTo(Scalar.Black);
            Cv2.Circle(autoBlank, center, 100, Scalar.White, 2);
            Cv2.FillPoly(autoBlank, [new Point[] { new(center.X, center.Y - 14), new(center.X + 11, center.Y + 14), new(center.X, center.Y + 7), new(center.X - 11, center.Y + 14) }], new Scalar(255, 220, 20));
            var candidates = MinimapDetector.FindCandidates(autoBlank);
            Check(candidates.Any(c => Distance(new(c.Region.X + c.Player.X, c.Region.Y + c.Player.Y), new(center.X, center.Y)) < 4), "自动寻找不同位置的玩家箭头 " + center);
            Check(candidates.Any(c => MinimapDetector.IsGameHudCandidate(c, 1280, 720)) == (center.X == 140), "游戏 HUD 限定左上角 " + center);
        }
        var topZoom = new Point(19, 286);
        var bottomZoom = new Point(19, 434);
        foreach (var point in new[] { topZoom, bottomZoom })
        {
            Point[] diamond = [new(point.X - 7, point.Y), new(point.X, point.Y - 7),
                new(point.X + 7, point.Y), new(point.X, point.Y + 7)];
            Cv2.Polylines(autoBlank, [diamond], true, Scalar.White, 2);
        }
        Check(MinimapDetector.FindCandidates(autoBlank).Count > 0, "零散菱形图标不妨碍识别移位小地图");
        foreach (var x in new[] { 15, 23 })
            Cv2.Line(autoBlank, new(x, topZoom.Y + 12), new(x, bottomZoom.Y - 12), new Scalar(130, 130, 130));
        Check(MinimapDetector.FindCandidates(autoBlank).Count == 0, "完整大地图缩放条排除青色玩家箭头形成的错误选区");
        using (var touching = autoBlank.Clone())
        {
            using var previousBar = new Mat(touching, new Rect(0, 0, 40, touching.Height));
            previousBar.SetTo(Scalar.Black);
            foreach (var y in new[] { 286, 300, 434 })
                Cv2.Polylines(touching, [new Point[] { new(25, y), new(32, y - 7),
                    new(39, y), new(32, y + 7) }], true, Scalar.White, 2);
            Check(!MinimapDetector.IsFullMap(touching), "贴在一起的菱形没有双轨时仍保留地图候选");
            foreach (var x in new[] { 28, 36 })
                Cv2.Line(touching, new(x, 312), new(x, 423), Scalar.All(130));
            Check(MinimapDetector.IsFullMap(touching), "滑块顶到缩放条端点时仍能排除大地图");
        }
        using (var inset = autoBlank.Clone())
        {
            using var previousBar = new Mat(inset, new Rect(0, 0, 40, inset.Height));
            previousBar.SetTo(Scalar.Black);
            var dim = Scalar.All(145);
            void Diamond(int y) => Cv2.Polylines(inset, [new Point[] { new(78, y), new(81, y - 3),
                new(84, y), new(81, y + 3) }], true, dim);
            Diamond(144);
            Diamond(207);
            Cv2.Line(inset, new(79, 149), new(79, 202), Scalar.All(60));
            Check(MinimapDetector.FindCandidates(inset).Count > 0, "偏移的菱形和单轨不拦截正常小地图");
            Cv2.Line(inset, new(83, 149), new(83, 202), Scalar.All(27));
            Check(MinimapDetector.FindCandidates(inset).Count > 0, "对比度不足的双轨不能单独判定大地图");
            Diamond(164);
            Check(MinimapDetector.FindCandidates(inset).Count == 0, "小窗缩放条的两端、滑块和暗双轨同时可见时拒绝大地图");
            // 传送面板打开后，亮端点在低阈值下融入矩形背景，暗端点只在低阈值下可见。
            Cv2.Rectangle(inset, new Rect(65, 203, 32, 16), Scalar.All(130), -1);
            Check(!MinimapDetector.IsFullMap(inset), "亮色背景遮住缩放条端点时不能靠滑块和单个端点排除小地图");
            dim = Scalar.White;
            Diamond(207);
            Check(MinimapDetector.IsFullMap(inset), "跨越明暗地形的缩放条须合并两档端点后核对双轨");
            using (var singleRail = inset.Clone())
            {
                Cv2.Line(singleRail, new(83, 149), new(83, 202), Scalar.Black);
                Check(!MinimapDetector.IsFullMap(singleRail), "两档亮度都有菱形但缺少另一侧轨道时保留小地图");
            }
            using var tracking = new MinimapTracker();
            Check(tracking.Locate(inset, locator, true, false, 100) == null
                && tracking.Diagnostics.AbsoluteFailureStage == "full_map", "单图全窗定位也排除偏移的大地图");
            tracking.AcceptAbsolute(autoBlank, locator, new(new(520, 240, 240, 240), guideFix!), 200);
            Check(tracking.Locate(inset, locator, true, false, 300) == null
                && tracking.MatchState == "full_map" && !tracking.HasFreshReference(300), "打开大地图后停止沿用跟踪位置");
        }
        Check(confirmation.Accept(guideFix) == null && confirmation.Accept(guideFix) != null, "必须连续两帧确认");
        Check(confirmation.Accept(guideFix with { Tx = guideFix.Tx + 500 }) == null, "拒绝单帧远距离跳变");
        Check(confirmation.Accept(null) == null && confirmation.Accept(guideFix) == null, "丢失后必须重新确认");
        confirmation.Reset(); Check(confirmation.Accept(guideFix) == null, "切集后清空跟踪");
        var old = JsonSerializer.Deserialize<AppSettings>("{\"Hotkeys\":{\"PlayPause\":\"Mouse4\"},\"Opacity\":0.7}")!;
        Check(old.AutoDetectMinimaps && old.MapTracking == null && old.Hotkeys["PlayPause"] == "Mouse4" && old.Opacity == .7, "旧资料默认自动检测且不重置热键和透明度");
        old.MapTracking = new("map.png", new(.1, .1, .2, .2), new(.05, .05, .1, .1));
        var roundtrip = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(old))!;
        Check(roundtrip.MapTracking == old.MapTracking && roundtrip.Hotkeys["PlayPause"] == "Mouse4", "地图配置保存且保留原热键");
        var temporary = Path.Combine(Path.GetTempPath(), "GuideMate-map-invalid-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        var archive = Path.Combine(temporary, "invalid.nupkg");
        var destination = Path.Combine(temporary, "resources");
        try
        {
            File.WriteAllText(archive, "invalid package");
            var rejected = false;
            try { BuiltInMapAssets.InstallArchiveAsync(archive, destination).GetAwaiter().GetResult(); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected && !Directory.Exists(destination), "资源摘要错误时不安装、不覆盖缓存");
            using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
            var cancelled = false;
            try { BuiltInMapAssets.InstallArchiveAsync(archive, destination, cancellation.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled && !Directory.Exists(destination), "取消安装时不产生资源文件");
            Check(!BuiltInMapAssets.IsReadyAsync(destination).GetAwaiter().GetResult(), "不存在的资源不被当作离线缓存");
        }
        finally { File.Delete(archive); Directory.Delete(temporary); }
        checks += MapFlickerChecks.Run();
        checks += MapNeighborhoodChecks.Run();
        checks += DenseMarkerChecks.Run();
        Console.WriteLine($"Map synthetic checks: {checks}; elapsed {watch.ElapsedMilliseconds} ms (not a game benchmark)");
        return checks;
    }
    private static void CheckLayerTone(MapLocator locator, Action<bool, string> check)
    {
        // 两层共享同一片墙体。缩窗压低通道的明暗差异，普通地形位移仍能匹配。
        using var source = new Mat(64, 64, MatType.CV_8UC3);
        var pixels = source.AsSpan<byte>();
        var random = new Random(578);
        for (var i = 0; i < pixels.Length; i += 3)
            pixels.Slice(i, 3).Fill((byte)random.Next(76, 165));
        Cv2.FillPoly(source, [new Point[] { new(32, 26), new(36, 37), new(32, 35), new(28, 37) }],
            new Scalar(255, 220, 20));

        var pose = new MapLocation(1, 0, 468, 468, 64, 64, 1) { PlayerPixel = new(32, 32) };
        bool Rechecks(int zones, int change)
        {
            using var altered = source.Clone();
            var changed = altered.AsSpan<byte>();
            for (var i = 0; i < zones; i++)
            {
                var x = i % 2 == 0 ? 14 : 40;
                var y = i < 2 ? 15 : 40;
                for (var v = y; v < y + 9; v++)
                for (var u = x * 3; u < (x + 10) * 3; u++)
                    changed[v * 64 * 3 + u] = (byte)(changed[v * 64 * 3 + u] + change);
            }
            using var tracker = new MinimapTracker();
            tracker.AcceptAbsolute(source, locator, new(new(0, 0, 64, 64), pose), 0);
            var found = tracker.LocateCropped(altered, locator, 100, fixedPlayerCenter: true, allowGlobalSearch: false);
            check(found != null && tracker.UsedTemporalMatch, "相近通道的明暗变化仍有可靠的零位移支持");
            return tracker.LayerAppearanceChanged;
        }
        check(!Rechecks(1, 25), "小窗单个标记的明暗变化不触发跨层复核");
        check(Rechecks(4, 25) && Rechecks(4, -25), "小窗多处通道同向变亮或变暗必须重新核对当前楼层");
    }

    private static void CheckMotionScores(Action<bool, string> check)
    {
        const int side = 128, r = MaskedTerrainMotion.Search.CoarseRadius;
        using var terrain = new Mat(side, side, MatType.CV_8UC1);
        using var next = new Mat(terrain.Size(), MatType.CV_8UC1);
        using var mask = new Mat(terrain.Size(), MatType.CV_8UC1, Scalar.Black);
        var random = new Random(764);
        random.NextBytes(terrain.AsSpan<byte>());
        var search = new MaskedTerrainMotion.Search(terrain, mask, side);
        var scores = new double[2 * r + 1, 2 * r + 1];
        // 同一帧反复改变遮挡程度，平坦像素计零，遮挡像素不计入分母。
        for (var pass = 0; pass < 5; pass++)
        {
            random.NextBytes(next.AsSpan<byte>());
            if (pass == 1) next.SetTo(Scalar.Black);
            if (pass >= 2) Cv2.Rectangle(mask, new Rect(0, 0, pass == 4 ? side : pass * 30, side), Scalar.White, -1);
            search.SetCurrent(pass == 0 ? terrain : next, mask);
            search.ScoreGrid(scores);
            var same = search.HasTexture;
            for (var y = -r; y <= r; y++)
            for (var x = -r; x <= r; x++)
                same &= scores[y + r, x + r] == search.Score(x, y);
            check(same && (pass != 0 || scores[r, r] > .99) && (pass != 1 || scores[r, r] == 0)
                && (pass != 4 || scores[r, r] == -1), $"地形粗搜索第 {pass + 1} 组逐个核对全部位移和遮挡分母");
        }
    }

    private static void CheckColorMotion(MapLocator locator, Action<bool, string> check)
    {
        // 底色和短线的灰度均为 95，只有左上方的一小块亮纹能给出灰度位移。
        // 分开移动两种纹理，检验色差搜索没有直接沿用灰度候选。
        static Mat Crop(int grayDx, int colorDx, bool player = true, int light = 0)
        {
            var crop = new Mat(64, 64, MatType.CV_8UC3, Scalar.All(95 + light));
            for (var i = 0; i < 200; i++)
            {
                var x = 6 + i * 13 % 51 + colorDx;
                var y = 6 + (i * i * 11 + 23 * i) % 53;
                Cv2.Line(crop, new(x, y), new(x + i % 7 - 3, y + i * 6 % 9 - 4),
                    new Scalar(55 + light, 95 + light, 110 + light));
            }
            for (var i = 0; i < 22; i++)
            {
                var x = 15 + i * 7 % 14 + grayDx;
                var y = 15 + (i * 11 + i * i * 5) % 12;
                Cv2.Line(crop, new(x, y), new(x + i % 6 - 3, y + i * 5 % 7 - 3), Scalar.All(129 + light));
            }
            if (player)
                Cv2.FillPoly(crop, [new Point[] { new(32, 26), new(36, 37), new(32, 35), new(28, 37) }],
                    new Scalar(255, 220, 20));
            return crop;
        }

        using var reference = Crop(0, 0);
        using var moved = Crop(2, 2);
        using var original = moved.Clone();
        using var tracker = new MinimapTracker();
        var pose = new MapLocation(1, 0, 468, 468, 64, 64, 1) { PlayerPixel = new(32, 32) };
        tracker.AcceptAbsolute(reference, locator, new(new(0, 0, 64, 64), pose), 0);
        MinimapObservation? Read(Mat frame, int time, bool game = true)
            => tracker.LocateCropped(frame, locator, time, fixedPlayerCenter: game, allowGlobalSearch: false);

        var hit = Read(moved, 50);
        check(hit != null && tracker.UsedTemporalMatch && Math.Abs(hit.Location.Tx - 466) < .1
            && Math.Abs(hit.Location.Ty - 468) < .1, "小窗灰度支持范围不足时，色差独立验证本帧位移");
        using var conflict = Crop(2, -2);
        using var otherLayer = Crop(2, 2, light: 40);
        using var hidden = Crop(2, 2, player: false);
        using var blank = new Mat(reference.Size(), reference.Type(), Scalar.Black);
        check(Read(conflict, 90) == null && Read(otherLayer, 130) == null,
            "色差位移和灰度不符或对齐后楼层明暗改变时拒绝跟踪");
        check(Read(hidden, 170) == null && Read(blank, 210) == null && Read(moved, 250, game: false) == null,
            "没有本帧玩家、黑帧及非固定中心的攻略不启用小窗色差复核");
        check(Read(moved, 290) == hit && moved.AsSpan<byte>().SequenceEqual(original.AsSpan<byte>()),
            "失败后仍从绝对参考独立复核，重复查询不改写输入图像");
        check(Read(moved, 2600) == null && !tracker.UsedTemporalMatch, "旧色差参考不能延长绝对定位有效期");
    }

    private static double Distance(MapPoint a, MapPoint b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));
}
