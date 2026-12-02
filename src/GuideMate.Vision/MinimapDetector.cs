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
        using var small = new Mat(); Cv2.Resize(frame, small, new(), scale, scale);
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
