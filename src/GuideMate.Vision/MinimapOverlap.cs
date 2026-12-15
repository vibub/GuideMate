using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GuideMate.Vision;

/// <summary>底图未覆盖时，用两路当前可见的地形求相对位置。只保留掩去标记的短时内存样本。</summary>
public sealed class MinimapOverlap
{
    private const int Side = 192;
    private readonly byte[] _tones, _descriptors;
    private readonly KeyPoint[] _points;
    public Rect Region { get; }
    public MapLocation View { get; }

    private MinimapOverlap(Rect region, MapLocation view, KeyPoint[] points, byte[] descriptors, byte[] tones)
    {
        Region = region;
        View = view;
        _points = points;
        _descriptors = descriptors;
        _tones = tones;
    }

    public static MinimapOverlap? Read(Mat frame, Rect region, bool fullFrame = false)
    {
        var side = Math.Min(region.Width, region.Height);
        if (frame.Channels() != 3 || side < 96 || region.X < 0 || region.Y < 0
            || region.Right > frame.Width || region.Bottom > frame.Height
            || fullFrame && MinimapDetector.IsFullMap(frame)) return null;
        using var crop = new Mat(frame, region);
        var center = new MapPoint(crop.Width / 2d, crop.Height / 2d);
        // 旧裁切只能提示位置，当前画面仍须看得到箭身。不能靠方向标、圆周或中心箭头配准。
        var player = MinimapDetector.FindPlayerCenter(crop, center, side / 2d)
            ?? MapLocator.DetectArrow(crop, center, true)?.PixelCenter;
        if (player is not { } p || Math.Abs(p.X - center.X) > side * .08 || Math.Abs(p.Y - center.Y) > side * .08
            || MinimapDetector.IsMapSymbol(crop, p)
            || fullFrame && !MinimapDetector.HasHudRim(frame, region, p)) return null;
        var scale = (double)Side / side;
        var square = new Rect((crop.Width - side) / 2, (crop.Height - side) / 2, side, side);
        var view = MinimapDetector.RefinePlayerPixel(crop, new(scale, 0, (.5 - square.X) * scale - .5,
            (.5 - square.Y) * scale - .5, crop.Width, crop.Height, 1) { PlayerPixel = p }, compact: true);
        using var source = new Mat(crop, square);
        using var normalized = new Mat();
        Cv2.Resize(source, normalized, new(Side, Side), interpolation: side > Side ? InterpolationFlags.Area : InterpolationFlags.Linear);
        using var gray = MapLocator.Gray(normalized);
        using var icons = MapIconMask.Create(normalized);
        using var valid = new Mat(Side, Side, MatType.CV_8UC1, Scalar.Black);
        var at = new Point((int)Math.Round(view.Position.X), (int)Math.Round(view.Position.Y));
        Cv2.Circle(valid, at, 80, Scalar.White, -1);
        Cv2.Circle(valid, at, 21, Scalar.Black, -1);
        valid.SetTo(Scalar.Black, icons);
        Cv2.MeanStdDev(gray, out _, out Scalar deviation, valid);
        if (deviation.Val0 < 12) return null;
        using var sift = SIFT.Create(384, contrastThreshold: .025);
        using var descriptors = new Mat();
        sift.DetectAndCompute(gray, valid, out var points, descriptors);
        if (points.Length < 12) return null;

        // 压成定长字节行，后台任务结束后无需跨线程借用任何原生图像或索引。
        var bytes = new byte[points.Length * 128];
        using var packed = new Mat();
        descriptors.ConvertTo(packed, MatType.CV_8UC1);
        var rows = packed.AsRows<byte>();
        for (var i = 0; i < points.Length; i++) rows[i].CopyTo(bytes.AsSpan(i * 128, 128));
        Cv2.GaussianBlur(gray, gray, new(5, 5), 1);
        var pixels = gray.AsRows<byte>();
        var mask = valid.AsRows<byte>();
        var tones = new byte[Side * Side];
        for (var y = 0; y < Side; y++)
        for (var x = 0; x < Side; x++)
            if (mask[y][x] != 0) tones[y * Side + x] = Math.Max((byte)1, pixels[y][x]);
        return new(region, view, points, bytes, tones);
    }

    private Mat Descriptors()
    {
        var matrix = new Mat(_points.Length, 128, MatType.CV_8UC1);
        var rows = matrix.AsRows<byte>();
        for (var i = 0; i < _points.Length; i++) _descriptors.AsSpan(i * 128, 128).CopyTo(rows[i]);
        return matrix;
    }

    // 返回的是归一化游戏小地图中的点，不能作为底图位置、楼层或方向的证据。
    public MapPoint? ProjectTo(MinimapOverlap game)
    {
        using var guideRows = Descriptors();
        using var gameRows = game.Descriptors();
        using var matcher = new BFMatcher(NormTypes.L2);
        var neighbors = matcher.KnnMatch(guideRows, gameRows, 2);
        var fit = MapLocator.MatchViews(neighbors, _points, game._points, new(Side, Side), View.Position, out var shift);
        if (fit == null || fit.A is < .75 or > 1.33 || Math.Abs(fit.B) > .04 * fit.A) return null;
        if (MatchesTerrain(game, fit)) return fit.Position;
        return shift != null && MatchesTerrain(game, shift) ? shift.Position : null;
    }

    private bool MatchesTerrain(MinimapOverlap game, MapLocation fit)
    {
        var dx = fit.Position.X - game.View.Position.X;
        var dy = fit.Position.Y - game.View.Position.Y;
        if (dx * dx + dy * dy > 60 * 60) return false;

        // 多层常共用墙体。逐块复核重叠区的实际明暗，防止相同轮廓跨层连线。
        Span<int> textured = stackalloc int[36];
        textured.Clear();
        var count = 0; var different = 0; var blocks = 0;
        double error = 0, xx = 0, yy = 0, xy = 0;
        for (var y = 2; y < Side - 2; y += 2)
        for (var x = 2; x < Side - 2; x += 2)
        {
            var i = y * Side + x;
            var a = _tones[i];
            if (a == 0) continue;
            var q = fit.ToAtlas(new(x, y));
            var u = (int)Math.Round(q.X); var v = (int)Math.Round(q.Y);
            if (u < 2 || u >= Side - 2 || v < 2 || v >= Side - 2) continue;
            var j = v * Side + u;
            var b = game._tones[j];
            if (b == 0) continue;
            count++;
            var delta = Math.Abs(a - b);
            error += delta;
            if (delta > 30) different++;
            if (_tones[i + 2] == 0 || _tones[i + 2 * Side] == 0
                || game._tones[j + 2] == 0 || game._tones[j + 2 * Side] == 0) continue;
            var ax = a - _tones[i + 2]; var ay = a - _tones[i + 2 * Side];
            var bx = b - game._tones[j + 2]; var by = b - game._tones[j + 2 * Side];
            xx += ax * ax + ay * ay;
            yy += bx * bx + by * by;
            var dot = ax * bx + ay * by;
            xy += dot;
            if (dot > 144 && ++textured[y / 32 * 6 + x / 32] == 5) blocks++;
        }
        return count >= 1200 && blocks >= 6 && different <= .045 * count && error <= 12 * count
            && 2 * xy >= .76 * (xx + yy);
    }
}
