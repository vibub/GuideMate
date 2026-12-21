using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

public sealed record MinimapCandidate(Rect Region, MapPoint Player, double Score);
internal enum MinimapChannel { Gray, Chroma, Green, GreenContrast, Red, MaskedGray }

internal readonly record struct MinimapRetry(int Scale, bool Enhanced, MinimapChannel Channel, int TargetWidth = 0)
{
    public bool Supports(Size size)
    {
        if (Channel == MinimapChannel.MaskedGray)
            return size.Width == size.Height && size.Width is >= MinimapDetector.MinimumTinySide and < 96;
        if (TargetWidth != 0 && (size.Width != size.Height || TargetWidth <= size.Width)) return false;
        return Scale switch
        {
            3 => MinimapDetector.IsTinyCrop(size)
                || Channel == MinimapChannel.Green && size.Width is > 68 and < 96 && size.Width == size.Height,
            2 when Channel == MinimapChannel.Gray => MapLocator.CanEnlarge(size),
            2 => Math.Max(size.Width, size.Height) <= 256,
            1 => Math.Max(size.Width, size.Height) < 352,
            _ => false
        };
    }

    // 联合解需要在新帧上重新收齐两种尺度。只优先尝试二倍会丢掉三倍图的支持点。
    public static MinimapRetry? ForNextFrame(int scale, bool enhanced, MinimapChannel channel, int targetWidth, bool combined)
    {
        if (combined) return new(3, true, MinimapChannel.Gray);
        if (scale > 1 || channel != MinimapChannel.Gray) return new(scale, enhanced, channel, targetWidth);
        return null;
    }
}

public sealed record MinimapObservation(Rect Region, MapLocation Location)
{
    // 仅用于下一张图的复核顺序，不缓存地标或匹配结果。
    internal MinimapRetry? PreferredRetry { get; init; }
}

/// <summary>在整帧寻找玩家箭头；圆形边界提供尺度，地形匹配最终确认候选。</summary>
public static class MinimapDetector
{
    private sealed record Player(Point2d Point, int Side, double Score);

    public static IReadOnlyList<MinimapCandidate> FindCandidates(Mat frame) =>
        IsFullMap(frame) ? [] : Candidates(frame, false).ToArray();

    // 整帧搜索的入口统一排除大地图，后面的多次圆弧、箭头和补查共享这次判断。
    internal static IEnumerable<MinimapCandidate> Candidates(Mat frame, bool gameHud, Action? playerFound = null, MinimapCandidate? measured = null)
    {
        if (frame.Empty()) yield break;
        var scale = Math.Min(1, 1280d / frame.Width);
        using var resized = new Mat();
        if (scale < 1) Cv2.Resize(frame, resized, new(), scale, scale);
        var small = scale < 1 ? resized : frame;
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
        if (height < 200 || frame.Width < 64) return false;
        // 攻略画中画、窗口留边时缩放条可能上移、右移。按按钮本身估计比例，
        // 在原始像素上检查窄条，避免再次缩小后两条轨道合并。
        using var strip = new Mat(frame, new Rect(0, (int)(height * .10),
            Math.Min(frame.Width, (int)(height * .16)), (int)(height * .74)));
        using var gray = MapLocator.Gray(strip);
        // 打开传送详情后，亮地形上的按钮会在低阈值下连入背景，暗处的按钮
        // 又可能在高阈值下断开。两次共用端点，仍须在原图上核实间距和双轨。
        var buttons = new List<Rect>();
        return HasZoomTrack(gray, height, 158, buttons) || HasZoomTrack(gray, height, 110, buttons);
    }

    private static bool IsDiamond(Point[] contour, Rect bounds)
    {
        // 小菱形的斜边会被重采样成断续的阶梯，允许顶点偏移约一个像素。
        var tiny = bounds.Width <= 11;
        var outline = tiny ? Cv2.ConvexHull(contour) : contour;
        var polygon = Cv2.ApproxPolyDP(outline, Cv2.ArcLength(outline, true) * (tiny ? .082 : .065), true);
        if (polygon.Length != 4 || !Cv2.IsContourConvex(polygon)) return false;
        // 顶、底顶点靠近水平中线，左、右顶点靠近垂直中线。
        var tolerance = bounds.Width <= 7 ? .32 : .26;
        var vertical = polygon.Count(p => Math.Abs((p.X - bounds.X) / (bounds.Width - 1d) - .5) < tolerance
            && Math.Abs((p.Y - bounds.Y) / (bounds.Height - 1d) - .5) > .34);
        var horizontal = polygon.Count(p => Math.Abs((p.Y - bounds.Y) / (bounds.Height - 1d) - .5) < tolerance
            && Math.Abs((p.X - bounds.X) / (bounds.Width - 1d) - .5) > .34);
        return vertical == 2 && horizontal == 2;
    }

    private static bool HasZoomTrack(Mat gray, int height, int threshold, List<Rect> buttons)
    {
        using var bright = new Mat();
        Cv2.Threshold(gray, bright, threshold, 255, ThresholdTypes.Binary);
        Cv2.FindContours(bright, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            var bounds = Cv2.BoundingRect(contour);
            if (bounds.Width < Math.Max(5, height * .005) || bounds.Width > Math.Max(9, height * .038)) continue;
            if (bounds.Height >= bounds.Width * .74 && bounds.Height <= bounds.Width * 1.3)
            {
                if (IsDiamond(contour, bounds)) buttons.Add(bounds);
            }
            else if (bounds.Height >= bounds.Width * 1.65 && bounds.Height <= bounds.Width * 2.3)
            {
                // 滑块顶到端点时会和按钮连成一条轮廓。接缝处共享一行像素，
                // 两半都必须是同轴同宽的菱形，随后仍须识别另一端和连续双轨。
                var middle = bounds.Y + bounds.Height / 2;
                var upper = Cv2.ConvexHull(contour.Where(p => p.Y <= middle));
                var lower = Cv2.ConvexHull(contour.Where(p => p.Y >= middle - 1));
                var a = Cv2.BoundingRect(upper);
                var b = Cv2.BoundingRect(lower);
                if (a.Width < bounds.Width * .76 || b.Width < bounds.Width * .76
                    || Math.Abs(a.X - b.X) > Math.Max(1, bounds.Width * .18)
                    || !IsDiamond(upper, a) || !IsDiamond(lower, b)) continue;
                buttons.Add(a);
                buttons.Add(b);
            }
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
            // 只有检测到同轴、同尺寸的第三个菱形滑块，才放宽缩小后暗双轨的亮度。
            var slider = buttonWidth <= 11 && buttons.Any(b =>
                Math.Abs(b.X + (b.Width - 1) / 2d - column) <= 1.5 && Math.Abs(b.Width - buttonWidth) < buttonWidth * .30
                && b.Y + (b.Height - 1) / 2d > start + buttonWidth * .8
                && b.Y + (b.Height - 1) / 2d < start + distance - buttonWidth * .8);
            var pairedRows = 0;
            for (var sample = 2; sample < 15; sample++)
            {
                var row = rows[(int)Math.Round(start + sample * distance / 16)];
                var required = row[column] + (slider ? 24 : 38);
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
        if (frame.Width < 320 || frame.Height < 280) return null;
        return FindCompactHudCandidate(frame) ?? FindHudWithAdjacentMarker(frame);
    }

    internal const int MinimumTinySide = 54;
    internal static bool IsTinyCrop(Size size) => size.Width is >= MinimumTinySide and <= 68 && size.Width == size.Height;

    internal static MapPoint? FindCroppedPlayer(Mat crop, MapPoint anchor)
        => FindPlayerCenter(crop, anchor, Math.Min(crop.Width, crop.Height) / 2d)
            ?? (IsTinyCrop(crop.Size()) ? FindCompressedHud(crop, cropped: true)?.Player : null);

    // 视频又被小窗缩放时，箭身可能只剩五六个像素。只在常规测圆失败后检查原图，
    // 同时要求箭身轮廓、亮度变化和同心圆弧。只确定位置，不能用它推断朝向。
    internal static MinimapCandidate? FindCompressedHud(Mat frame, bool cropped = false)
    {
        if (frame.Channels() != 3 || (cropped ? !IsTinyCrop(frame.Size()) : frame.Height < 320 || frame.Width < 480))
            return null;
        var scan = cropped ? new Rect(0, 0, frame.Width, frame.Height)
            : new Rect(0, 0, Math.Min((int)(frame.Width * .24), (int)(frame.Height * .38)), (int)(frame.Height * .27));
        using var corner = new Mat(frame, scan);
        using var hsv = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(corner, hsv, ColorConversionCodes.BGR2HSV);
        var attempts = 0;
        foreach (var lower in new[] { new Scalar(80, 145, 190), new Scalar(81, 170, 220), new Scalar(81, 160, 175), new Scalar(80, 120, 155) })
        {
            Cv2.InRange(hsv, lower, new(97, 255, 255), mask);
            Cv2.FindContours(mask, out var shapes, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var shape in shapes)
            {
                var box = Cv2.BoundingRect(shape);
                var side = Math.Max(box.Width, box.Height);
                if (side is < 5 or > 13 || Math.Min(box.Width, box.Height) < side * .70
                    || box.X == 0 || box.Y == 0 || box.Right == scan.Width || box.Bottom == scan.Height) continue;
                var point = new MapPoint(box.X + (box.Width - 1) / 2d, box.Y + (box.Height - 1) / 2d);
                if (cropped && (Math.Abs(point.X - frame.Width / 2d) > 3 || Math.Abs(point.Y - frame.Height / 2d) > 3))
                    continue;
                var area = Cv2.ContourArea(shape);
                var hull = Cv2.ContourArea(Cv2.ConvexHull(shape));
                if (area < 7 || area > box.Width * box.Height * .53 || area < hull * (side <= 7 ? .60 : .66) || area > hull * .97
                    || hull < .66 * Cv2.MinEnclosingTriangle(shape, out _)) continue;
                using var colors = new Mat(corner, box);
                using var pixels = new Mat(mask, box);
                Cv2.MeanStdDev(colors, out _, out Scalar deviation, pixels);
                if (Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) < 10) continue;
                if (++attempts > 4) return null;
                var low = (int)Math.Max(23, side * 3.6);
                var high = Math.Min(62, side * 6);
                var sectors = cropped ? 7 : 10;
                // 海面与深色地形交界可能明度相同。只在同一箭心复查色差圆环，仍要求径向一致。
                var ring = SearchRing(frame, point, low, high, 2, minimumSectors: sectors, minGradient: 36, checkAlignment: true)
                    ?? SearchRing(frame, point, low, high, 2, minimumSectors: sectors, minGradient: 36, checkAlignment: true,
                        chroma: true);
                if (ring is not { } radius) continue;
                if (cropped) return new(scan, point, .45);
                // 小窗中圆周有时只剩 46 像素。让外沿约在裁切半径的 86% 处，
                // 避免固定补到 64 时把圆框和标字算入地形。普通尺寸仍按实测半径裁切。
                var half = Math.Max(radius, Math.Clamp((int)Math.Ceiling(radius / .86), MinimumTinySide / 2, 32));
                var x = (int)Math.Ceiling(point.X) - half;
                var y = (int)Math.Ceiling(point.Y) - half;
                if (x < 0 || y < 0 || x + 2 * half > frame.Width || y + 2 * half > frame.Height) continue;
                return new(new Rect(x, y, 2 * half, 2 * half), new(point.X - x, point.Y - y), .45);
            }
        }
        return null;
    }

    // 游戏整窗保留原始箭身像素，先从箭心向外找圆。对高分辨率窗口先缩整帧
    // 会把箭头、白标和传送点粘在一起，也容易把附近的青色特效当成更大的箭身。
    internal static MinimapCandidate? FindGameHud(Mat frame)
    {
        var h = frame.Height;
        if (h < 320 || frame.Width < 320 || frame.Channels() != 3) return null;
        using var corner = new Mat(frame, new Rect(0, 0, Math.Min((int)(frame.Width * .22), (int)(h * .36)), (int)(h * .26)));
        using var hsv = new Mat();
        Cv2.CvtColor(corner, hsv, ColorConversionCodes.BGR2HSV);
        var bodies = ArrowDetector.PlayerBounds(hsv, true, h * .034, checkRim: true)
            .Where(b => b.X >= h * .045 && b.Y >= h * .035 && Math.Max(b.Width, b.Height) >= h * .0065
                && Math.Max(b.Width, b.Height) <= Math.Min(b.Width, b.Height) * 1.55)
            .OrderByDescending(b => b.Width * b.Height).Take(4);
        foreach (var body in bodies)
        {
            var side = Math.Max(body.Width, body.Height);
            var center = new MapPoint(body.X + body.Width / 2d, body.Y + body.Height / 2d);
            var minimum = Math.Max(32, (int)Math.Round(side * 3.25));
            var maximum = (int)Math.Min(Math.Min(center.X, center.Y) + 3, Math.Min(h * .135, side * 6.0));
            if (minimum > maximum) continue;
            var arrow = FindPlayerCenter(frame, center, side * 4.5);
            if (arrow == null || Math.Abs(arrow.Value.X - center.X) > side * .25
                || Math.Abs(arrow.Value.Y - center.Y) > side * .25) continue;
            var tolerance = Math.Clamp((int)Math.Round(side * .14), 2, 6);
            var ring = SearchRing(frame, center, minimum, maximum, tolerance, minimumSectors: side >= 15 ? 7 : 9);
            if (ring == null && side >= h * .015 && center.Y <= h * .17)
            {
                // 亮雾会淹没灰色圆周。只在原像素箭尾成立、且常规游戏半径与箭身比例
                // 重合的窄带内复核弱边缘，要求至少九个扇区，避开更小的岛屿内圈。
                var low = Math.Max(minimum, (int)Math.Ceiling(h * .083));
                var high = Math.Min(maximum, (int)Math.Floor(h * .11));
                if (low <= high)
                    ring = SearchRing(frame, center, low, high, tolerance, minGradient: 32);
            }
            if (ring is not { } radius) continue;
            var region = Rect.Intersect(new((int)Math.Round(center.X) - radius, (int)Math.Round(center.Y) - radius,
                radius * 2, radius * 2), new(0, 0, frame.Width, frame.Height));
            if (Math.Min(region.Width, region.Height) < 64) continue;
            using var crop = new Mat(frame, region);
            var point = new MapPoint(arrow.Value.X - region.X, arrow.Value.Y - region.Y);
            if (!IsMapSymbol(crop, point)) return new(region, point, .45);
        }
        return null;
    }

    // 对攻略中放大的 HUD，先以可见的箭身为中心，沿半径找圆周。只做左上角一次小范围
    // 梯度计算，角度覆盖不足、箭头受遮挡或地形没有匹配时仍由完整圆检测兜底。
    internal static MinimapCandidate? FindLargeHud(Mat frame)
    {
        if (frame.Height < 560 || frame.Width < 640) return null;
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
        if (frame.Width < 320 || frame.Height < 280) return null;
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
            // 放大画面中的建筑会产生大量弱圆心，逐个估计半径很慢。先仅检查强圆，
            // 还须在原像素找到独立箭身。证据不足时对同一份灰度图做完整搜索。
            if (!compact && frame.Height >= 560
                && FindRimPlayer(frame, gray, scale, min, max, 40, strong: true) is { } large) return large;
            if (FindRimPlayer(frame, gray, scale, min, max, compact ? 21 : 27) is { } found) return found;
        }
        return null;
    }

    private static MinimapCandidate? FindRimPlayer(Mat frame, Mat gray, double scale, int min, int max,
        int threshold, bool strong = false)
    {
        var circles = Cv2.HoughCircles(gray, HoughModes.Gradient, 1.2, 14, 72, threshold, min, max);
        foreach (var circle in circles.Take(4))
        {
            var radius = circle.Radius / scale;
            if (strong && radius < frame.Height * .20) continue;
            var center = new Point2d(circle.Center.X / scale, circle.Center.Y / scale);
            var region = Rect.Intersect(new((int)(center.X - radius), (int)(center.Y - radius),
                (int)(2 * radius), (int)(2 * radius)), new(0, 0, frame.Width, frame.Height));
            if (Math.Min(region.Width, region.Height) < 64) continue;
            var anchor = new MapPoint(center.X - region.X, center.Y - region.Y);
            using var crop = new Mat(frame, region);
            // 先在圆心附近检查原图着色。没有箭身的圆无需反复放大搜索方向。
            var centerOnly = FindPlayerCenter(crop, anchor, radius);
            if (centerOnly is { } known) return new(region, known, .45);
            if (strong) continue;
            var half = Math.Max(5, (int)Math.Ceiling(radius * .22));
            var middle = Rect.Intersect(new Rect((int)anchor.X - half, (int)anchor.Y - half, 2 * half + 1, 2 * half + 1),
                new Rect(0, 0, crop.Width, crop.Height));
            using var central = new Mat(crop, middle);
            using var hsv = new Mat(); using var cyan = new Mat();
            Cv2.CvtColor(central, hsv, ColorConversionCodes.BGR2HSV);
            // 环形建筑里的暗青水道也能拼出箭形，地形匹配成功仍会把位置钉在水道上。
            // 仅在没有独立箭身的回退路径，要求原图在候选箭心附近确实有亮青内芯。
            Cv2.InRange(hsv, new(80, 120, 170), new(106, 255, 255), cyan);
            var minimum = Math.Max(5, radius * radius * .001);
            if (Cv2.CountNonZero(cyan) < minimum) continue;
            var arrow = MapLocator.DetectArrow(crop, anchor, true);
            if (arrow?.PixelCenter is not { } p || Math.Abs(p.X - anchor.X) > radius * .13
                || Math.Abs(p.Y - anchor.Y) > radius * .13) continue;
            var reach = (int)Math.Ceiling(radius * .08);
            var core = Rect.Intersect(new((int)p.X - reach, (int)p.Y - reach, 2 * reach + 1, 2 * reach + 1), middle);
            using var inside = new Mat(cyan, new Rect(core.X - middle.X, core.Y - middle.Y, core.Width, core.Height));
            if (Cv2.CountNonZero(inside) >= minimum) return new(region, p, arrow.Score);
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
            if (box.Width >= 12 && box.Height < box.Width * .9 && IsDiamondBadge(crop, roi, box)) return true;
            // 缩小后实心三角的斜边也会有大量阶梯，面积比可低于 0.9。
            // 若凸包仍几乎填满外接三角形，检查实际凹入深度，不能只累加阶梯面积。
            var compactTriangle = side < 24 && area >= .90 * Cv2.MinEnclosingTriangle(shape, out _);
            var solid = Cv2.ContourArea(shape) > area * .91 && shape.All(p => Cv2.PointPolygonTest(hull, p, true) <= 1);
            if (solid || compactTriangle && shape.All(p => Cv2.PointPolygonTest(hull, p, true) <= 1.25))
            {
                if (side >= 24) return true;
                if ((side >= 15 || side >= 9 && crop.Width < 112) && HasCompressedNotch(hsv, anchor, side)) continue;
                if (solid && side >= 17) return true;
                // 低清贴标箭头的尾凹口可能不足一像素。只有内部仍是平坦色块才作实心标记处理。
                using var interior = new Mat(roi.Size, MatType.CV_8UC1, Scalar.Black);
                Cv2.DrawContours(interior, [shape], -1, Scalar.White, -1);
                // 极小箭头腐蚀一圈后可能只剩一个像素，标准差会错误地变为零。
                if (side > 13 || crop.Width >= 112)
                {
                    using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
                    Cv2.Erode(interior, interior, kernel);
                }
                Cv2.MeanStdDev(patch, out _, out Scalar deviation, interior);
                if (Math.Max(deviation.Val0, Math.Max(deviation.Val1, deviation.Val2)) < 8) return true;
            }
            var polygon = Cv2.ApproxPolyDP(shape, Math.Max(1, side * .045), true);
            if (polygon.Length is >= 8 and <= 12
                && polygon.Count(p => Cv2.PointPolygonTest(hull, p, true) > side * .15) >= 4) return true;
        }
        return false;
    }

    // 菱形标记内的青色半圆也有两个尖角和凹口，甚至能和附近的圆形建筑同时命中。
    // 仅在同一中心同时看到白色下半圆和包围它的白菱形时排除，避免误伤贴标的玩家。
    private static bool IsDiamondBadge(Mat crop, Rect roi, Rect body)
    {
        var side = body.Width;
        var x = roi.X + body.X + side / 2;
        var y = roi.Y + body.Y + side / 2;
        var bounds = Rect.Intersect(new(x - 2 * side, y - 2 * side, 4 * side, 4 * side), new(0, 0, crop.Width, crop.Height));
        using var patch = new Mat(crop, bounds);
        using var white = MapLocator.Gray(patch);
        Cv2.Threshold(white, white, 210, 255, ThresholdTypes.Binary);
        Cv2.FindContours(white, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        var lower = false;
        var diamond = false;
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            var dx = box.X + box.Width / 2d + bounds.X - x;
            var dy = box.Y + box.Height / 2d + bounds.Y - y;
            if (Math.Abs(dx) > side * .18) continue;
            if (box.Width >= side * .5 && box.Width <= side && box.Height <= side * .6
                && dy >= side * .12 && dy <= side * .52 && Cv2.ContourArea(contour) >= side * side * .10)
                lower = true;
            if (Math.Abs(dy) < side * .18 && box.Width >= side * 2 && box.Width <= side * 3.2
                && Math.Abs(box.Width - box.Height) < side * .4 && IsDiamond(contour, box)) diamond = true;
            if (lower && diamond) return true;
        }
        return false;
    }

    // 缩放后宽色带会把尾凹口与蓝色描边连在一起。只复查小箭头，且两条窄色带
    // 必须在同一处看到凹口，不能把插值、压缩引起的单个锯齿当作箭翼。
    private static bool HasCompressedNotch(Mat hsv, Point2f anchor, int side)
    {
        using var mask = new Mat();
        static bool Agree(List<Point> first, List<Point> second) =>
            first.Any(a => second.Any(b => Math.Abs(a.X - b.X) <= 2 && Math.Abs(a.Y - b.Y) <= 2));
        if (Agree(Notches(97, 170), Notches(94, 150))) return true;
        // 亮色描边与扇形视野重叠时，明亮内芯和包含描边的外圈仍应指向同一缺口。
        var outer = Notches(96, 120, 155);
        return outer.Count != 0 && (Agree(Notches(97, 145), outer) || Agree(Notches(97, 170, 220), outer));

        List<Point> Notches(int hue, int saturation, int value = 190)
        {
            Cv2.InRange(hsv, new(81, saturation, value), new(hue, 255, 255), mask);
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var body in contours)
            {
                var box = Cv2.BoundingRect(body);
                if (Math.Max(box.Width, box.Height) < .75 * side || Cv2.PointPolygonTest(body, anchor, false) <= 0) continue;
                var hull = Cv2.ConvexHull(body);
                var area = Cv2.ContourArea(hull);
                var fill = Cv2.ContourArea(body) / area;
                if (fill is < .66 or > .90 || area < .78 * Cv2.MinEnclosingTriangle(body, out _)) continue;
                var depth = side <= 13 ? 1.05 : Math.Max(1.2, .07 * side);
                return body.Where(p => Cv2.PointPolygonTest(hull, p, true) >= depth).ToList();
            }
            return [];
        }
    }

    // 地形几何通过后再细化位置，避免转向时箭头外接框的中心跟着箭尖摆动。
    // 小尺寸游戏画面和放大攻略使用相同的箭心。箭身过小、被遮挡或没有尾凹口时保留原锚点。
    internal static MapLocation RefinePlayerPixel(Mat crop, MapLocation location)
    {
        var side = Math.Min(crop.Width, crop.Height);
        if (side < 96 || crop.Channels() != 3 || location.PlayerPixel is not { } anchor) return location;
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
        // 宽色带有时会连上描边，填平真正的尾凹口。此时斜边的台阶会把
        // 二阶矩修正推向箭尾，必须能在当前轮廓上看到凹口才调整箭心。
        if (refine) return TryBody(97, 145, 190, true) ?? TryBody(97, 170, 220, true);
        // 白色标注下的蓝色楼层标识容易与箭翼粘连。放大 HUD 优先提取窄色带，
        // 保留原始像素的三角形、凹口及圆心约束。这里只确认位置，不推断方向。
        if (radius > 82) return TryBody(97, 170, 190) ?? TryBody(100, 150, 175);
        var body = TryBody(100, 150, 175) ?? TryBody(97, 170, 190) ?? TryBody(92, 210, 190);
        if (body != null || radius < 48) return body;
        // 小箭头转向时压缩色边可能连到白标和视野扇形。只取两次都能独立
        // 看到三角轮廓、尾凹口且重心相符的青色内芯，不凭旧箭心补位置。
        var narrow = TryBody(94, 145, 220, true) ?? TryBody(94, 145, 205, true) ?? TryBody(94, 145, 155, true)
            ?? TryBody(94, 210, 205, true);
        if (narrow is not { } a) return null;
        var second = TryBody(97, 170, 220, true) ?? TryBody(94, 170, 175, true)
            ?? TryBody(94, 190, 155, true) ?? TryBody(96, 120, 155, true);
        if (second is not { } b || Math.Abs(a.X - b.X) > 1.5 || Math.Abs(a.Y - b.Y) > 1.5) return null;
        return new((a.X + b.X) / 2, (a.Y + b.Y) / 2);

        MapPoint? TryBody(int hue, int saturation, int value, bool requireNotch = false)
        {
            Cv2.InRange(hsv, new(81, saturation, value), new(hue, 255, 255), mask);
            Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var shape in contours.OrderByDescending(c => Cv2.ContourArea(c)))
                if (Center(shape, requireNotch) is { } center) return center;
            return null;
        }

        MapPoint? Center(Point[] shape, bool requireNotch)
        {
            var box = Cv2.BoundingRect(shape);
            if (box.X == 0 || box.Y == 0 || box.Right == r.Width || box.Bottom == r.Height) return null;
            var side = Math.Max(box.Width, box.Height);
            // 外接框按完整像素计数。边长上限向上取整，防止斜向箭翼多占一个像素时退回偏心的内圈。
            if (side < Math.Max(6, radius * .09) || side > Math.Ceiling(radius * .34) || Math.Min(box.Width, box.Height) < side * .53)
                return null;
            var area = Cv2.ContourArea(shape);
            var outline = Cv2.ConvexHull(shape);
            var hull = Cv2.ContourArea(outline);
            // 箭尾的凹口在原像素中可见；实心三角、圆标、零碎色块均不给锚点。
            if (area < 16 || hull - area < Math.Max(2, hull * .06) || area < hull * .66) return null;
            // 压缩后的箭身两翼可能各有多个锯齿。凸包应呈三角形，凹陷面积由上方条件复核。
            if (hull < .74 * Cv2.MinEnclosingTriangle(shape, out _)) return null;
            if (requireNotch && (side < 9 || !shape.Any(p => Cv2.PointPolygonTest(outline, p, true) >= 1.2))) return null;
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

    private static int? SearchRing(Mat frame, MapPoint player, int min, int max, int tolerance, bool recenter = false,
        int minimumSectors = 9, int minGradient = 48, bool checkAlignment = false, bool chroma = false)
    {
        var side = max + tolerance + 4;
        var bounds = Rect.Intersect(new Rect((int)player.X - side, (int)player.Y - side, 2 * side, 2 * side),
            new(0, 0, frame.Width, frame.Height));
        using var patch = new Mat(frame, bounds);
        using var gray = chroma ? MapLocator.Query.Chroma(patch) : MapLocator.Gray(patch);
        using var gx = new Mat(); using var gy = new Mat();
        Cv2.GaussianBlur(gray, gray, new(5, 5), 1.2);
        Cv2.Sobel(gray, gx, MatType.CV_32FC1, 1, 0);
        Cv2.Sobel(gray, gy, MatType.CV_32FC1, 0, 1);
        var x = player.X - bounds.X; var y = player.Y - bounds.Y;
        var radius = FindRingRadius(gx, gy, new(x, y), min, max, tolerance, minimumSectors, minGradient, checkAlignment);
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
        int radialTolerance, int minimumSectors, int minGradient = 48, bool checkAlignment = false)
    {
        // 圆环可以被指南针标字覆盖。只统计径向边缘，并要求同一半径得到多个方向的支持。
        Span<UInt128> radiusVotes = stackalloc UInt128[maximum + 1];
        radiusVotes.Clear();
        Span<UInt128> aligned = checkAlignment ? stackalloc UInt128[maximum + 1] : [];
        aligned.Clear();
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
                var tangent = Math.Abs(dx * direction.Y - dy * direction.X);
                if (radial <= minGradient || tangent >= radial * .64) continue;
                for (var r = Math.Max(minimum, radius - radialTolerance); r <= Math.Min(maximum, radius + radialTolerance); r++)
                {
                    radiusVotes[r] |= vote;
                    if (checkAlignment && tangent < radial * .15) aligned[r] |= vote;
                }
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
        // 小半径下方框四条边也能落在相同的容差带内。弱箭身必须有至少三分之一
        // 的有效方向近乎正对圆心，不能从方框旁再挑一个得分更低的半径。
        if (checkAlignment && bestRadius is { } best
            && UInt128.PopCount(aligned[best]) * 3 < UInt128.PopCount(radiusVotes[best])) return null;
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
        if (IsFullMap(frame))
        {
            global = global with { FailureStage = "full_map" };
            return null;
        }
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
