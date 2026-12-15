using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

public sealed record MinimapCandidate(Rect Region, MapPoint Player, double Score);
public sealed record MinimapObservation(Rect Region, MapLocation Location);

/// <summary>在整帧寻找玩家箭头；圆形边界提供尺度，地形匹配最终确认候选。</summary>
public static class MinimapDetector
{
    private sealed record Player(Point2d Point, int Side, double Score);

    public static IReadOnlyList<MinimapCandidate> FindCandidates(Mat frame) => Candidates(frame, false).ToArray();

    internal static IEnumerable<MinimapCandidate> Candidates(Mat frame, bool gameHud, Action? playerFound = null, MinimapCandidate? measured = null)
    {
        if (frame.Empty()) yield break;
        var scale = Math.Min(1, 1280d / frame.Width);
        using var resized = new Mat();
        if (scale < 1) Cv2.Resize(frame, resized, new(), scale, scale);
        var small = scale < 1 ? resized : frame;
        if (IsFullMap(small)) yield break;
        using var hsv = new Mat();
        var maxSide = Math.Min(small.Width, small.Height) * .16;
        using var hud = gameHud ? new Mat(small, new Rect(0, 0,
            Math.Min(small.Width, (int)(small.Width * .3 + maxSide)),
            Math.Min(small.Height, (int)(small.Height * .4 + maxSide)))) : null;
        Cv2.CvtColor(hud ?? small, hsv, ColorConversionCodes.BGR2HSV);
        var seen = new List<MinimapCandidate>();
        var checkedBounds = new HashSet<Rect>();
        foreach (var narrow in new[] { true, false })
        {
            // 先找完整的亮青箭身。宽色带保留对压缩色偏的兼容，避免同框蓝标拖偏第一次定位。
            var players = ArrowDetector.PlayerBounds(hsv, narrow, maxSide)
                .Where(b => !gameHud || (b.Left < small.Width * .3 && b.Top < small.Height * .4))
                .Where(bounds => !checkedBounds.Contains(bounds))
                .Select(bounds =>
                {
                    var arrow = ArrowDetector.DetectPlayer(small, bounds, narrow);
                    if (arrow != null) checkedBounds.Add(bounds);
                    return arrow?.PixelCenter is { } p
                        ? new Player(new(p.X, p.Y), Math.Max(bounds.Width, bounds.Height), arrow.Score) : null;
                })
                .OfType<Player>().Where(p => !gameHud || (p.Point.X < small.Width * .3 && p.Point.Y < small.Height * .4))
                .OrderByDescending(p => p.Side * p.Score).Take(6);
            foreach (var player in players)
            {
                playerFound?.Invoke();
                if (measured != null && Math.Abs(player.Point.X / scale - measured.Region.X - measured.Player.X) < measured.Region.Width * .06
                    && Math.Abs(player.Point.Y / scale - measured.Region.Y - measured.Player.Y) < measured.Region.Height * .06) continue;
                foreach (var candidate in MapRegions(frame, small, scale, player, requireRing: measured != null))
                {
                    if (gameHud && !IsGameHudCandidate(candidate, frame.Width, frame.Height)) continue;
                    var r = candidate.Region;
                    if (seen.Any(c => Math.Abs(c.Region.X - r.X) < 8 && Math.Abs(c.Region.Y - r.Y) < 8 &&
                        Math.Abs(c.Region.Width - r.Width) < 12 && Math.Abs(c.Region.Height - r.Height) < 12)) continue;
                    seen.Add(candidate);
                    yield return candidate;
                }
            }
        }
    }


    internal static bool IsFullMap(Mat frame)
    {
        // 大地图和小地图都有青色玩家箭头。大地图左侧的缩放条有成对菱形按钮和连续双轨。
        var height = frame.Height;
        if (height < 410 || frame.Width < 64) return false;
        using var strip = new Mat(frame, new Rect(0, (int)(height * .32),
            Math.Min(frame.Width, (int)(height * .08)), (int)(height * .36)));
        using var gray = new Mat();
        using var bright = new Mat();
        Cv2.CvtColor(strip, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Threshold(gray, bright, 158, 255, ThresholdTypes.Binary);
        Cv2.FindContours(bright, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var buttons = new List<Rect>();
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            if (bounds.Width < Math.Max(5, height * .011) || bounds.Width > height * .038
                || bounds.Height < bounds.Width * .74 || bounds.Height > bounds.Width * 1.3) continue;
            var polygon = Cv2.ApproxPolyDP(contour, Cv2.ArcLength(contour, true) * .065, true);
            if (polygon.Length != 4 || !Cv2.IsContourConvex(polygon)) continue;
            // 顶、底顶点靠近水平中线，左、右顶点靠近垂直中线。
            var vertical = polygon.Count(p => Math.Abs((p.X - bounds.X) / (bounds.Width - 1d) - .5) < .26
                && Math.Abs((p.Y - bounds.Y) / (bounds.Height - 1d) - .5) > .34);
            var horizontal = polygon.Count(p => Math.Abs((p.Y - bounds.Y) / (bounds.Height - 1d) - .5) < .26
                && Math.Abs((p.X - bounds.X) / (bounds.Width - 1d) - .5) > .34);
            if (vertical == 2 && horizontal == 2) buttons.Add(bounds);
        }

        var rows = gray.AsRows<byte>();
        foreach (var top in buttons)
        foreach (var bottom in buttons)
        {
            var topX = top.X + (top.Width - 1) / 2d;
            var bottomX = bottom.X + (bottom.Width - 1) / 2d;
            var start = top.Y + (top.Height - 1) / 2d;
            var distance = bottom.Y + (bottom.Height - 1) / 2d - start;
            var buttonWidth = (top.Width + bottom.Width) / 2d;
            if (distance <= 6 * buttonWidth || distance >= 14 * buttonWidth
                || Math.Abs(topX - bottomX) > Math.Max(1.5, buttonWidth * .15)
                || Math.Abs(top.Width - bottom.Width) > buttonWidth * .24) continue;

            var column = (int)Math.Round((topX + bottomX) / 2);
            var inner = Math.Max(1, (int)(buttonWidth * .16));
            var outer = (int)Math.Ceiling(buttonWidth * .38);
            if (column - outer < 0 || column + outer >= gray.Width) continue;
            var pairedRows = 0;
            for (var sample = 2; sample < 15; sample++)
            {
                var row = rows[(int)Math.Round(start + sample * distance / 16)];
                var required = row[column] + 38;
                var left = 0;
                var right = 0;
                for (var offset = inner; offset <= outer; offset++)
                {
                    left = Math.Max(left, row[column - offset]);
                    right = Math.Max(right, row[column + offset]);
                }
                if (Math.Min(left, right) >= required && ++pairedRows == 9) return true;
            }
        }
        return false;
    }

    private static IEnumerable<MinimapCandidate> MapRegions(Mat frame, Mat small, double scale, Player player,
        bool requireRing)
    {
        // 在箭头附近搜索圆环，避免全屏霍夫变换；允许攻略将圆环裁切到画面边缘。
        var extent = (int)Math.Min(Math.Min(small.Width, small.Height) * .48, player.Side * 8);
        var area = Rect.Intersect(new Rect((int)player.Point.X - extent, (int)player.Point.Y - extent, extent * 2, extent * 2), new(0, 0, small.Width, small.Height));
        using var local = new Mat(small, area); using var gray = new Mat();
        Cv2.CvtColor(local, gray, ColorConversionCodes.BGR2GRAY); Cv2.GaussianBlur(gray, gray, new(5, 5), 1.2);
        using var gx = new Mat(); using var gy = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32FC1, 1, 0); Cv2.Sobel(gray, gy, MatType.CV_32FC1, 0, 1);
        // 已测得一个 HUD 时，第二个箭心必须和主候选一样有至少九个方向的圆弧。
        // 首次找图仍允许六个方向，兼容贴边、裁切和遮挡。
        var ring = FindRingRadius(gx, gy, new(player.Point.X - area.X, player.Point.Y - area.Y),
            Math.Max(28, (int)(player.Side * 2.2)), Math.Max(30, (int)(player.Side * 7)),
            Math.Max(2, (int)Math.Round(player.Side * .10)), requireRing ? 9 : 6);
        // 已测得放大 HUD 的圆弧和箭心时，其他位置的青色标记也要有圆弧支持，
        // 不再把每个装饰图标按两种假定半径反复拿去全图检索。
        if (requireRing && ring == null) yield break;
        double[] radii = ring is { } exact
            ? requireRing ? [exact] : [exact, player.Side * 4d, player.Side * 5.5]
            : [player.Side * 4d, player.Side * 5.5];
        foreach (var radius in radii)
        {
            var centerX = player.Point.X / scale; var centerY = player.Point.Y / scale; var r = radius / scale;
            var rect = Rect.Intersect(new Rect((int)(centerX - r), (int)(centerY - r), (int)(r * 2), (int)(r * 2)), new(0, 0, frame.Width, frame.Height));
            if (rect.Width >= 96 && rect.Height >= 96)
                yield return new(rect, new(centerX - rect.X, centerY - rect.Y), player.Score);
        }
    }

    public static bool IsGameHudCandidate(MinimapCandidate candidate, int width, int height)
    {
        var x = candidate.Region.X + candidate.Player.X;
        var y = candidate.Region.Y + candidate.Player.Y;
        return x < width * .3 && y < height * .4
            && candidate.Region.Width < width * .4 && candidate.Region.Height < height * .6;
    }


    private static readonly Point2d[] RingDirections = Enumerable.Range(0, 96)
        .Select(index => index * Math.Tau / 96)
        .Select(angle => new Point2d(Math.Cos(angle), Math.Sin(angle))).ToArray();


    internal static MinimapCandidate? FindHudRecoveryCandidate(Mat frame)
    {
        if (frame.Width < 320 || frame.Height < 280 || IsFullMap(frame)) return null;
        return FindCompactHudCandidate(frame) ?? FindHudWithAdjacentMarker(frame);
    }

    // 对攻略中放大的 HUD，先以可见的箭身为中心，沿半径找圆周。只做左上角一次小范围
    // 梯度计算，角度覆盖不足、箭头受遮挡或地形没有匹配时仍由完整圆检测兜底。
    internal static MinimapCandidate? FindLargeHud(Mat frame)
    {
        if (frame.Height < 560 || frame.Width < 640 || IsFullMap(frame)) return null;
        var scale = Math.Min(1, 720d / frame.Height);
        using var area = new Mat(frame, new Rect(0, 0, Math.Min(frame.Width, (int)(frame.Height * .74)),
            (int)(frame.Height * .64)));
        using var small = new Mat();
        if (scale < 1) Cv2.Resize(area, small, new(), scale, scale, InterpolationFlags.Area);
        var hud = scale < 1 ? small : area;
        using var hsv = new Mat();
        Cv2.CvtColor(hud, hsv, ColorConversionCodes.BGR2HSV);
        var height = frame.Height * scale;
        foreach (var box in ArrowDetector.PlayerBounds(hsv, true, height * .12)
                     .Where(b => Math.Max(b.Width, b.Height) >= height * .034
                         && b.Right < height * .51 && b.Bottom < height * .42)
                     .OrderByDescending(b => b.Width * b.Height).Take(2))
        {
            var arrow = ArrowDetector.DetectPlayer(hud, box, true);
            var middle = new MapPoint(box.X + box.Width / 2d, box.Y + box.Height / 2d);
            var player = arrow is { Score: >= .65 } ? arrow.PixelCenter : FindPlayerCenter(hud, middle, height * .26);
            if (player is not { } point) continue;
            var min = Math.Max(128 * scale, height * .16);
            if (SearchRing(hud, point, (int)min, (int)(height * .32), 4) is not { } r) continue;
            var rect = Rect.Intersect(new((int)Math.Round((point.X - r) / scale), (int)Math.Round((point.Y - r) / scale),
                (int)Math.Round(2 * r / scale), (int)Math.Round(2 * r / scale)), new(0, 0, frame.Width, frame.Height));
            if (Math.Min(rect.Width, rect.Height) < 256) continue;
            return new(rect, new(point.X / scale - rect.X, point.Y / scale - rect.Y), arrow?.Score ?? .45);
        }
        return null;
    }

    internal static MinimapCandidate? FindHudByRim(Mat frame, bool largeOnly = false)
    {
        if (frame.Width < 320 || frame.Height < 280 || IsFullMap(frame)) return null;
        // 先限定典型 HUD 范围、再查攻略放大的 HUD。圆弧只用于估计位置和尺寸。
        var scale = Math.Min(1d, 432d / frame.Height);
        foreach (var compact in new[] { true, false })
        {
            if (largeOnly && compact) continue;
            var width = (int)(frame.Width * (compact ? .20 : .36));
            var height = (int)(frame.Height * (compact ? .25 : .60));
            using var area = new Mat(frame, new Rect(0, 0, width, height));
            using var gray = MapLocator.Gray(area);
            Cv2.Resize(gray, gray, new(), scale, scale, InterpolationFlags.Area);
            Cv2.GaussianBlur(gray, gray, new(5, 5), 1.1);
            var min = Math.Max(15, (int)(frame.Height * scale * (compact ? .055 : .14)));
            var max = Math.Max(min + 1, (int)(frame.Height * scale * (compact ? .125 : .32)));
            var circles = Cv2.HoughCircles(gray, HoughModes.Gradient, 1.2, 14, 72, compact ? 21 : 27, min, max);
            foreach (var circle in circles.Take(4))
            {
                var radius = circle.Radius / scale;
                var center = new Point2d(circle.Center.X / scale, circle.Center.Y / scale);
                var region = Rect.Intersect(new((int)(center.X - radius), (int)(center.Y - radius),
                    (int)(2 * radius), (int)(2 * radius)), new(0, 0, frame.Width, frame.Height));
                if (Math.Min(region.Width, region.Height) < 64) continue;
                var anchor = new MapPoint(center.X - region.X, center.Y - region.Y);
                using var crop = new Mat(frame, region);
                // 先在圆心附近检查原图着色。没有箭身的圆无需反复放大搜索方向。
                var centerOnly = FindPlayerCenter(crop, anchor, radius);
                if (centerOnly is { } known) return new(region, known, .45);
                var half = Math.Max(5, (int)Math.Ceiling(radius * .22));
                var middle = Rect.Intersect(new Rect((int)anchor.X - half, (int)anchor.Y - half, 2 * half + 1, 2 * half + 1),
                    new Rect(0, 0, crop.Width, crop.Height));
                using var central = new Mat(crop, middle);
                using var hsv = new Mat(); using var cyan = new Mat();
                Cv2.CvtColor(central, hsv, ColorConversionCodes.BGR2HSV);
                Cv2.InRange(hsv, new(70, 65, 100), new(115, 255, 255), cyan);
                if (Cv2.CountNonZero(cyan) < Math.Max(5, radius * radius * .001)) continue;
                var arrow = MapLocator.DetectArrow(crop, anchor, true);
                var player = arrow?.PixelCenter;
                if (player is { } p && Math.Abs(p.X - anchor.X) <= radius * .13 && Math.Abs(p.Y - anchor.Y) <= radius * .13)
                    return new(region, p, arrow?.Score ?? .45);
            }
        }
        return null;
    }

    internal static bool IsMapSymbol(Mat crop, MapPoint player)
    {
        var half = Math.Max(12, (int)(Math.Min(crop.Width, crop.Height) * .18));
        var roi = Rect.Intersect(new((int)player.X - half, (int)player.Y - half, 2 * half + 1, 2 * half + 1),
            new(0, 0, crop.Width, crop.Height));
        if (roi.Width < 3 || roi.Height < 3 || crop.Channels() != 3) return false;
        using var patch = new Mat(crop, roi);
        using var hsv = new Mat(); using var cyan = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new(81, 150, 175), new(100, 255, 255), cyan);
        Cv2.FindContours(cyan, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var anchor = new Point2f((float)(player.X - roi.X), (float)(player.Y - roi.Y));
        foreach (var shape in contours)
        {
            var box = Cv2.BoundingRect(shape);
            var side = Math.Max(box.Width, box.Height);
            if (side < 7 || box.X == 0 || box.Y == 0 || box.Right == roi.Width || box.Bottom == roi.Height) continue;
            var hull = Cv2.ConvexHull(shape);
            if (hull.Length < 3 || Cv2.PointPolygonTest(hull, anchor, false) <= 0) continue;
            var area = Cv2.ContourArea(hull);
            // 缩小后实心三角的斜边也会有大量阶梯，面积比可低于 0.9。
            // 若凸包仍几乎填满外接三角形，检查实际凹入深度，不能只累加阶梯面积。
            var compactTriangle = side < 24 && area >= .90 * Cv2.MinEnclosingTriangle(shape, out _);
            var solid = Cv2.ContourArea(shape) > area * .91 && shape.All(p => Cv2.PointPolygonTest(hull, p, true) <= 1);
            if (solid || compactTriangle && shape.All(p => Cv2.PointPolygonTest(hull, p, true) <= 1.25))
            {
                if (side >= 24 || solid && side >= 17 && !HasCompressedNotch(hsv, anchor, side)) return true;
                // 低清贴标箭头的尾凹口可能不足一像素。只有内部仍是平坦色块才作实心标记处理。
                using var interior = new Mat(roi.Size, MatType.CV_8UC1, Scalar.Black);
                Cv2.DrawContours(interior, [shape], -1, Scalar.White, -1);
                using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
                Cv2.Erode(interior, interior, kernel);
                Cv2.MeanStdDev(patch, out _, out Scalar deviation, interior);
                if (Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) < 8) return true;
            }
            var polygon = Cv2.ApproxPolyDP(shape, Math.Max(1, side * .045), true);
            if (polygon.Length is >= 8 and <= 12
                && polygon.Count(p => Cv2.PointPolygonTest(hull, p, true) > side * .15) >= 4) return true;
        }
        return false;
    }

    // 缩放后宽色带会把尾凹口与蓝色描边连在一起。只复查小箭头，且两条窄色带
    // 必须在同一处看到凹口，不能把插值、压缩引起的单个锯齿当作箭翼。
    private static bool HasCompressedNotch(Mat hsv, Point2f anchor, int side)
    {
        using var mask = new Mat();
        var first = Notches(97, 170);
        if (first.Count == 0) return false;
        var second = Notches(94, 150);
        return first.Any(a => second.Any(b => Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2));

        List<Point> Notches(int hue, int saturation)
        {
            Cv2.InRange(hsv, new(81, saturation, 190), new(hue, 255, 255), mask);
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var body in contours)
            {
                var box = Cv2.BoundingRect(body);
                if (Math.Max(box.Width, box.Height) < .75 * side || Cv2.PointPolygonTest(body, anchor, false) <= 0) continue;
                var hull = Cv2.ConvexHull(body);
                var area = Cv2.ContourArea(hull);
                var fill = Cv2.ContourArea(body) / area;
                if (fill is < .66 or > .90 || area < .78 * Cv2.MinEnclosingTriangle(body, out _)) continue;
                return body.Where(p => Cv2.PointPolygonTest(hull, p, true) >= .08 * side).ToList();
            }
            return [];
        }
    }

    // 地形几何通过后再细化位置，避免转向时箭头外接框的中心跟着箭尖摆动。
    // 保留未放大的 HUD、被遮挡的箭身以及方向识别各自原来的判据。
    internal static MapLocation RefinePlayerPixel(Mat crop, MapLocation location, bool compact = false)
    {
        var side = Math.Min(crop.Width, crop.Height);
        if (!compact && side < 256 || crop.Channels() != 3 || location.PlayerPixel is not { } anchor) return location;
        var center = FindPlayerCenter(crop, anchor, side / 2d, refine: true);
        return center is { } p ? location with { PlayerPixel = p } : location;
    }

    internal static MapPoint? FindPlayerCenter(Mat crop, MapPoint anchor, double radius, bool refine = false)
    {
        var half = (int)Math.Ceiling(radius * .23);
        var r = Rect.Intersect(new((int)anchor.X - half, (int)anchor.Y - half, half * 2 + 1, half * 2 + 1),
            new(0, 0, crop.Width, crop.Height));
        using var patch = new Mat(crop, r);
        using var hsv = new Mat(); using var mask = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        if (refine) return TryBody(97, 145, 190);
        // 白色标注下的蓝色楼层标识容易与箭翼粘连。放大 HUD 优先提取窄色带，
        // 保留原始像素的三角形、凹口及圆心约束。这里只确认位置，不推断方向。
        return radius > 82 ? TryBody(97, 170, 190) ?? TryBody(100, 150, 175)
            : TryBody(100, 150, 175) ?? TryBody(97, 170, 190) ?? TryBody(92, 210, 190);

        MapPoint? TryBody(int hue, int saturation, int value)
        {
            Cv2.InRange(hsv, new(81, saturation, value), new(hue, 255, 255), mask);
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var shape in contours.OrderByDescending(c => Cv2.ContourArea(c)))
                if (Center(shape) is { } center) return center;
            return null;
        }

        MapPoint? Center(Point[] shape)
        {
            var box = Cv2.BoundingRect(shape);
            if (box.X == 0 || box.Y == 0 || box.Right == r.Width || box.Bottom == r.Height) return null;
            var side = Math.Max(box.Width, box.Height);
            if (side < Math.Max(6, radius * .09) || side > radius * .34 || Math.Min(box.Width, box.Height) < side * .53) return null;
            var area = Cv2.ContourArea(shape);
            var outline = Cv2.ConvexHull(shape);
            var hull = Cv2.ContourArea(outline);
            // 箭尾的凹口在原像素中可见；实心三角、圆标、零碎色块均不给锚点。
            if (area < 16 || hull - area < Math.Max(2, hull * .06) || area < hull * .66) return null;
            // 压缩后的箭身两翼可能各有多个锯齿。凸包应呈三角形，凹陷面积由上方条件复核。
            if (hull < .74 * Cv2.MinEnclosingTriangle(shape, out _)) return null;
            var m = Cv2.Moments(shape);
            var point = new MapPoint(r.X + m.M10 / m.M00, r.Y + m.M01 / m.M00);
            if (Math.Abs(point.X - anchor.X) > radius * .12 || Math.Abs(point.Y - anchor.Y) > radius * .12) return null;
            if (!refine) return point;
            if (side < (radius >= 128 ? 24 : 12) || Math.Abs(point.X - anchor.X) > side * .23 || Math.Abs(point.Y - anchor.Y) > side * .23)
                return null;

            // 箭身的二阶中心矩给出长轴，凸包填平尾凹口后重心向后移。
            // 沿相反方向修正，最多移动箭身边长的 7%。轴不明确时只取轮廓重心。
            var xx = m.Mu20 - m.Mu02;
            var xy = 2 * m.Mu11;
            if (Math.Sqrt(xx * xx + xy * xy) < .04 * (m.Mu20 + m.Mu02)) return point;
            var axis = .5 * Math.Atan2(xy, xx);
            var dx = Math.Cos(axis); var dy = Math.Sin(axis);
            var full = Cv2.Moments(outline);
            var offset = dx * (m.M10 / m.M00 - full.M10 / full.M00) + dy * (m.M01 / m.M00 - full.M01 / full.M00);
            var shift = Math.Clamp(10 * offset, -side * .07, side * .07);
            return new(point.X + shift * dx, point.Y + shift * dy);
        }
    }

    private static MinimapCandidate? FindHudWithAdjacentMarker(Mat frame)
    {
        var scale = Math.Min(1, 1280d / frame.Width);
        var width = frame.Width * scale;
        var height = frame.Height * scale;
        using var hud = new Mat(frame, new Rect(0, 0, (int)(frame.Width * .36), (int)(frame.Height * .64)));
        using var small = new Mat();
        Cv2.Resize(hud, small, new(), scale, scale);
        using var upperLeft = new Mat(small, new Rect(0, 0, (int)(width * .26), (int)(height * .37)));
        using var hsv = new Mat();
        Cv2.CvtColor(upperLeft, hsv, ColorConversionCodes.BGR2HSV);
        var bodies = ArrowDetector.PlayerBounds(hsv, narrow: true, height * .10)
            .Where(b => Math.Max(b.Width, b.Height) >= height * .04 && b.X >= width * .06
                && b.Right <= width * .26 && b.Y >= height * .10 && b.Bottom <= height * .36)
            .OrderByDescending(b => b.Width * b.Height).Take(3);

        foreach (var body in bodies)
        {
            var side = Math.Max(body.Width, body.Height);
            var center = new Point2d(body.X + body.Width / 2d, body.Y + body.Height / 2d);
            var extent = (int)Math.Round(side * 1.05);
            var patchRect = new Rect((int)center.X - extent, (int)center.Y - extent, extent * 2, extent * 2);
            if (patchRect.X < 0 || patchRect.Y < 0 || patchRect.Right > small.Width || patchRect.Bottom > small.Height) continue;
            using var patch = new Mat(small, patchRect);
            if (FindIsolatedCyanArrow(patch) is not { PixelCenter: { } apex } arrow) continue;
            var player = new Point2d(patchRect.X + apex.X, patchRect.Y + apex.Y);
            if (Math.Abs(player.X - center.X) > side * .15 || Math.Abs(player.Y - center.Y) > side * .15) continue;

            using var gray = new Mat();
            using var gradientX = new Mat();
            using var gradientY = new Mat();
            Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.GaussianBlur(gray, gray, new(3, 3), .8);
            Cv2.Sobel(gray, gradientX, MatType.CV_32FC1, 1, 0);
            Cv2.Sobel(gray, gradientY, MatType.CV_32FC1, 0, 1);
            var minimum = (int)Math.Round(Math.Max(height * .17, side * 3d));
            var maximum = (int)Math.Round(Math.Min(height * .355, side * 5.5));
            if (minimum > maximum || FindRingRadius(gradientX, gradientY, center, minimum, maximum, 7, 9) is not { } radius)
                continue;

            var r = radius / scale;
            var region = Rect.Intersect(new((int)Math.Round(center.X / scale - r), (int)Math.Round(center.Y / scale - r),
                (int)Math.Round(r * 2), (int)Math.Round(r * 2)), new(0, 0, frame.Width, frame.Height));
            using var crop = new Mat(frame, region);
            var anchor = new MapPoint(player.X / scale - region.X, player.Y / scale - region.Y);
            if (ArrowDetector.HasNativeRearNotch(crop, anchor, arrow.Angle, 2))
                return new(region, anchor, arrow.Score);
        }
        return null;
    }

    private static ArrowDetection? FindIsolatedCyanArrow(Mat patch)
    {
        // 白标贴近箭头时，窄青色保留箭身而排除白标。两个尺度均用可见尾凹口门槛。
        using var scaled = new Mat();
        Cv2.Resize(patch, scaled, new(160, 160));
        using var hsv = new Mat();
        using var mask = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        ArrowDetection? best = null;
        foreach (var image in new[] { patch, scaled })
        {
            Cv2.CvtColor(image, hsv, ColorConversionCodes.BGR2HSV);
            foreach (var hue in new[] { 92, 94 })
            {
                Cv2.InRange(hsv, new(78, 110, 190), new(hue, 255, 255), mask);
                Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
                if (ArrowShapeMatcher.DetectMask(mask, requireVisibleGap: true) is not { PixelCenter: { } point } found)
                    continue;
                if (best != null && Math.Abs((best.Angle - found.Angle + 540) % 360 - 180) >= 25)
                    return null;
                if (best == null || found.Score > best.Score)
                    best = found with { PixelCenter = new(point.X * patch.Width / image.Width, point.Y * patch.Height / image.Height) };
            }
        }
        return best;
    }

    private static MinimapCandidate? FindCompactHudCandidate(Mat frame)
    {
        var scale = Math.Min(1, 1280d / frame.Width);
        var height = frame.Height * scale;
        using var hud = new Mat(frame, new Rect(0, 0, (int)(frame.Width * .24), (int)(frame.Height * .33)));
        using var small = new Mat();
        Cv2.Resize(hud, small, new(), scale, scale);
        using var hsv = new Mat();
        Cv2.CvtColor(small, hsv, ColorConversionCodes.BGR2HSV);
        var bodies = ArrowDetector.PlayerBounds(hsv, narrow: true, height * .03)
            .Where(b => Math.Max(b.Width, b.Height) >= Math.Max(7, height * .0125)
                && Math.Max(b.Width, b.Height) <= Math.Min(b.Width, b.Height) * 1.6
                && b.X >= frame.Width * scale * .04 && b.Right <= frame.Width * scale * .21
                && b.Y >= height * .06 && b.Bottom <= height * .27)
            .OrderByDescending(b => b.Width * b.Height).Take(3).ToArray();
        if (bodies.Length == 0) return null;

        using var gray = new Mat();
        using var gradientX = new Mat();
        using var gradientY = new Mat();
        Cv2.CvtColor(small, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new(3, 3), .8);
        Cv2.Sobel(gray, gradientX, MatType.CV_32FC1, 1, 0);
        Cv2.Sobel(gray, gradientY, MatType.CV_32FC1, 0, 1);
        foreach (var body in bodies)
        {
            var side = Math.Max(body.Width, body.Height);
            var center = new Point2d(body.X + body.Width / 2d, body.Y + body.Height / 2d);
            var minimum = (int)Math.Round(Math.Max(45 * height / 720, 3.2 * side));
            var maximum = Math.Min((int)(80 * scale), (int)Math.Round(Math.Min(84 * height / 720, 5.9 * side)));
            if (minimum > maximum || FindRingRadius(gradientX, gradientY, center, minimum, maximum, 3, 9) is not { } radius)
                continue;
            var r = radius / scale;
            var region = Rect.Intersect(new((int)Math.Round(center.X / scale - r), (int)Math.Round(center.Y / scale - r),
                (int)Math.Round(r * 2), (int)Math.Round(r * 2)), new(0, 0, frame.Width, frame.Height));
            if (Math.Min(region.Width, region.Height) < 64) continue;
            var anchor = new MapPoint(center.X / scale - region.X, center.Y / scale - region.Y);
            if (ArrowDetector.DetectPlayer(small, body, narrow: true) is { } native)
                return new(region, anchor, native.Score);
            using var crop = new Mat(frame, region);
            var arrow = MapLocator.DetectArrow(crop, anchor, true);
            if ((arrow?.PixelCenter ?? FindPlayerCenter(crop, anchor, r)) is { } player
                && Math.Abs(player.X - anchor.X) <= side * .25 / scale && Math.Abs(player.Y - anchor.Y) <= side * .25 / scale)
                return new(region, player, arrow?.Score ?? .45);
        }
        return null;
    }

    // 小 HUD 的内外边缘可能相差数个像素。放大补查前，尝试用亮圈两边的暗像素
    // 同时约束圆心和半径。没有连续亮圈时仍用原来的裁切。
    internal static MinimapCandidate? RefineBrightRim(Mat frame, MinimapCandidate candidate)
    {
        var size = Math.Min(candidate.Region.Width, candidate.Region.Height);
        if (size is < 96 or > 160 || frame.Channels() != 3) return null;
        var cx = candidate.Region.X + (int)Math.Round(candidate.Player.X);
        var cy = candidate.Region.Y + (int)Math.Round(candidate.Player.Y);
        var min = (int)(size * .41);
        var max = Math.Min((int)(size * .59), Math.Min(Math.Min(cx, cy), Math.Min(frame.Width - cx, frame.Height - cy)) - 6);
        if (min > max) return null;
        var margin = max + 5;
        using var patch = new Mat(frame, new Rect(cx - margin, cy - margin, margin * 2 + 1, margin * 2 + 1));
        using var gray = MapLocator.Gray(patch);
        var rows = gray.AsRows<byte>();
        var best = 0;
        var rect = default(Rect);
        Span<int> scores = stackalloc int[25];
        Span<int> counts = stackalloc int[25];
        for (var r = min; r <= max; r++)
        {
            scores.Clear();
            counts.Clear();
            foreach (var direction in RingDirections)
            {
                var x = margin + (int)Math.Round(direction.X * r);
                var y = margin + (int)Math.Round(direction.Y * r);
                var x1 = margin + (int)Math.Round(direction.X * (r - 3));
                var y1 = margin + (int)Math.Round(direction.Y * (r - 3));
                var x2 = margin + (int)Math.Round(direction.X * (r + 3));
                var y2 = margin + (int)Math.Round(direction.Y * (r + 3));
                for (var dy = -2; dy <= 2; dy++)
                {
                    var middle = rows[y + dy]; var inner = rows[y1 + dy]; var outer = rows[y2 + dy];
                    for (var dx = -2; dx <= 2; dx++)
                    {
                        var contrast = middle[x + dx] - Math.Max(inner[x1 + dx], outer[x2 + dx]);
                        if (contrast <= 0) continue;
                        var i = (dy + 2) * 5 + dx + 2;
                        scores[i] += Math.Min(100, contrast);
                        if (contrast > 38) counts[i]++;
                    }
                }
            }
            for (var i = 0; i < scores.Length; i++)
            {
                if (counts[i] < RingDirections.Length * .7 || scores[i] <= best) continue;
                best = scores[i];
                var radius = r + 1;
                rect = new(cx + i % 5 - 2 - radius, cy + i / 5 - 2 - radius, 2 * radius, 2 * radius);
            }
        }
        if (best == 0 || rect == candidate.Region) return null;
        using var crop = new Mat(frame, rect);
        var center = new MapPoint(rect.Width / 2d, rect.Height / 2d);
        var arrow = MapLocator.DetectArrow(crop, center, true);
        return arrow?.PixelCenter is { } p && Math.Abs(p.X - center.X) <= 3 && Math.Abs(p.Y - center.Y) <= 3
            ? new(rect, p, arrow.Score) : null;
    }

    // 小圆可能是环形建筑。仅在底图检索失败时，沿同一箭身向外查找另一圈独立的径向边缘。
    internal static MinimapCandidate? FindOuterHud(Mat frame, MinimapCandidate inner)
    {
        var height = frame.Height;
        if (height < 560 || inner.Region.Width > height * .31) return null;
        var at = new MapPoint(inner.Region.X + inner.Player.X, inner.Region.Y + inner.Player.Y);
        if (at.X < .16 * height || at.Y < .16 * height || at.X > .5 * height || at.Y > .4 * height
            || FindPlayerCenter(frame, at, .26 * height) is not { } player) return null;
        var min = Math.Max(inner.Region.Width * .8, height * .18);
        var max = height * .32;
        var outer = SearchRing(frame, player, (int)min, (int)max, 6, recenter: true);
        if (outer == null) return null;
        var radius = outer.Value;
        var r = Rect.Intersect(new((int)Math.Round(player.X) - radius, (int)Math.Round(player.Y) - radius,
            radius * 2, radius * 2), new(0, 0, frame.Width, frame.Height));
        return new(r, new(player.X - r.X, player.Y - r.Y), inner.Score);
    }

    private static int? SearchRing(Mat frame, MapPoint player, int min, int max, int tolerance, bool recenter = false)
    {
        var side = max + tolerance + 4;
        var bounds = Rect.Intersect(new Rect((int)player.X - side, (int)player.Y - side, 2 * side, 2 * side),
            new(0, 0, frame.Width, frame.Height));
        using var patch = new Mat(frame, bounds);
        using var gray = MapLocator.Gray(patch);
        using var gx = new Mat(); using var gy = new Mat();
        Cv2.GaussianBlur(gray, gray, new(5, 5), 1.2);
        Cv2.Sobel(gray, gx, MatType.CV_32FC1, 1, 0);
        Cv2.Sobel(gray, gy, MatType.CV_32FC1, 0, 1);
        var x = player.X - bounds.X; var y = player.Y - bounds.Y;
        var radius = FindRingRadius(gx, gy, new(x, y), min, max, tolerance, 9);
        if (radius != null || !recenter) return radius;
        // 箭身重心随朝向略偏离圆心。只在复核放大地图的边缘时容许半个容差的偏心。
        var d = tolerance / 2d;
        return FindRingRadius(gx, gy, new(x, y + d), min, max, tolerance, 9)
            ?? FindRingRadius(gx, gy, new(x, y - d), min, max, tolerance, 9)
            ?? FindRingRadius(gx, gy, new(x + d, y), min, max, tolerance, 9)
            ?? FindRingRadius(gx, gy, new(x - d, y), min, max, tolerance, 9);
    }

    internal static bool HasHudRim(Mat frame, Rect region, MapPoint player, bool requireRadial = false)
    {
        var radius = Math.Min(region.Width, region.Height) / 2;
        var margin = Math.Max(6, radius / 8);
        var center = new MapPoint(region.X + player.X, region.Y + player.Y);
        if (SearchRing(frame, center, radius - margin, radius + margin, Math.Clamp(radius / 30, 2, 6), radius >= 128) != null)
            return true;
        // 放大地图的上沿可能被剪掉，裁切中心与实际圆心不一致。再检查缩小图上的
        // 圆周投票，要求找到相同箭心和半径，不能只看画面是否恰好有其他圆。
        if (requireRadial || FindHudByRim(frame, largeOnly: radius > frame.Height * .14) is not { } rim) return false;
        return Math.Abs(rim.Region.X + rim.Player.X - region.X - player.X) <= radius * .06
            && Math.Abs(rim.Region.Y + rim.Player.Y - region.Y - player.Y) <= radius * .06
            && Math.Abs(Math.Min(rim.Region.Width, rim.Region.Height) / 2 - radius) <= margin;
    }

    private static int? FindRingRadius(Mat gradientX, Mat gradientY, Point2d center, int minimum, int maximum,
        int radialTolerance, int minimumSectors)
    {
        // 圆环可以被指南针标字覆盖。只统计径向边缘，并要求同一半径得到多个方向的支持。
        Span<UInt128> radiusVotes = stackalloc UInt128[maximum + 1];
        radiusVotes.Clear();
        var rowsX = gradientX.AsRows<float>();
        var rowsY = gradientY.AsRows<float>();
        var size = gradientX.Size();
        for (var i = 0; i < RingDirections.Length; i++)
        {
            var direction = RingDirections[i];
            var vote = (UInt128)1 << i;
            for (var radius = minimum - radialTolerance; radius <= maximum + radialTolerance; radius++)
            {
                var x = (int)Math.Round(center.X + radius * direction.X);
                var y = (int)Math.Round(center.Y + radius * direction.Y);
                if ((uint)x >= size.Width || (uint)y >= size.Height) continue;
                var dx = rowsX[y][x];
                var dy = rowsY[y][x];
                var radial = Math.Abs(dx * direction.X + dy * direction.Y);
                if (radial <= 48 || Math.Abs(dx * direction.Y - dy * direction.X) >= radial * .64) continue;
                for (var r = Math.Max(minimum, radius - radialTolerance); r <= Math.Min(maximum, radius + radialTolerance); r++)
                    radiusVotes[r] |= vote;
            }
        }
        var bestScore = 0;
        int? bestRadius = null;
        for (var radius = minimum; radius <= maximum; radius++)
        {
            var votes = radiusVotes[radius];
            var sectors = 0;
            for (var sector = 0; sector < 12; sector++)
                if (UInt128.PopCount((votes >> (8 * sector)) & 255) >= 3) sectors++;
            var score = sectors * 100 + (int)UInt128.PopCount(votes) * 3;
            if (sectors < minimumSectors || score <= bestScore) continue;
            bestRadius = radius;
            bestScore = score;
        }
        return bestRadius;
    }

    internal static MinimapCandidate? FindEnlargedCandidate(Mat frame, bool gameHud)
    {
        if (frame.Width > 640 || frame.Height > 640) return null;
        using var larger = new Mat();
        Cv2.Resize(frame, larger, new(frame.Width * 2, frame.Height * 2), interpolation: InterpolationFlags.Linear);
        foreach (var candidate in Candidates(larger, gameHud))
        {
            var r = candidate.Region;
            var left = r.Left / 2; var top = r.Top / 2;
            var region = new Rect(left, top, (r.Right + 1) / 2 - left, (r.Bottom + 1) / 2 - top);
            if (!MapLocator.CanEnlarge(region.Size)) continue;
            var player = new MapPoint((r.X + candidate.Player.X) / 2 - left, (r.Y + candidate.Player.Y) / 2 - top);
            return new(region, player, candidate.Score);
        }
        return null;
    }

    public static MinimapObservation? Locate(Mat frame, MapLocator locator, bool gameHud = false)
        => Locate(frame, locator, out _, gameHud);

    public static MinimapObservation? Locate(Mat frame, MapLocator locator, out MapMatchDiagnostics diagnostics, bool gameHud = false)
        => Locate(frame, locator, null, out diagnostics, out _, gameHud);

    internal static MinimapObservation? Locate(Mat frame, MapLocator locator, MapLocator? neighborhood,
        out MapMatchDiagnostics global, out MapMatchDiagnostics local, bool gameHud)
    {
        global = local = default;
        var candidates = new List<MinimapCandidate>();
        var sawArrow = false;
        var regions = Candidates(frame, gameHud, () => sawArrow = true);
        var fix = neighborhood == null
            ? Match(frame, regions, locator, ref global, candidates)
            : Match(frame, regions, neighborhood, ref local, candidates)
                ?? Match(frame, candidates, locator, ref global);
        if (fix != null || frame.Empty()) return fix;

        var small = candidates.FirstOrDefault(c => MapLocator.CanEnlarge(c.Region.Size));
        if (small == null && candidates.Count == 0) small = FindEnlargedCandidate(frame, gameHud);
        if (small == null)
        {
            global = global with { FailureStage = candidates.Count > 0 ? "terrain" : sawArrow ? "region" : "arrow" };
            return null;
        }
        using var crop = new Mat(frame, small.Region);
        var started = Stopwatch.GetTimestamp();
        using var query = new MapLocator.Query(crop, small.Player, 2);
        var extractionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        if (neighborhood != null)
        {
            var match = neighborhood.Locate(query, out var timing);
            local = MapLocator.Add(local, timing with { MatchMs = timing.MatchMs + extractionMs, UsedEnlargement = true });
            if (match is { } hit) return new(small.Region, hit.Location);
        }
        var result = locator.Locate(query, out var globalTiming);
        global = MapLocator.Add(global, globalTiming with
        {
            MatchMs = globalTiming.MatchMs + (neighborhood == null ? extractionMs : 0),
            FailureStage = result == null ? "terrain" : null,
            UsedEnlargement = true
        });
        return result is { } found ? new(small.Region, found.Location) : null;
    }

    private static MinimapObservation? Match(Mat frame, IEnumerable<MinimapCandidate> candidates, MapLocator locator,
        ref MapMatchDiagnostics diagnostics, List<MinimapCandidate>? visited = null)
    {
        foreach (var candidate in candidates)
        {
            visited?.Add(candidate);
            using var crop = new Mat(frame, candidate.Region);
            var location = locator.Locate(crop, out var timing, playerPixel: candidate.Player);
            diagnostics = MapLocator.Add(diagnostics, timing);
            if (location != null) return new(candidate.Region, location);
        }
        return null;
    }

}
