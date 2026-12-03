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

    internal static IEnumerable<MinimapCandidate> Candidates(Mat frame, bool gameHud, Action? playerFound = null)
    {
        if (frame.Empty()) yield break;
        var scale = Math.Min(1, 1280d / frame.Width);
        using var resized = new Mat();
        if (scale < 1) Cv2.Resize(frame, resized, new(), scale, scale);
        var small = scale < 1 ? resized : frame;
        if (IsFullMap(small)) yield break;
        using var hsv = new Mat();
        Cv2.CvtColor(small, hsv, ColorConversionCodes.BGR2HSV);
        var maxSide = Math.Min(small.Width, small.Height) * .16;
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
                foreach (var candidate in MapRegions(frame, small, scale, player))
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


    private static bool IsFullMap(Mat frame)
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

    private static IEnumerable<MinimapCandidate> MapRegions(Mat frame, Mat small, double scale, Player player)
    {
        // 在箭头附近搜索圆环，避免全屏霍夫变换；允许攻略将圆环裁切到画面边缘。
        var extent = (int)Math.Min(Math.Min(small.Width, small.Height) * .48, player.Side * 8);
        var area = Rect.Intersect(new Rect((int)player.Point.X - extent, (int)player.Point.Y - extent, extent * 2, extent * 2), new(0, 0, small.Width, small.Height));
        using var local = new Mat(small, area); using var gray = new Mat();
        Cv2.CvtColor(local, gray, ColorConversionCodes.BGR2GRAY); Cv2.GaussianBlur(gray, gray, new(5, 5), 1.2);
        var circles = Cv2.HoughCircles(gray, HoughModes.Gradient, 1.5, 30, 100, 45,
            Math.Max(28, (int)(player.Side * 2.2)), Math.Max(30, (int)(player.Side * 7)));
        var radii = circles.Where(c => Math.Sqrt(Math.Pow(c.Center.X + area.X - player.Point.X, 2)
            + Math.Pow(c.Center.Y + area.Y - player.Point.Y, 2)) < c.Radius * .18)
            .Select(c => (double)c.Radius).Take(2).Concat(new[] { player.Side * 4d, player.Side * 5.5 });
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
            if (minimum > maximum || FindRingRadius(gradientX, gradientY, center, minimum, maximum, 3, 10) is not { } radius)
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
            if (arrow?.PixelCenter is { } player
                && Math.Abs(player.X - anchor.X) <= side * .25 / scale && Math.Abs(player.Y - anchor.Y) <= side * .25 / scale)
                return new(region, player, arrow.Score);
        }
        return null;
    }

    private static int? FindRingRadius(Mat gradientX, Mat gradientY, Point2d center, int minimum, int maximum,
        int radialTolerance, int minimumSectors)
    {
        // 圆环可以被指南针标字覆盖。只统计径向边缘，并要求同一半径得到多个方向的支持。
        Span<UInt128> radiusVotes = stackalloc UInt128[maximum + 1];
        radiusVotes.Clear();
        var rowsX = gradientX.AsRows<float>();
        var rowsY = gradientY.AsRows<float>();
        for (var i = 0; i < RingDirections.Length; i++)
        {
            var direction = RingDirections[i];
            var vote = (UInt128)1 << i;
            for (var radius = minimum - radialTolerance; radius <= maximum + radialTolerance; radius++)
            {
                var x = (int)Math.Round(center.X + radius * direction.X);
                var y = (int)Math.Round(center.Y + radius * direction.Y);
                if ((uint)x >= gradientX.Width || (uint)y >= gradientX.Height) continue;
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
