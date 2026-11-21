using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GuideMate.Vision;

/// <summary>单次定位耗时；匹配计算与原生索引锁等待分别记录。</summary>
public readonly record struct MapMatchDiagnostics(double MatchMs, double LockWaitMs);

/// <summary>地表北向地图定位。仅使用图像；不读取游戏内存。</summary>
public sealed class MapLocator : IDisposable
{
    private readonly object _matchGate = new();
    private readonly SIFT _features;
    private readonly Mat _descriptors;
    private readonly KeyPoint[] _points;
    private readonly Size _size;
    private readonly DescriptorMatcher? _indexedMatcher;
    private readonly bool _isNeighborhood;

    private sealed record RecoverySeed(MapLocation Location, HashSet<Point2f> AtlasPoints, int Count);

    /// <summary>兼容上游 28 字节关键点记录和 PNG 编码 SIFT 描述子；解析器独立实现。</summary>
    public MapLocator(string featureDirectory)
    {
        var keypointPath = Path.Combine(featureDirectory, BuiltInMapAssets.KeypointsFile);
        var count = new FileInfo(keypointPath).Length / 28;
        if (count < 30 || count > 2_000_000 || new FileInfo(keypointPath).Length % 28 != 0)
            throw new InvalidDataException("地图关键点文件格式不正确。");
        _size = new(22 * 2048, 19 * 2048);
        _points = new KeyPoint[(int)count];
        using (var reader = new BinaryReader(File.OpenRead(keypointPath)))
            for (var i = 0; i < _points.Length; i++)
            {
                var x = reader.ReadSingle(); var y = reader.ReadSingle();
                var size = reader.ReadSingle(); var angle = reader.ReadSingle(); var response = reader.ReadSingle();
                var octave = reader.ReadInt32(); var classId = reader.ReadInt32();
                if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || y < 0 || x >= _size.Width || y >= _size.Height)
                    throw new InvalidDataException("地图关键点坐标超出当前资源范围。");
                _points[i] = new(x, y, size, angle, response, octave, classId);
            }
        _features = SIFT.Create(2000); _descriptors = new();
        try
        {
            using var encoded = Cv2.ImRead(Path.Combine(featureDirectory, BuiltInMapAssets.DescriptorsFile), ImreadModes.Grayscale);
            if (encoded.Rows != count || encoded.Cols != 128) throw new InvalidDataException("地图关键点与描述子数量不一致。");
            encoded.ConvertTo(_descriptors, MatType.CV_32FC1);
            _indexedMatcher = new FlannBasedMatcher(new OpenCvSharp.Flann.KDTreeIndexParams(2), new OpenCvSharp.Flann.SearchParams(96));
            _indexedMatcher.Add([_descriptors]); _indexedMatcher.Train();
        }
        catch { Dispose(); throw; }
    }

    public MapLocator(Mat atlas)
    {
        if (atlas.Empty() || atlas.Width > 8192 || atlas.Height > 8192)
            throw new ArgumentException("底图应为非空且边长不超过 8192 像素的单个地表区域。");
        _features = SIFT.Create(18000); _descriptors = new();
        _size = atlas.Size();
        try
        {
            using var gray = Gray(atlas);
            _features.DetectAndCompute(gray, null, out _points, _descriptors);
            if (_points.Length < 30) throw new ArgumentException("底图缺少可识别的地形纹理。");
        }
        catch { Dispose(); throw; }
    }

    /// <summary>已定位后的邻域索引，减少相似地形在全地图中的竞争；坐标仍来自绝对底图。</summary>
    public MapLocator? CreateLocal(MapLocation location)
    {
        var p = location.Position;
        var radius = Math.Max(300, Math.Sqrt(location.A * location.A + location.B * location.B) * Math.Max(location.Width, location.Height));
        var indices = Enumerable.Range(0, _points.Length).Where(i => Math.Abs(_points[i].Pt.X - p.X) < radius
            && Math.Abs(_points[i].Pt.Y - p.Y) < radius).ToArray();
        return indices.Length < 30 ? null : new MapLocator(this, indices);
    }

    private MapLocator(MapLocator source, int[] indices)
    {
        _isNeighborhood = true;
        _size = source._size; _points = indices.Select(i => source._points[i]).ToArray();
        _features = SIFT.Create(2000); _descriptors = new(indices.Length, 128, MatType.CV_32FC1);
        try
        {
            var sourceRows = source._descriptors.AsRows<float>(); var destinationRows = _descriptors.AsRows<float>();
            for (var i = 0; i < indices.Length; i++)
            {
                sourceRows[indices[i]].CopyTo(destinationRows[i]);
            }
            _indexedMatcher = new FlannBasedMatcher(new OpenCvSharp.Flann.KDTreeIndexParams(2), new OpenCvSharp.Flann.SearchParams(96));
            _indexedMatcher.Add([_descriptors]); _indexedMatcher.Train();
        }
        catch { Dispose(); throw; }
    }

    public MapLocation? Locate(Mat minimap, bool requirePlayerArrow = false, MapPoint? playerPixel = null)
        => Locate(minimap, out _, requirePlayerArrow, playerPixel);

    public MapLocation? Locate(Mat minimap, out MapMatchDiagnostics diagnostics,
        bool requirePlayerArrow = false, MapPoint? playerPixel = null)
    {
        // 两路共享全图索引；SIFT/FLANN 原生实例不能同时查询。各路诊断由调用者持有，不共享末次计时。
        var started = Stopwatch.GetTimestamp();
        diagnostics = default;
        var acquired = started;
        using var raw = new Mat();
        Mat? masked = null;
        try
        {
            KeyPoint[] rawPoints, maskedPoints;
            RecoverySeed? seed, maskedSeed;
            lock (_matchGate)
            {
                acquired = Stopwatch.GetTimestamp();
                if (minimap.Empty() || minimap.Width < 96 || minimap.Height < 96) return null;
                if (requirePlayerArrow)
                {
                    var center = playerPixel ?? new MapPoint(minimap.Width / 2d, minimap.Height / 2d);
                    if (ArrowDetector.DetectNear(minimap, center)?.PixelCenter is not { } detected) return null;
                    playerPixel ??= detected;
                }
                using var gray = Gray(minimap);
                rawPoints = Extract(gray, playerPixel, null, raw);
                var result = Match(rawPoints, raw, gray.Size(), playerPixel, out seed);
                if (result != null || minimap.Channels() != 3) return result;
                using var icons = MapIconMask.Create(minimap);
                var fraction = Cv2.CountNonZero(icons) / (double)minimap.Total();
                if (fraction < .003) return null;
                if (fraction >= .05) RemoveIconContrast(gray, icons);
                masked = new Mat();
                maskedPoints = Extract(gray, playerPixel, icons, masked);
                result = Match(maskedPoints, masked, gray.Size(), playerPixel, out maskedSeed);
                if (result != null || fraction < .05 || _isNeighborhood) return result;
            }

            // 全图只能提出一个邻域。复用同帧描述子，在共享索引锁外独立查询并验证新增地形点。
            if (maskedSeed != null && (seed == null || maskedSeed.Count > seed.Count)) seed = maskedSeed;
            if (seed == null) return null;
            using var nearby = CreateLocal(seed.Location);
            return nearby?.Match(rawPoints, raw, minimap.Size(), playerPixel, out _, seed)
                ?? nearby?.Match(maskedPoints, masked, minimap.Size(), playerPixel, out _, seed);
        }
        finally
        {
            masked?.Dispose();
            diagnostics = new(Stopwatch.GetElapsedTime(acquired).TotalMilliseconds,
                Stopwatch.GetElapsedTime(started, acquired).TotalMilliseconds);
        }
    }

    // SIFT 的描述子覆盖关键点周围的一片区域。即使中心在真地形上，邻近图标的亮边也会污染描述子。
    // 只在密集遮挡的第二次查询时中和这些亮边，遮罩内始终禁止取关键点。
    private static void RemoveIconContrast(Mat gray, Mat icons)
    {
        using var visible = new Mat();
        Cv2.BitwiseNot(icons, visible);
        using var weights = new Mat();
        visible.ConvertTo(weights, MatType.CV_32FC1, 1d / 255);
        using var values = new Mat();
        gray.ConvertTo(values, MatType.CV_32FC1);
        values.SetTo(Scalar.Black, icons);
        var side = Math.Clamp((int)(Math.Min(gray.Width, gray.Height) * .09) | 1, 15, 75);
        var window = new Size(side, side);
        Cv2.Blur(weights, weights, window);
        Cv2.Blur(values, values, window);
        Cv2.Max(weights, 1d / (side * side), weights);
        Cv2.Divide(values, weights, values);
        using var surrounding = new Mat();
        values.ConvertTo(surrounding, MatType.CV_8UC1);
        surrounding.CopyTo(gray, icons);
    }

    private KeyPoint[] Extract(Mat gray, MapPoint? playerPixel, Mat? icons, Mat descriptors)
    {
        using var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.Black);
        var center = playerPixel is { } player ? new Point((int)player.X, (int)player.Y) : new Point(gray.Width / 2, gray.Height / 2);
        var radius = Math.Min(gray.Width, gray.Height) / 2;
        Cv2.Circle(mask, center, (int)(radius * (icons == null ? .88 : .94)), Scalar.White, -1);
        Cv2.Circle(mask, center, (int)(radius * .17), Scalar.Black, -1);
        if (icons != null) mask.SetTo(Scalar.Black, icons);
        _features.DetectAndCompute(gray, mask, out var points, descriptors);
        return points;
    }

    private MapLocation? Match(KeyPoint[] points, Mat descriptors, Size size, MapPoint? playerPixel,
        out RecoverySeed? proposal, RecoverySeed? verify = null)
    {
        proposal = null;
        if (points.Length < 12 || descriptors.Empty()) return null;
        var radius = Math.Min(size.Width, size.Height) / 2;
        using var matcher = _indexedMatcher == null ? new BFMatcher(NormTypes.L2) : null;
        var matches = (_indexedMatcher?.KnnMatch(descriptors, 2) ?? matcher!.KnnMatch(descriptors, _descriptors, 2))
            .Where(m => m.Length == 2 && m[0].Distance < .7 * m[1].Distance)
            .Select(m => m[0]).OrderBy(m => m.Distance).DistinctBy(m => m.TrainIdx)
            .GroupBy(m => ((int)(points[m.QueryIdx].Pt.X * 4 / size.Width), (int)(points[m.QueryIdx].Pt.Y * 4 / size.Height)))
            .SelectMany(group => group.Take(12)).ToArray();
        if (matches.Length < (_isNeighborhood ? 12 : 8)) return null;
        var pairs = matches.Select(m => (Q: points[m.QueryIdx].Pt, T: _points[m.TrainIdx].Pt)).ToArray();

        // 两点求相似变换，以小地图像素误差做一致性检查，避免单应变换过度拟合。
        MapLocation? best = null; int[] bestInliers = [];
        var random = new Random(431);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var i = random.Next(pairs.Length); var j = random.Next(pairs.Length);
            var dx = pairs[j].Q.X - pairs[i].Q.X; var dy = pairs[j].Q.Y - pairs[i].Q.Y;
            var norm = dx * dx + dy * dy;
            if (norm < radius * radius * .15) continue;
            var tx = pairs[j].T.X - pairs[i].T.X; var ty = pairs[j].T.Y - pairs[i].T.Y;
            var a = (dx * tx + dy * ty) / norm; var b = (dx * ty - dy * tx) / norm;
            var scale = Math.Sqrt(a * a + b * b);
            if (scale < .2 || scale > 12 || Math.Abs(Math.Atan2(b, a)) > Math.PI / 15) continue;
            var candidate = new MapLocation(a, b, pairs[i].T.X - a * pairs[i].Q.X + b * pairs[i].Q.Y,
                pairs[i].T.Y - b * pairs[i].Q.X - a * pairs[i].Q.Y, size.Width, size.Height, 0);
            var inliers = Enumerable.Range(0, pairs.Length).Where(k =>
            {
                var p = candidate.ToMinimap(new(pairs[k].T.X, pairs[k].T.Y));
                return Math.Pow(p.X - pairs[k].Q.X, 2) + Math.Pow(p.Y - pairs[k].Q.Y, 2) <= 9;
            }).ToArray();
            if (inliers.Length > bestInliers.Length) { best = candidate; bestInliers = inliers; }
        }
        if (best == null || bestInliers.Length < 8 || bestInliers.Length < pairs.Length * .55) return null;
        var accepted = bestInliers.Select(i => pairs[i]).ToArray();
        var spanX = accepted.Max(p => p.Q.X) - accepted.Min(p => p.Q.X);
        var spanY = accepted.Max(p => p.Q.Y) - accepted.Min(p => p.Q.Y);
        var wide = spanX >= radius * .7 && spanY >= radius * .7;
        if (accepted.Length < 12 || !wide)
        {
            var mx = accepted.Average(p => p.Q.X); var my = accepted.Average(p => p.Q.Y);
            var xx = accepted.Average(p => Math.Pow(p.Q.X - mx, 2));
            var yy = accepted.Average(p => Math.Pow(p.Q.Y - my, 2));
            var xy = accepted.Average(p => (p.Q.X - mx) * (p.Q.Y - my));
            var spread = Math.Sqrt(Math.Pow(xx - yy, 2) + 4 * xy * xy);
            var minor = (xx + yy - spread) / 2; var major = (xx + yy + spread) / 2;
            // 单侧海岸仍需要原有的强二维支持才能直接输出。
            var coast = accepted.Length >= 24 && accepted.Length >= pairs.Length * .85
                && minor >= Math.Pow(radius * .08, 2) && major >= Math.Pow(radius * .25, 2);
            if (!coast)
            {
                if (!_isNeighborhood && accepted.Length >= pairs.Length * .65 && spanX >= radius * .27
                    && spanY >= radius * .27 && minor >= Math.Pow(radius * .04, 2))
                    proposal = ProposeNeighborhood(best with { PlayerPixel = playerPixel }, accepted);
                return null;
            }
        }
        // 使用所有内点最小二乘精修，不依赖额外的原生 calib3d 模块。
        var qx = accepted.Average(p => p.Q.X); var qy = accepted.Average(p => p.Q.Y);
        var ax = accepted.Average(p => p.T.X); var ay = accepted.Average(p => p.T.Y);
        double denominator = 0, real = 0, imaginary = 0;
        foreach (var p in accepted)
        {
            var x = p.Q.X - qx; var y = p.Q.Y - qy;
            denominator += x * x + y * y;
            real += x * (p.T.X - ax) + y * (p.T.Y - ay);
            imaginary += x * (p.T.Y - ay) - y * (p.T.X - ax);
        }
        var ra = real / denominator; var rb = imaginary / denominator;
        var result = new MapLocation(ra, rb, ax - ra * qx + rb * qy, ay - rb * qx - ra * qy,
            size.Width, size.Height, (double)accepted.Length / pairs.Length) { PlayerPixel = playerPixel };
        if (verify != null && !ConfirmsNeighborhood(verify, result, accepted)) return null;
        var position = result.Position;
        return position.X >= 0 && position.Y >= 0 && position.X < _size.Width && position.Y < _size.Height ? result : null;
    }

    private static (int X, int Y) Cell(Point2f q, MapLocation map) =>
        ((int)(q.X * 6 / map.Width), (int)(q.Y * 6 / map.Height));

    private static RecoverySeed? ProposeNeighborhood(MapLocation map, (Point2f Q, Point2f T)[] inliers)
    {
        var distinct = inliers.DistinctBy(p => p.T).ToArray();
        if (distinct.Length < 6 || distinct.Select(p => Cell(p.Q, map)).Distinct().Count() < 3) return null;
        var errors = distinct.Select(p =>
        {
            var q = map.ToMinimap(new(p.T.X, p.T.Y));
            return Math.Pow(p.Q.X - q.X, 2) + Math.Pow(p.Q.Y - q.Y, 2);
        }).Order().ToArray();
        return errors[errors.Length / 2] <= 1
            ? new(map, distinct.Select(p => p.T).ToHashSet(), inliers.Length) : null;
    }

    private static bool ConfirmsNeighborhood(RecoverySeed seed, MapLocation map, (Point2f Q, Point2f T)[] inliers)
    {
        var initial = seed.Location;
        var q = initial.ToMinimap(map.Position);
        var anchor = initial.PlayerPixel ?? new MapPoint(initial.Width / 2d, initial.Height / 2d);
        if (Math.Pow(q.X - anchor.X, 2) + Math.Pow(q.Y - anchor.Y, 2) > 36) return false;
        var scale = Math.Sqrt((map.A * map.A + map.B * map.B) / (initial.A * initial.A + initial.B * initial.B));
        var turn = Math.Abs(Math.Atan2(map.B, map.A) - Math.Atan2(initial.B, initial.A));
        if (scale < .95 || scale > 1.05 || turn > Math.PI / 45) return false;
        var additions = inliers.Where(p => !seed.AtlasPoints.Contains(p.T)).DistinctBy(p => p.T).ToArray();
        return additions.Length >= 4 && additions.Select(p => Cell(p.Q, map)).Distinct().Count() >= 2;
    }

    private static Mat Gray(Mat image)
    {
        if (image.Channels() == 1) return image.Clone();
        var gray = new Mat();
        Cv2.CvtColor(image, gray, image.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    public void Dispose() { _indexedMatcher?.Dispose(); _descriptors.Dispose(); _features.Dispose(); }
}
