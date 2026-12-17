using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

public record ArrowDetection(double Angle, double Score)
{
    public MapPoint? PixelCenter { get; init; }
}

public static class ArrowDetector
{
    public static ArrowDetection? Detect(Mat bgr, bool lowResolution = false, VisionGame game = VisionGame.Genshin)
    {
        if (game == VisionGame.Endfield) return EndfieldArrowDetector.Detect(bgr);
        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        return DetectHsv(hsv, lowResolution);
    }

    private static ArrowDetection? DetectHsv(Mat hsv, bool lowResolution)
    {
        var primary = DetectGeometry(hsv, lowResolution, new(80, 155, 220), new(105, 255, 255));
        var narrow = DetectGeometry(hsv, lowResolution, new(80, 145, 190), new(97, 255, 255));
        var shape = ArrowShapeMatcher.Detect(hsv);
        var candidates = new[] { primary, narrow, shape }.OfType<ArrowDetection>().ToArray();
        if (candidates.Length == 0) return null;
        bool Agrees(ArrowDetection a, ArrowDetection b) => Difference(a.Angle, b.Angle) < 25
            && a.PixelCenter is { } ac && b.PixelCenter is { } bc
            && Math.Sqrt(Math.Pow(ac.X - bc.X, 2) + Math.Pow(ac.Y - bc.Y, 2)) < Math.Min(hsv.Width, hsv.Height) * .12;
        var best = candidates.OrderByDescending(c => candidates.Count(other => Agrees(c, other)))
            .ThenByDescending(c => c.Score).First();
        var agreeing = candidates.Where(c => Agrees(c, best)).ToArray();
        if (candidates.Length > 1 && agreeing.Length < 2) return null;
        var x = agreeing.Sum(c => Math.Sin(c.Angle * Math.PI / 180) * c.Score);
        var y = agreeing.Sum(c => Math.Cos(c.Angle * Math.PI / 180) * c.Score);
        return best with { Angle = VisualDirectionTrack.Normalize(Math.Atan2(x, y) * 180 / Math.PI) };
    }

    private static double Difference(double a, double b) => Math.Abs((a - b + 540) % 360 - 180);

    public static ArrowDetection? DetectNear(Mat frame, MapPoint anchor)
    {
        var side = (int)(Math.Min(frame.Width, frame.Height) * .3);
        var rect = Rect.Intersect(new((int)anchor.X - side / 2, (int)anchor.Y - side / 2, side, side), new(0, 0, frame.Width, frame.Height));
        if (rect.Width < 8 || rect.Height < 8) return null;
        var normal = DetectRegion(frame, rect, false, out var mixed);
        if (normal?.Score >= .65) return normal;

        // 固定比例选区在视频缩放后有时只剩十几像素的箭身。按当前帧的实际轮廓
        // 重新确定采样尺度；优先分离紧贴箭身的偏蓝图标，再处理有色偏的压缩画面。
        using var crop = new Mat(frame, rect);
        using var hsv = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        double DistanceToAnchor(Rect bounds) => Math.Sqrt(
            Math.Pow(rect.X + bounds.X + bounds.Width / 2d - anchor.X, 2)
            + Math.Pow(rect.Y + bounds.Y + bounds.Height / 2d - anchor.Y, 2));
        // 两组色带可能圈出同一块像素。只在当前图内复用原始拟合；窄色带的
        // 箭心检查与宽色带不同，不能共用检查后的结果。
        var lastRegion = rect;
        var lastFit = normal;
        foreach (var narrow in new[] { true, false })
        {
            foreach (var bounds in PlayerBounds(hsv, narrow, side).OrderBy(DistanceToAnchor))
            {
                if (DistanceToAnchor(bounds) > side * .20) break;
                var absolute = new Rect(rect.X + bounds.X, rect.Y + bounds.Y, bounds.Width, bounds.Height);
                var region = PlayerRegion(absolute);
                if (region != lastRegion)
                {
                    lastFit = FitPlayer(frame, region, mixed);
                    lastRegion = region;
                }
                var candidate = CheckPlayerCenter(lastFit, absolute, narrow);
                if (candidate == null || candidate.Score < .65) continue;
                return normal != null && Difference(candidate.Angle, normal.Angle) >= 25 ? null : candidate;
            }
        }
        return normal;
    }

    internal static bool HasNativeRearNotch(Mat frame, MapPoint center, double heading, int requiredVotes)
    {
        var radius = (int)Math.Round(Math.Min(frame.Width, frame.Height) * .11);
        var x = (int)Math.Round(center.X); var y = (int)Math.Round(center.Y);
        var area = Rect.Intersect(new(x - radius, y - radius, radius * 2 + 1, radius * 2 + 1),
            new(0, 0, frame.Width, frame.Height));
        using var crop = new Mat(frame, area);
        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(crop, hsv, ColorConversionCodes.BGR2HSV);
        var radians = heading * Math.PI / 180;
        var forwardX = Math.Sin(radians); var forwardY = -Math.Cos(radians);
        var votes = 0;
        // 在原始像素上确认横向尾凹口，排除插值产生的浅缺口。
        ReadOnlySpan<(int Hue, int Value)> bands = [(94, 150), (97, 170), (104, 175)];
        foreach (var (hue, value) in bands)
        {
            Cv2.InRange(hsv, new(78, 110, value), new(hue, 255, 255), mask);
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            Point[]? body = null;
            var largest = 20d;
            foreach (var contour in contours)
            {
                var bounds = Cv2.BoundingRect(contour);
                var size = Cv2.ContourArea(contour);
                if (size <= largest || Math.Abs(bounds.X + bounds.Width / 2d - (x - area.X)) > radius * .37
                    || Math.Abs(bounds.Y + bounds.Height / 2d - (y - area.Y)) > radius * .37) continue;
                largest = size;
                body = contour;
            }
            if (body == null || body.Length < 4) continue;
            var hull = Cv2.ConvexHullIndices(body);
            if (hull.Length < 3) continue;
            Array.Sort(hull);
            var boundsOfBody = Cv2.BoundingRect(body);
            var diagonal = Math.Sqrt(boundsOfBody.Width * boundsOfBody.Width + boundsOfBody.Height * boundsOfBody.Height);
            var moments = Cv2.Moments(body);
            var cx = moments.M10 / moments.M00; var cy = moments.M01 / moments.M00;
            var notch = Cv2.ConvexityDefects(body, hull).Any(defect =>
            {
                var point = body[defect.Item2];
                var dx = point.X - cx; var dy = point.Y - cy;
                var edge = body[defect.Item1] - body[defect.Item0];
                var edgeLength = Math.Sqrt(edge.X * edge.X + edge.Y * edge.Y);
                return defect.Item3 / 256d >= Math.Max(1.5, diagonal * .035)
                    && dx * forwardX + dy * forwardY < -diagonal * .05
                    && Math.Abs(dx * forwardY - dy * forwardX) < diagonal * .19
                    && Math.Abs(edge.X * forwardX + edge.Y * forwardY) <= edgeLength * .55;
            });
            if (notch && ++votes == requiredVotes) return true;
        }
        return false;
    }

    internal static IEnumerable<Rect> PlayerBounds(Mat hsv, bool narrow, double maxSide, bool checkRim = false)
    {
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(80, 145, narrow ? 190 : 200), new Scalar(narrow ? 97 : 106, 255, 255), mask);
        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            var side = Math.Max(bounds.Width, bounds.Height);
            var area = Cv2.ContourArea(contour);
            if (side < 7 || side > maxSide || area < 15) continue;
            var perimeter = Cv2.ArcLength(contour, true);
            // 小于十三像素的轮廓经重采样后周长变短。只有后续还要复核箭尾和圆周时才保留它。
            if (area / (bounds.Width * bounds.Height) <= .72
                && (checkRim && side < 13 || 4 * Math.PI * area / (perimeter * perimeter) <= .70))
                yield return bounds;
        }
    }

    internal static ArrowDetection? DetectPlayer(Mat frame, Rect bounds, bool narrow, bool verifyShape = false)
        => CheckPlayerCenter(FitPlayer(frame, PlayerRegion(bounds), verifyShape), bounds, narrow);

    private static Rect PlayerRegion(Rect bounds)
    {
        var extent = (int)Math.Ceiling(Math.Max(bounds.Width, bounds.Height) * .85);
        return new(bounds.X + bounds.Width / 2 - extent, bounds.Y + bounds.Height / 2 - extent, extent * 2, extent * 2);
    }

    private static ArrowDetection? FitPlayer(Mat frame, Rect rect, bool verifyShape) =>
        rect.X < 0 || rect.Y < 0 || rect.Right > frame.Width || rect.Bottom > frame.Height ? null
            : DetectRegion(frame, rect, verifyShape, out _);

    private static ArrowDetection? CheckPlayerCenter(ArrowDetection? result, Rect bounds, bool narrow)
    {
        if (result?.PixelCenter is not { } center || !narrow) return result;
        var side = Math.Max(bounds.Width, bounds.Height);
        var body = new MapPoint(bounds.X + bounds.Width / 2d, bounds.Y + bounds.Height / 2d);
        // 拟合到邻近图形时不能把它的方向赋给这个候选。位置以源图中实际箭身的边界为准。
        if (Math.Sqrt(Math.Pow(center.X - body.X, 2) + Math.Pow(center.Y - body.Y, 2)) > Math.Max(2, side * .15)) return null;
        return result with { PixelCenter = body };
    }

    private static ArrowDetection? DetectRegion(Mat frame, Rect rect, bool verifyShape, out bool mixed)
    {
        using var crop = new Mat(frame, rect); using var scaled = new Mat(); Cv2.Resize(crop, scaled, new(160, 160));
        using var hsv = new Mat();
        Cv2.CvtColor(scaled, hsv, ColorConversionCodes.BGR2HSV);
        mixed = verifyShape || HasJoinedBlueMarker(hsv);
        var result = mixed ? null : DetectHsv(hsv, true);
        if (result == null || result.Score < .65)
        {
            var isolated = BrightBody(scaled, hsv);
            if (isolated != null && (result == null || Difference(isolated.Angle, result.Angle) < 25)) result = isolated;
        }
        if (result?.PixelCenter is not { } center) return null;
        var radians = result.Angle * Math.PI / 180;
        return result with
        {
            PixelCenter = new(rect.X + center.X * rect.Width / 160, rect.Y + center.Y * rect.Height / 160),
            Angle = VisualDirectionTrack.Normalize(Math.Atan2(Math.Sin(radians) * rect.Width, Math.Cos(radians) * rect.Height) * 180 / Math.PI)
        };
    }

    // 色度压缩会把相邻蓝标边缘染成青色。只在同一个高亮连通域同时含有足够的
    // 青色和偏蓝像素时放弃易受干扰的宽色几何投票，保留普通画面的原有识别。
    private static bool HasJoinedBlueMarker(Mat hsv)
    {
        using var blue = new Mat();
        Cv2.InRange(hsv, new Scalar(98, 145, 190), new Scalar(106, 255, 255), blue);
        if (Cv2.CountNonZero(blue) < 8) return false;
        using var wide = new Mat();
        Cv2.InRange(hsv, new Scalar(80, 145, 190), new Scalar(106, 255, 255), wide);
        Cv2.FindContours(wide, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area < hsv.Total() * .02 || area > hsv.Total() * .55) continue;
            var b = Cv2.BoundingRect(contour);
            if (!b.Contains(hsv.Width / 2, hsv.Height / 2)) continue;
            using var component = new Mat(hsv.Size(), MatType.CV_8UC1, Scalar.Black);
            Cv2.DrawContours(component, [contour], 0, Scalar.White, -1);
            Cv2.BitwiseAnd(component, blue, component);
            var blueArea = Cv2.CountNonZero(component);
            if (blueArea > area * .85 || blueArea < area * .045) continue;

            // 玩家箭头自身也有一圈深蓝描边。只有蓝色像素明显伸出青色轮廓，
            // 才把它视为与箭身相连的独立图标。
            using var cyan = new Mat();
            var padding = Math.Max(2, (int)Math.Ceiling(Math.Min(b.Width, b.Height) * .05));
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(2 * padding + 1, 2 * padding + 1));
            Cv2.InRange(hsv, new Scalar(80, 145, 190), new Scalar(97, 255, 255), cyan);
            Cv2.Dilate(cyan, cyan, kernel);
            Cv2.Subtract(component, cyan, component);
            if (Cv2.CountNonZero(component) >= area * .018) return true;
        }
        return false;
    }

    // JPEG 保留的亮度细节通常多于色度细节。在青色像素中估计箭身亮度，
    // 逐层排除较暗的蓝标，再用现有的完整箭形模板、尾凹口和方向唯一性门槛复核。
    private static ArrowDetection? BrightBody(Mat bgr, Mat hsv)
    {
        using var cyan = new Mat();
        Cv2.InRange(hsv, new Scalar(77, 100, 130), new Scalar(107, 255, 255), cyan);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        var center = new Rect(hsv.Width * 3 / 10, hsv.Height * 3 / 10, hsv.Width * 4 / 10, hsv.Height * 4 / 10);
        using var centerCyan = new Mat(cyan, center);
        var count = Cv2.CountNonZero(centerCyan);
        if (count < 15) return null;
        using var centerGray = new Mat(gray, center);
        using var histogram = new Mat();
        Cv2.CalcHist([centerGray], [0], centerCyan, histogram, 1, [256], [new Rangef(0, 256)]);
        histogram.GetArray(out float[] bins);
        var peak = 255;
        for (var n = 0f; peak > 0; peak--)
        {
            n += bins[peak];
            if (n >= count * .06) break;
        }

        using var mask = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        ArrowDetection? best = null;
        foreach (var fraction in new[] { .88, .84, .80 })
        {
            Cv2.Threshold(gray, mask, peak * fraction, 255, ThresholdTypes.Binary);
            Cv2.BitwiseAnd(mask, cyan, mask);
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
            var candidate = ArrowShapeMatcher.DetectMask(mask, requireVisibleGap: true);
            if (candidate == null) continue;
            if (best != null && Difference(candidate.Angle, best.Angle) >= 25) return null;
            if (best == null || candidate.Score > best.Score) best = candidate;
        }
        return best;
    }

    private static ArrowDetection? DetectGeometry(Mat hsv, bool lowResolution, Scalar lower, Scalar upper)
    {
        using var mask = new Mat();
        Cv2.InRange(hsv, lower, upper, mask);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        ArrowDetection? best = null;
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            var fraction = area / (hsv.Width * hsv.Height);
            if (fraction < 0.025 || fraction > 0.55) continue;
            var bounds = Cv2.BoundingRect(contour);
            if (bounds.X <= 1 || bounds.Y <= 1 || bounds.Right >= hsv.Width - 1 || bounds.Bottom >= hsv.Height - 1) continue;
            var moments = Cv2.Moments(contour);
            var cx = moments.M10 / moments.M00; var cy = moments.M01 / moments.M00;
            var distance = Math.Sqrt(Math.Pow(cx - hsv.Width / 2d, 2) + Math.Pow(cy - hsv.Height / 2d, 2)) / Math.Min(hsv.Width, hsv.Height);
            if (distance > 0.25) continue;
            var polygon = Cv2.ApproxPolyDP(contour, Cv2.ArcLength(contour, true) * 0.016, true);
            if (polygon.Length < 4 || polygon.Length > 9) continue;
            var hull = Cv2.ConvexHullIndices(polygon);
            var descents = Enumerable.Range(0, hull.Length).Count(i => hull[i] > hull[(i + 1) % hull.Length]);
            // Noisy, self-intersecting masks violate OpenCV's cyclic index-order requirement.
            if (descents != 1 && descents != hull.Length - 1) continue;
            var defects = Cv2.ConvexityDefects(polygon, hull);
            if (defects.Length == 0) continue;
            var ordered = defects.OrderByDescending(d => d.Item3).ToArray();
            var diagonal = Math.Sqrt(bounds.Width * bounds.Width + bounds.Height * bounds.Height);
            var rear = ordered.Where(d => d.Item3 / 256d / diagonal >= 0.045).Take(3).ToArray();
            if (rear.Length is < 1 or > 2) continue;
            var depthRatio = rear.Sum(d => d.Item3 / 256d / diagonal);
            // Online low-resolution encoding can flatten the tail notch; keep the same score and shape gates.
            if (depthRatio < (lowResolution ? 0.05 : 0.08) || depthRatio > 0.4) continue;
            var notch = new Point((int)rear.Average(d => polygon[d.Item2].X), (int)rear.Average(d => polygon[d.Item2].Y));
            if (rear.Length == 2 && Math.Sqrt(Math.Pow(polygon[rear[0].Item2].X - polygon[rear[1].Item2].X, 2)
                + Math.Pow(polygon[rear[0].Item2].Y - polygon[rear[1].Item2].Y, 2)) > diagonal * 0.5) continue;
            // Genshin's tail can produce two adjacent notches; both point away from the nose.
            var nose = polygon.OrderByDescending(p => Math.Pow(p.X - notch.X, 2) + Math.Pow(p.Y - notch.Y, 2)).First();
            var left = polygon[rear[0].Item0]; var right = polygon[rear[0].Item1];
            // 两翼中点比单个缺口像素更稳定，尾部光晕或缺口粘连时尤其如此。
            var wideRear = Math.Sqrt(Math.Pow(left.X - right.X, 2) + Math.Pow(left.Y - right.Y, 2)) > diagonal * .45;
            var baseX = wideRear ? (left.X + right.X) / 2d : notch.X;
            var baseY = wideRear ? (left.Y + right.Y) / 2d : notch.Y;
            var angle = VisualDirectionTrack.Normalize(Math.Atan2(nose.X - baseX, baseY - nose.Y) * 180 / Math.PI);
            var score = Math.Clamp(depthRatio / 0.12, 0, 1) * (1 - distance) * Math.Min(1, fraction / 0.08);
            if (score >= 0.45 && (best == null || score > best.Score))
                best = new(angle, score) { PixelCenter = new(bounds.X + bounds.Width / 2d, bounds.Y + bounds.Height / 2d) };
        }
        return best;
    }
}
