using GuideMate.Core;
using GuideMate.Vision;
using OpenCvSharp;

internal static class DenseMarkerChecks
{
    private static readonly Scalar Cyan = new(255, 220, 20);

    public static int Run()
    {
        var checks = 0;
        var failures = new List<string>();
        void Check(bool ok, string name)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} dense map: {name}");
            if (!ok) failures.Add(name);
            checks++;
        }

        using var atlas = new Mat(580, 720, MatType.CV_8UC3, new Scalar(99, 106, 95));
        var random = new Random(8435);
        for (var i = 0; i < 9500; i++)
        {
            var value = random.Next(35, 198);
            Cv2.Circle(atlas, new(random.Next(atlas.Width), random.Next(atlas.Height)),
                random.Next(1, 5), new Scalar(value, value, value), -1);
        }

        using var locator = new MapLocator(atlas);
        const int originX = 103, originY = 97;
        using var first = Frame(atlas, originX, originY, 0);
        using var tracker = new MinimapTracker();
        var firstFix = tracker.Locate(first, locator, false, false, 0);
        Check(PositionError(firstFix, originX, originY) < 3, "密集地图冷启动取得已知坐标");

        using var screen = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
        using (var hud = new Mat(screen, new Rect(28, 18, 256, 256)))
        {
            first.CopyTo(hud);
            Cv2.Circle(hud, new(128, 128), 115, Scalar.White, 2);
        }
        for (var i = 0; i < 7; i++)
            DrawArrow(screen, new(560 + i % 4 * 150, 150 + i / 4 * 160), 1.7, i * 30);
        var autoFix = MinimapDetector.Locate(screen, locator, gameHud: true);
        Check(PositionError(autoFix, originX, originY) < 3, "全画面自动寻找游戏小地图时排除 HUD 外七个较大的箭形标记");

        // 游戏 HUD 先绘制地形和地图标记，最后才绘制完整的玩家箭头。
        using var terrain = new Mat(atlas, new Rect(originX, originY, 256, 256));
        using var crowdedMap = terrain.Clone();
        DrawMarkers(crowdedMap, 0);
        DrawNearbyMarkers(crowdedMap);
        using var screenWithoutPlayer = new Mat(screen.Size(), MatType.CV_8UC3, Scalar.Black);
        using (var tile = new Mat(screenWithoutPlayer, new Rect(28, 18, 256, 256)))
        {
            crowdedMap.CopyTo(tile);
            Cv2.Circle(tile, new(128, 128), 115, Scalar.White, 2);
        }
        using var layered = screenWithoutPlayer.Clone();
        DrawArrow(layered, new(156, 146), 1, 0);
        using var layeredTracker = new MinimapTracker();
        var layeredFix = layeredTracker.Locate(layered, locator, true, true, 0);
        var layeredError = PositionError(layeredFix, originX, originY);
        var layeredHeading = layeredFix?.Location.PlayerHeading;
        Check(layeredError < 3 && layeredFix!.Location.HeadingConfidence >= .65
            && layeredHeading is { } topAngle && AngleError(topAngle, 0) < 12,
            $"自动识别上层完整箭头与紧贴的白花、青标，坐标误差 {layeredError:F2} 像素，方向 {layeredHeading?.ToString("F1") ?? "未知"}");
        Check(MinimapDetector.Locate(screenWithoutPlayer, locator, gameHud: true) == null,
            "同一密集标记地图没有玩家箭头时，自动搜索不能把花、星或青色菱形认成玩家");

        var confirmedAutoAnchor = false;
        if (layeredFix != null)
        {
            using var noArrow = new Mat(screenWithoutPlayer, layeredFix.Region);
            var next = layeredTracker.LocateCropped(noArrow, locator, 80, fixedPlayerCenter: true);
            confirmedAutoAnchor = PositionError(next, originX, originY) < 3 && next?.Location.PlayerHeading == null;
        }
        Check(confirmedAutoAnchor, "自动模式首次确认的真实箭心在局部截图的箭头暂时消失后仍可用于定位");

        // 地形向左上滚动；同一批标记的部分行固定在屏幕上，其他行交替移位。
        for (var i = 1; i <= 3; i++)
        {
            var x = originX + i * 4 + 1;
            var y = originY + i * 2 + 1;
            using var moving = Frame(atlas, x, y, i);
            var fix = tracker.LocateCropped(moving, locator, i * 100, fixedPlayerCenter: true);
            var error = PositionError(fix, x, y);
            Check(error < 3 && tracker.UsedTemporalMatch,
                $"密集标记下第 {i} 帧跟随已知地形位移，误差 {error:F2} 像素，状态 {tracker.MatchState}");
        }

        using var markersOnly = new Mat(256, 256, MatType.CV_8UC3, new Scalar(99, 106, 95));
        DrawMarkers(markersOnly, 0);
        DrawArrow(markersOnly, new(128, 128), 1, 0);
        Check(tracker.LocateCropped(markersOnly, locator, 400, fixedPlayerCenter: true) == null,
            "只剩相同屏幕标记与箭头时不输出位置");
        using var unrelated = new Mat();
        using (var otherTerrain = new Mat(atlas, new Rect(302, 198, 256, 256)))
            Cv2.Flip(otherTerrain, unrelated, FlipMode.Y);
        DrawMarkers(unrelated, 0);
        DrawArrow(unrelated, new(128, 128), 1, 0);
        Check(tracker.LocateCropped(unrelated, locator, 550, fixedPlayerCenter: true) == null,
            "相同屏幕标记覆盖不在底图中的镜像地形时拒绝位移");

        Check(tracker.LocateCropped(markersOnly, locator, 3000, fixedPlayerCenter: true) == null,
            "完全丢失地形后旧参考过期");
        using var relocated = Frame(atlas, 417, 285, 2);
        var recovered = tracker.LocateCropped(relocated, locator, 3400, fixedPlayerCenter: true);
        Check(PositionError(recovered, 417, 285) < 3 && !tracker.UsedTemporalMatch,
            "切到另一块地形后以新绝对坐标重新定位");

        using var nearby = Frame(atlas, 429, 291, 1);
        using var hidden = Frame(atlas, 429, 291, 1, showPlayer: false);
        Check(tracker.LocateCropped(hidden, locator, 6100, fixedPlayerCenter: true) == null,
            "已锁定游戏地图超过 2.5 秒且箭头仍未重现时不输出位置");
        var reacquired = tracker.LocateCropped(nearby, locator, 6500, fixedPlayerCenter: true);
        Check(PositionError(reacquired, 429, 291) < 3 && !tracker.UsedTemporalMatch
            && tracker.Diagnostics.LocalMatchMs > 0 && tracker.Diagnostics.GlobalMatchMs == 0,
            "箭头重新出现后用邻域绝对坐标重捕，无需等待全图索引");

        using var movingCovered = Frame(atlas, 433, 293, 3, showPlayer: false);
        var freshHiddenFrames = true;
        var terrainRefreshed = false;
        foreach (var elapsed in new[] { 80, 550, 1050, 1550, 2050, 2500 })
        {
            var hiddenFix = tracker.LocateCropped(movingCovered, locator, 6500 + elapsed, fixedPlayerCenter: true);
            freshHiddenFrames &= PositionError(hiddenFix, 433, 293) < 3 && hiddenFix?.Location.PlayerHeading == null;
            terrainRefreshed |= hiddenFix != null && tracker.Diagnostics.LocalMatchMs > 0;
        }
        Check(freshHiddenFrames && terrainRefreshed, "持续采样且箭头暂时消失时，2.5 秒内仍依据当前地形跟随并更新绝对参考");
        Check(tracker.LocateCropped(movingCovered, locator, 9001, fixedPlayerCenter: true) == null,
            "地形重锚不能延长旧箭心的使用期，持续未见箭头超过 2.5 秒立即停止输出");
        var visibleAgain = tracker.LocateCropped(nearby, locator, 9400, fixedPlayerCenter: true);
        Check(PositionError(visibleAgain, 429, 291) < 3 && visibleAgain?.Location.PlayerHeading != null,
            "超过时限后重新看到箭头，位置和方向恢复");

        // 独立绘制带蓝边的箭头，模拟原神雪地画面中箭身自己的描边。
        using (var blueEdgeArrow = new Mat(200, 200, MatType.CV_8UC3, new Scalar(164, 132, 79)))
        {
            Cv2.FillPoly(blueEdgeArrow, [new Point[] { new(87, 84), new(85, 85), new(87, 102),
                new(89, 106), new(90, 113), new(92, 116), new(99, 109), new(105, 109),
                new(106, 103), new(109, 103), new(115, 97), new(110, 93), new(103, 92) }], new Scalar(244, 156, 4));
            Cv2.FillPoly(blueEdgeArrow, [new Point[] { new(86, 85), new(91, 114), new(98, 108),
                new(105, 109), new(106, 102), new(114, 96) }], new Scalar(255, 205, 0));
            var arrow = ArrowDetector.DetectNear(blueEdgeArrow, new(100, 100));
            Check(arrow is { Score: >= .65 } && AngleError(arrow.Angle, 320) < 8,
                "完整蓝边箭头仍可识别西北方向");
        }

        // 原图与低分辨率视频使用同样的标记布局，只有玩家箭头改变角度。
        foreach (var videoQuality in new[] { false, true })
        {
            var correct = 0;
            var wrong = new List<string>();
            foreach (var angle in new[] { 0, 45, 90, 135, 180, 225, 270, 315 })
            {
                using var raw = crowdedMap.Clone();
                DrawArrow(raw, new(128, 128), 1, angle);
                using var sample = Sample(raw, videoQuality);
                var center = sample.Width / 2d;
                var result = ArrowDetector.DetectNear(sample, new(center, center));
                var heading = new MapHeadingConfirmation().Accept(result?.Angle, result?.Score ?? 0, 0);
                if (heading == null) continue;
                if (AngleError(heading.Value, angle) < 15 && result?.PixelCenter is { } p
                    && Math.Abs(p.X - center) < 5 && Math.Abs(p.Y - center) < 5)
                    correct++;
                else wrong.Add($"{angle}° → {heading:F1}°");
            }
            var quality = videoQuality ? "缩至 192px 的 JPEG75" : "256px 原图";
            Check(wrong.Count == 0, $"{quality}的上层箭头误判 {wrong.Count}/8 {string.Join(", ", wrong)}");
            Check(correct >= (videoQuality ? 4 : 7),
                $"{quality}的上层箭头在浮层门槛下正确 {correct}/8，拒检 {8 - correct - wrong.Count}/8");
        }

        foreach (var shape in new[] { "圆", "菱形", "五角星" })
        {
            using var raw = crowdedMap.Clone();
            if (shape == "圆") Cv2.Circle(raw, new(128, 128), 10, Cyan, -1);
            else if (shape == "菱形") Cv2.FillPoly(raw, [new Point[] { new(128, 116), new(139, 128), new(128, 140), new(117, 128) }], Cyan);
            else Star(raw, new(128, 128), 12, Cyan);
            using var compressed = Sample(raw, true);
            var firstGuess = ArrowDetector.DetectNear(raw, new(128, 128));
            var videoGuess = ArrowDetector.DetectNear(compressed, new(96, 96));
            Check(firstGuess == null && videoGuess == null,
                $"无玩家时中央青色{shape}的识别结果，原图 {firstGuess?.Angle.ToString("F0") ?? "无"}，JPEG {videoGuess?.Angle.ToString("F0") ?? "无"}");
        }
        // 青色圆形标记被白色弧线遮住后有两个尖角，单看色块容易误认作玩家。
        using (var badge = new Mat(240, 240, MatType.CV_8UC3, Scalar.All(55)))
        {
            Point[] diamond = [new(120, 81), new(159, 120), new(120, 159), new(81, 120)];
            Cv2.Polylines(badge, [diamond], true, Scalar.White, 3);
            Cv2.Circle(badge, new(120, 120), 15, Cyan, -1);
            using (var lower = new Mat(badge, new Rect(105, 120, 31, 16)))
                Cv2.Circle(lower, new(15, 12), 11, Scalar.White, -1);
            Check(MinimapDetector.IsMapSymbol(badge, new(120, 115)), "白菱形内的双色圆标不能作为玩家箭心");
            DrawArrow(badge, new(169, 133), 1.2, 90);
            Check(!MinimapDetector.IsMapSymbol(badge, new(169, 133)), "相邻菱形标记不能否决独立箭身");
        }
        var triangleErrors = new List<string>();
        foreach (var angle in new[] { 15, 135, 255 })
        {
            using var raw = crowdedMap.Clone();
            DrawArrow(raw, new(128, 128), 1, angle, solidTriangle: true);
            foreach (var videoQuality in new[] { false, true })
            {
                using var sample = Sample(raw, videoQuality);
                var center = sample.Width / 2d;
                var guess = ArrowDetector.DetectNear(sample, new(center, center));
                if (guess != null) triangleErrors.Add($"{angle}°/{(videoQuality ? "JPEG" : "原图")} → {guess.Angle:F0}°");
            }
        }
        Check(triangleErrors.Count == 0,
            $"相邻图标旁无尾凹口的实心三角形误判 {triangleErrors.Count}/6 {string.Join(", ", triangleErrors)}");

        var detectMapArrow = typeof(MapLocator).GetMethod("DetectArrow",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        using var outline = new Mat(256, 256, MatType.CV_8UC3, new Scalar(99, 106, 95));
        DrawNearbyMarkers(outline);
        DrawArrow(outline, new(128, 128), 1, 225);
        using var compressedArrow = Sample(outline, true);
        var control = ArrowDetector.DetectNear(compressedArrow, new(96, 96));
        var restored = (ArrowDetection?)detectMapArrow.Invoke(null, [compressedArrow, new MapPoint(96, 96), true]);
        Check(control == null && restored is { Score: >= .65 } && AngleError(restored.Angle, 225) < 8,
            "用原始尾凹口确认放大后恢复的压缩箭头");

        foreach (var (side, quality, angle) in new[] { (206, 75, 270), (170, 92, 245) })
        {
            outline.SetTo(new Scalar(99, 106, 95));
            DrawNearbyMarkers(outline);
            DrawArrow(outline, new(128, 128), 1, angle, solidTriangle: true);
            using var resizedTriangle = new Mat();
            Cv2.Resize(outline, resizedTriangle, new(side, side), interpolation: InterpolationFlags.Area);
            Cv2.ImEncode(".jpg", resizedTriangle, out var triangleJpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, quality)]);
            using var compressedTriangle = Cv2.ImDecode(triangleJpeg, ImreadModes.Color);
            using var interpolatedTriangle = new Mat();
            Cv2.Resize(compressedTriangle, interpolatedTriangle, new(side * 2, side * 2), interpolation: InterpolationFlags.Cubic);
            var falseHeading = ArrowDetector.DetectNear(interpolatedTriangle, new(side, side));
            var verified = (ArrowDetection?)detectMapArrow.Invoke(null, [compressedTriangle, new MapPoint(side / 2d, side / 2d), true]);
            Check(falseHeading is { Score: >= .65 } && verified is not { Score: >= .65 },
                $"拒绝插值误判的实心三角形 {side}px JPEG{quality} {angle}°");
        }

        if (failures.Count != 0)
            throw new Exception($"{failures.Count}/{checks} 项密集标记检查失败：{string.Join("，", failures)}");
        return checks;
    }

    private static double PositionError(MinimapObservation? fix, int left, int top) =>
        fix == null ? double.PositiveInfinity : Math.Sqrt(
            Math.Pow(fix.Location.Position.X - left - 128, 2) + Math.Pow(fix.Location.Position.Y - top - 128, 2));

    private static Mat Frame(Mat atlas, int left, int top, int phase, bool showPlayer = true)
    {
        using var terrain = new Mat(atlas, new Rect(left, top, 256, 256));
        var frame = terrain.Clone();
        DrawMarkers(frame, phase);
        if (showPlayer) DrawArrow(frame, new(128, 128), 1, 0);
        return frame;
    }

    private static void DrawMarkers(Mat frame, int phase)
    {
        for (var row = 0; row < 10; row++)
        for (var col = 0; col < 10; col++)
        {
            var x = 20 + col * 24 + (row % 2 == 0 ? phase % 2 * 5 : 0);
            var y = 20 + row * 24;
            var distance = Math.Sqrt(Math.Pow(x - 128, 2) + Math.Pow(y - 128, 2));
            if (distance < 25 || distance > 118) continue;
            if ((row + col) % 3 == 0)
                Cv2.Circle(frame, new(x, y), 4, Cyan, -1);
            else
                Cv2.FillPoly(frame, [new Point[] { new(x, y - 6), new(x + 5, y), new(x, y + 6), new(x - 5, y) }], Scalar.White);
        }
    }

    private static void DrawArrow(Mat image, Point center, double scale, double angle, bool solidTriangle = false)
    {
        var radians = angle * Math.PI / 180;
        Point Rotate(int x, int y) => new(
            center.X + (int)Math.Round(scale * (x * Math.Cos(radians) - y * Math.Sin(radians))),
            center.Y + (int)Math.Round(scale * (x * Math.Sin(radians) + y * Math.Cos(radians))));
        var outline = solidTriangle
            ? new Point[] { Rotate(0, -12), Rotate(9, 11), Rotate(-9, 11) }
            : new Point[] { Rotate(0, -12), Rotate(9, 11), Rotate(0, 5), Rotate(-9, 11) };
        Cv2.FillPoly(image, [outline], Cyan);
    }

    private static double AngleError(double detected, double expected) => Math.Abs((detected - expected + 540) % 360 - 180);

    private static Mat Sample(Mat map, bool videoQuality)
    {
        if (!videoQuality) return map.Clone();
        using var resized = new Mat();
        Cv2.Resize(map, resized, new(192, 192), interpolation: InterpolationFlags.Area);
        Cv2.ImEncode(".jpg", resized, out var jpeg, [new ImageEncodingParam(ImwriteFlags.JpegQuality, 75)]);
        return Cv2.ImDecode(jpeg, ImreadModes.Color);
    }

    private static void DrawNearbyMarkers(Mat tile)
    {
        foreach (var petal in new[] { new Point(118, 126), new Point(115, 131), new Point(122, 131), new Point(118, 135) })
            Cv2.Circle(tile, petal, 4, Scalar.White, -1);
        Star(tile, new(111, 118), 6, Scalar.White);
        Cv2.FillPoly(tile, [new Point[] { new(137, 120), new(145, 129), new(137, 137), new(129, 129) }],
            new Scalar(238, 170, 25));
    }

    private static void Star(Mat tile, Point center, int size, Scalar color)
    {
        var points = new Point[10];
        for (var i = 0; i < points.Length; i++)
        {
            var radius = i % 2 == 0 ? size : size * .45;
            var angle = i * Math.PI / 5;
            points[i] = new(center.X + (int)Math.Round(radius * Math.Sin(angle)), center.Y - (int)Math.Round(radius * Math.Cos(angle)));
        }
        Cv2.FillPoly(tile, [points], color);
    }
}
