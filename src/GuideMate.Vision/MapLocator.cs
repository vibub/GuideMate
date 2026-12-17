using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GuideMate.Vision;

/// <summary>单次定位耗时；匹配计算与原生索引锁等待分别记录。</summary>
public readonly record struct MapMatchDiagnostics(double MatchMs, double LockWaitMs)
{
    internal string? FailureStage { get; init; }
    internal bool UsedEnlargement { get; init; }
    internal bool VerifiedMotion { get; init; }
}

/// <summary>北向地图定位。仅使用图像；不读取游戏内存。</summary>
public sealed class MapLocator : IDisposable
{
    private readonly object _matchGate = new();
    private readonly Mat _descriptors;
    private readonly KeyPoint[] _points;
    private readonly Size _size;
    private readonly DescriptorMatcher? _indexedMatcher;
    private readonly MapFeatureIndex? _compact;
    private readonly bool _isNeighborhood;
    private readonly Lazy<Dictionary<(int X, int Y), int[]>> _cells;
    private const int CellSide = 256;
    internal const int ExactSearchLimit = 650;
    private readonly object _regionGate = new();
    private readonly List<(MapPoint Center, MapLocator? Locator)> _regions = new(2);

    internal GeometricMatch? LocateRegion(MapPoint center, Query query, Func<bool>? expired)
    {
        // 分块中心量化到固定网格。同图两路和不同裁切尺度可复用同一局部描述子索引。
        lock (_regionGate)
        {
            if (expired?.Invoke() == true) return null;
            var index = _regions.FindIndex(r => r.Center == center);
            var local = index >= 0 ? _regions[index].Locator : CreateLocal(center, 768);
            if (index >= 0) _regions.RemoveAt(index);
            else if (_regions.Count == 2)
            {
                _regions[0].Locator?.Dispose();
                _regions.RemoveAt(0);
            }
            _regions.Add((center, local));
            return expired?.Invoke() == true ? null : local?.Locate(query, out _);
        }
    }

    private Lazy<Dictionary<(int X, int Y), int[]>> CreateCells() => new(() =>
        Enumerable.Range(0, _points.Length)
            .GroupBy(i => ((int)_points[i].Pt.X / CellSide, (int)_points[i].Pt.Y / CellSide))
            .ToDictionary(g => g.Key, g => g.ToArray()));


    private sealed record RecoverySeed(MapLocation Location, HashSet<Point2f> AtlasPoints, int Count);
    internal readonly record struct GeometricMatch(MapLocation Location, int Inliers, bool Supplemental = false);

    /// <summary>兼容上游 28 字节关键点记录和 PNG 编码 SIFT 描述子；解析器独立实现。</summary>
    public MapLocator(string featureDirectory) : this(featureDirectory, BuiltInMapAssets.SurfaceMap)
    {
    }

    public MapLocator(string cacheDirectory, MapAsset resource)
        : this(Path.Combine(cacheDirectory, resource.KeypointsPath), Path.Combine(cacheDirectory, resource.DescriptorsPath),
            new Size(resource.Width, resource.Height))
    {
    }

    internal static int KeypointCount(string keypointPath)
    {
        var length = new FileInfo(keypointPath).Length;
        if (length % 28 != 0 || length / 28 is < 30 or > 2_000_000)
            throw new InvalidDataException("地图关键点文件格式不正确。");
        return (int)(length / 28);
    }

    private MapLocator(string keypointPath, string descriptorsPath, Size atlasSize)
    {
        var count = KeypointCount(keypointPath);
        _size = atlasSize;
        _cells = CreateCells();
        _points = new KeyPoint[count];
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
        _descriptors = ReadDescriptors(descriptorsPath);
        try
        {
            if (_descriptors.Rows != count || _descriptors.Cols != 128) throw new InvalidDataException("地图关键点与描述子数量不一致。");
            // 磁盘本来就是逐字节的 SIFT。超大场景给更多叶节点预算，保留低纹理区域的候选。
            _compact = new MapFeatureIndex(_descriptors, count <= ExactSearchLimit ? 0 : count >= 32768 ? 16 : 8);
        }
        catch { Dispose(); throw; }
    }

    public MapLocator(Mat atlas)
    {
        if (atlas.Empty() || atlas.Width > 8192 || atlas.Height > 8192)
            throw new ArgumentException("底图应为非空且边长不超过 8192 像素的单个地表区域。");
        using var features = SIFT.Create(18000);
        _descriptors = new();
        _size = atlas.Size();
        _cells = CreateCells();
        try
        {
            using var gray = Gray(atlas);
            features.DetectAndCompute(gray, null, out _points, _descriptors);
            if (_points.Length < 30) throw new ArgumentException("底图缺少可识别的地形纹理。");
        }
        catch { Dispose(); throw; }
    }

    /// <summary>已定位后的邻域索引，减少相似地形在全地图中的竞争；坐标仍来自绝对底图。</summary>
    public MapLocator? CreateLocal(MapLocation location)
    {
        var p = location.Position;
        var radius = Math.Max(300, Math.Sqrt(location.A * location.A + location.B * location.B) * Math.Max(location.Width, location.Height));
        return CreateLocal(p, radius);
    }

    internal MapLocator? CreateLocal(MapPoint center, double radius)
    {
        var cells = _cells.Value;
        var indices = new List<int>();
        var left = Math.Max(0, (int)(center.X - radius) / CellSide);
        var top = Math.Max(0, (int)(center.Y - radius) / CellSide);
        var right = Math.Min((_size.Width - 1) / CellSide, (int)(center.X + radius) / CellSide);
        var bottom = Math.Min((_size.Height - 1) / CellSide, (int)(center.Y + radius) / CellSide);
        for (var y = top; y <= bottom; y++)
            for (var x = left; x <= right; x++)
            {
                if (!cells.TryGetValue((x, y), out var rows)) continue;
                foreach (var row in rows)
                {
                    var pt = _points[row].Pt;
                    if (Math.Abs(pt.X - center.X) < radius && Math.Abs(pt.Y - center.Y) < radius)
                        indices.Add(row);
                }
            }
        if (indices.Count < 30) return null;
        // 保持原描述子行序，等距近邻的顺序与旧资源一致。
        indices.Sort();
        return new MapLocator(this, indices.ToArray());
    }

    private MapLocator(MapLocator source, int[] indices)
    {
        _isNeighborhood = true;
        _cells = CreateCells();
        _size = source._size; _points = indices.Select(i => source._points[i]).ToArray();
        _descriptors = source.CopySubset(indices);
        try
        {
            if (_descriptors.Type() != MatType.CV_32FC1) _descriptors.ConvertTo(_descriptors, MatType.CV_32FC1);
            _indexedMatcher = BuildIndex(_descriptors, 96);
        }
        catch { Dispose(); throw; }
    }

    public MapLocation? Locate(Mat minimap, bool requirePlayerArrow = false, MapPoint? playerPixel = null)
        => Locate(minimap, out _, requirePlayerArrow, playerPixel);

    public MapLocation? Locate(Mat minimap, out MapMatchDiagnostics diagnostics,
        bool requirePlayerArrow = false, MapPoint? playerPixel = null)
    {
        return LocateCropped(minimap, null, this, out _, out diagnostics, requirePlayerArrow, playerPixel);
    }

    internal static bool CanEnlarge(Size size) => MinimapDetector.IsTinyCrop(size)
        || Math.Min(size.Width, size.Height) is >= 64 and <= 160
        && Math.Max(size.Width, size.Height) <= 256;

    // 地表底图常见一像素小地图对应五个底图像素。视频再缩到四成时约为 12.5，
    // 仅给极小选区留出这部分尺度范围，独立地标数量和投影误差要求保持不变。
    private static int MaximumAtlasScale(Size size) => MinimapDetector.IsTinyCrop(size) ? 15 : 12;

    internal static MapLocation? LocateCropped(Mat image, MapLocator? local, MapLocator? global,
        out MapMatchDiagnostics localTiming, out MapMatchDiagnostics globalTiming, bool requirePlayerArrow = false,
        MapPoint? playerPixel = null, bool retrySmall = false, MapLocation? trackedPose = null)
    {
        localTiming = globalTiming = default;
        if (image.Empty() || local == null && global == null) return null;
        var nativeSize = Math.Min(image.Width, image.Height) >= 96;
        // 已跟住位移的小选区也要用当前地标定期重建参考，避免在原尺寸门槛处直接退出。
        var canEnlarge = (retrySmall || !nativeSize && trackedPose != null) && CanEnlarge(image.Size());
        if (!nativeSize && !canEnlarge)
        {
            if (global != null) globalTiming = globalTiming with { FailureStage = "region" };
            else localTiming = localTiming with { FailureStage = "region" };
            return null;
        }
        if (requirePlayerArrow)
        {
            var center = playerPixel ?? new MapPoint(image.Width / 2d, image.Height / 2d);
            if (DetectArrow(image, center, canEnlarge)?.PixelCenter is not { } detected)
            {
                if (global != null) globalTiming = globalTiming with { FailureStage = "arrow" };
                else localTiming = localTiming with { FailureStage = "arrow" };
                return null;
            }
            playerPixel ??= detected;
        }

        if (nativeSize)
        {
            var location = MatchCrop(image, playerPixel, local, global, out localTiming, out globalTiming, 1, trackedPose);
            if (location != null || !canEnlarge) return location;
        }
        var enlarged = MatchCrop(image, playerPixel, local, global, out var enlargedLocal, out var enlargedGlobal,
            MinimapDetector.IsTinyCrop(image.Size()) ? 3 : 2, trackedPose);
        localTiming = Add(localTiming, enlargedLocal);
        globalTiming = Add(globalTiming, enlargedGlobal);
        return enlarged;
    }

    internal static ArrowDetection? DetectArrow(Mat image, MapPoint anchor, bool retrySmall)
    {
        var detected = ArrowDetector.DetectNear(image, anchor);
        var side = Math.Min(image.Width, image.Height);
        if (detected is { Score: >= .65 } || !retrySmall || side < 64 || Math.Max(image.Width, image.Height) > 256)
            return detected;

        // JPEG 在青色箭身与白色标点相接处可能丢掉轮廓。只复核同一小选区及其箭心附近。
        using var enlarged = new Mat();
        Cv2.Resize(image, enlarged, new(image.Width * 2, image.Height * 2), interpolation: InterpolationFlags.Cubic);
        var arrow = ArrowDetector.DetectNear(enlarged, new(anchor.X * 2, anchor.Y * 2));
        if (arrow is not { Score: >= .65, PixelCenter: { } large }) return detected;

        var center = new MapPoint(large.X / 2, large.Y / 2);
        static bool Near(MapPoint a, MapPoint b, double tolerance)
        {
            var dx = a.X - b.X;
            var dy = a.Y - b.Y;
            return dx * dx + dy * dy <= tolerance * tolerance;
        }
        if (!Near(anchor, center, 3)) return detected;
        if (detected?.PixelCenter is { } nativeCenter
            && (!Near(nativeCenter, center, side * .035) || Math.Abs((arrow.Angle - detected.Angle + 540) % 360 - 180) > 25))
            return detected;

        // 箭心越偏离已知位置，越需要所有原始颜色阈值独立证实轮廓。
        var requiredVotes = Near(anchor, center, 1.2) ? 2 : 3;
        return ArrowDetector.HasNativeRearNotch(image, center, arrow.Angle, requiredVotes)
            ? arrow with { PixelCenter = center } : detected;
    }

    private static MapLocation? MatchCrop(Mat image, MapPoint? player, MapLocator? local, MapLocator? global,
        out MapMatchDiagnostics localTiming, out MapMatchDiagnostics globalTiming, int scale, MapLocation? trackedPose = null)
    {
        var started = Stopwatch.GetTimestamp();
        using var query = new Query(image, player, scale, prepareBoth: trackedPose != null);
        var extractionMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        localTiming = globalTiming = default;
        if (local != null)
        {
            var hit = local.Locate(query, out localTiming, trackedPose);
            localTiming = localTiming with { MatchMs = localTiming.MatchMs + extractionMs, UsedEnlargement = scale > 1 };
            if (hit is { } found) return found.Location;
        }
        if (global == null) return null;
        var result = global.Locate(query, out globalTiming);
        globalTiming = globalTiming with
        {
            MatchMs = globalTiming.MatchMs + (local == null ? extractionMs : 0),
            UsedEnlargement = scale > 1
        };
        return result?.Location;
    }

    internal static MapMatchDiagnostics Add(MapMatchDiagnostics first, MapMatchDiagnostics second) =>
        new(first.MatchMs + second.MatchMs, first.LockWaitMs + second.LockWaitMs)
        {
            FailureStage = second.FailureStage ?? first.FailureStage,
            UsedEnlargement = first.UsedEnlargement || second.UsedEnlargement,
            VerifiedMotion = first.VerifiedMotion || second.VerifiedMotion
        };

    internal GeometricMatch? Locate(Query query, out MapMatchDiagnostics diagnostics, MapLocation? trackedPose = null)
    {
        var started = Stopwatch.GetTimestamp();
        double lockWaitMs = 0;
        var verifiedMotion = false;
        try
        {
            var neighborCount = query.RecoverTerrain && Math.Min(query.Size.Width, query.Size.Height) <= 165 ? 4 : 2;
            var rawNeighbors = MatchDescriptors(query.Raw, ref lockWaitMs, neighborCount, refine: query.RefineNeighbors);
            var result = MatchTerrain(rawNeighbors, query.RawPoints, query.Size, query.PlayerPixel, out var seed);
            if (result != null) return result;

            var maskedNeighbors = query.PrepareMasked() ? MatchMasked(query, rawNeighbors, ref lockWaitMs) : [];
            result = MatchTerrain(maskedNeighbors, query.MaskedPoints, query.Size, query.PlayerPixel, out var maskedSeed);
            if (result != null) return result;
            if (maskedSeed != null && (seed == null || maskedSeed.Count > seed.Count)) seed = maskedSeed;
            if (seed != null && query.DenseIcons && !_isNeighborhood)
            {
                // 邻域还须找到分布在不同网格的新地形点。
                using var nearby = CreateLocal(seed.Location);
                if (nearby != null)
                {
                    var localRaw = nearby.MatchDescriptors(query.Raw, ref lockWaitMs);
                    result = nearby.MatchTerrain(localRaw, query.RawPoints, query.Size, query.PlayerPixel, out _, seed);
                    if (result != null) return result;
                    var localMasked = nearby.MatchDescriptors(query.Masked, ref lockWaitMs);
                    result = nearby.MatchTerrain(localMasked, query.MaskedPoints, query.Size, query.PlayerPixel, out _, seed);
                    if (result != null) return result;
                }
            }

            // 小图的近邻描述子容易混淆。已确认的地形位移只给出待查范围，
            // 不作为内点。至少十个本帧地标重新拟合，并核对箭心、比例和旋转。
            if (_isNeighborhood && trackedPose != null && VerifyProjectedTerrain(query, trackedPose, []) is { } fix)
            {
                var scale = Math.Sqrt(trackedPose.A * trackedPose.A + trackedPose.B * trackedPose.B);
                var difference = Math.Sqrt(Math.Pow(trackedPose.A - fix.Location.A, 2) + Math.Pow(trackedPose.B - fix.Location.B, 2));
                if (difference <= scale * .04 && DistanceInImage(trackedPose, fix.Location) <= 3)
                {
                    verifiedMotion = true;
                    return fix;
                }
            }
            // 宽松描述子只补查严格原图和遮罩均不能确认的底图。
            return query.RecoverTerrain && !_isNeighborhood
                ? MatchTerrain(rawNeighbors, query.RawPoints, query.Size, query.PlayerPixel, out _, weak: true)
                    ?? MatchTerrain(maskedNeighbors, query.MaskedPoints, query.Size, query.PlayerPixel, out _, weak: true)
                    ?? RecoverOriented(rawNeighbors, query.RawPoints, query, maskedNeighbors)
                : null;
        }
        finally
        {
            diagnostics = new(Stopwatch.GetElapsedTime(started).TotalMilliseconds - lockWaitMs, lockWaitMs)
                { VerifiedMotion = verifiedMotion };
        }
    }

    private readonly record struct Landmark(Point2f Image, Point2f Atlas, double Scale, double Angle, float Distance);

    // 低清地形的两个近邻有时几乎等距。用 SIFT 的局部方向与尺度提出位置，
    // 再以不同网格中的地标逐一复核，所有误差换算回原始小地图像素。
    private GeometricMatch? RecoverOriented(MapMatchRow[] neighbors, KeyPoint[] points, Query query, MapMatchRow[] masked)
    {
        var landmarks = new List<Landmark>();
        var maximumScale = MaximumAtlasScale(query.Size);
        void Collect(MapMatchRow[] rows, KeyPoint[] keys, bool extra)
        {
            for (var i = 0; i < rows.Length; i++)
            {
                if (extra && query.ReusedRows.Length == rows.Length && query.ReusedRows[i] >= 0) continue;
                foreach (var m in rows[i].Matches)
                {
                    if (m.Distance > 295) continue;
                    var q = keys[rows[i].QueryIdx]; var p = _points[m.TrainIdx];
                    var scale = p.Size / q.Size;
                    var degrees = (p.Angle - q.Angle + 540) % 360 - 180;
                    if (scale < .2f || scale > maximumScale || Math.Abs(degrees) > 24) continue;
                    landmarks.Add(new(q.Pt, p.Pt, scale, degrees * Math.PI / 180, m.Distance));
                }
            }
        }
        Collect(neighbors, points, false);
        // 先保留原图的有序地标，避免遮罩产生的新角点挤出原来的解。
        if (landmarks.Count >= 8 && FitOriented(landmarks, query) is { } native) return native;
        var rawCount = landmarks.Count;
        Collect(masked, query.MaskedPoints, true);
        return landmarks.Count > rawCount ? FitOriented(landmarks, query, expand: query.ColorDetail) : null;
    }

    private GeometricMatch? FitOriented(List<Landmark> landmarks, Query query, bool expand = false)
    {
        if (landmarks.Count < 8) return null;
        var ordered = landmarks.OrderBy(p => p.Distance).Take(expand ? 320 : 160).ToArray();
        var anchor = query.PlayerPixel ?? new(query.Size.Width / 2d, query.Size.Height / 2d);
        var radius = Math.Min(query.Size.Width, query.Size.Height) / 2d;
        var solutions = new List<(MapLocation Pose, int Support)>();
        void Consider(MapLocation pose, int count)
        {
            var same = solutions.FindIndex(s => DistanceInImage(s.Pose, pose) <= 6);
            if (same < 0) solutions.Add((pose, count));
            else if (count > solutions[same].Support) solutions[same] = (pose, count);
        }
        // 一次查询可以测试上千个变换。先用栈上行号筛掉支持不足的模型，再精修少量通过者。
        Span<(int Index, bool Tight)> matches = stackalloc (int, bool)[ordered.Length];
        var proposed = expand ? new List<MapLocation>() : null;
        var support = new List<Landmark>();
        var cells = new HashSet<(int, int)>();
        var seenImage = new HashSet<Point2f>(); var seenAtlas = new HashSet<Point2f>();
        // 每个地标先给出北向尺度，再由一个分离的地标确定精确相似变换。
        for (var i = 0; i < Math.Min(expand ? 128 : 36, ordered.Length); i++)
        {
            var first = ordered[i];
            for (var j = i + 1; j < ordered.Length; j++)
            {
                var next = ordered[j];
                var dx = next.Image.X - first.Image.X; var dy = next.Image.Y - first.Image.Y;
                var len = dx * dx + dy * dy;
                if (len < radius * radius * .12) continue;
                var tx = next.Atlas.X - first.Atlas.X; var ty = next.Atlas.Y - first.Atlas.Y;
                var a = (double)(tx * dx + ty * dy) / len; var b = (double)(ty * dx - tx * dy) / len;
                if (a <= 0 || Math.Abs(b) > a * .20) continue;
                var scale = Math.Sqrt(a * a + b * b);
                if (scale < first.Scale * .72 || scale > first.Scale * 1.4
                    || scale < next.Scale * .72 || scale > next.Scale * 1.4) continue;
                var angle = Math.Atan2(b, a);
                if (Math.Abs(first.Angle - angle) > .25 || Math.Abs(next.Angle - angle) > .25) continue;
                var ox = first.Atlas.X - a * first.Image.X + b * first.Image.Y;
                var oy = first.Atlas.Y - b * first.Image.X - a * first.Image.Y;
                if (solutions.Count > 0)
                {
                    var predicted = new MapLocation(a, b, ox, oy, query.Size.Width, query.Size.Height, 0) { PlayerPixel = anchor };
                    if (solutions.Any(s => s.Support >= 12 && DistanceInImage(s.Pose, predicted) < 2)) continue;
                }
                var count = 0;
                var scale2 = scale * scale;
                for (var k = 0; k < ordered.Length; k++)
                {
                    var p = ordered[k];
                    var ex = a * p.Image.X - b * p.Image.Y + ox - p.Atlas.X;
                    var ey = b * p.Image.X + a * p.Image.Y + oy - p.Atlas.Y;
                    var squared = ex * ex + ey * ey;
                    if (squared > 6.25 * scale2 || scale < p.Scale * .72 || scale > p.Scale * 1.4) continue;
                    matches[count++] = (k, squared <= 2.25 * scale2);
                }
                if (count < (expand ? 4 : 8)) continue;
                support.Clear(); cells.Clear(); seenImage.Clear(); seenAtlas.Clear();
                var tight = 0;
                foreach (var match in matches[..count])
                {
                    var p = ordered[match.Index];
                    if (seenImage.Contains(p.Image) || seenAtlas.Contains(p.Atlas)) continue;
                    seenImage.Add(p.Image); seenAtlas.Add(p.Atlas);
                    support.Add(p);
                    cells.Add(((int)(p.Image.X * 6 / query.Size.Width), (int)(p.Image.Y * 6 / query.Size.Height)));
                    if (match.Tight) tight++;
                }
                if (support.Count < 8 || tight < 6 || cells.Count < 4 || !SeparatedLandmarks(support, radius))
                {
                    if (proposed is not { Count: < 3 } || support.Count < 4 || tight < 3 || cells.Count < 3
                        || Math.Abs(angle) > .07 || len < radius * radius * .36) continue;
                    // 重复建筑或地图外圈的一段墙体不足以推断玩家位置，近处也必须有独立地标。
                    if (!support.Any(p => p.Distance < 270 && NearPlayer(p, anchor, radius))) continue;
                    var seed = new MapLocation(a, b, ox, oy, query.Size.Width, query.Size.Height, 0) { PlayerPixel = anchor };
                    if (proposed.Any(p => DistanceInImage(p, seed) < 6)) continue;
                    proposed.Add(seed);
                    if (VerifyProjectedTerrain(query, seed, support) is { } extra)
                        Consider(extra.Location, extra.Inliers);
                    continue;
                }
                var x = support.Average(p => (double)p.Image.X); var y = support.Average(p => (double)p.Image.Y);
                double xx = 0, xy = 0, yy = 0, sx = 0, sy = 0;
                var mx = support.Average(p => (double)p.Atlas.X); var my = support.Average(p => (double)p.Atlas.Y);
                foreach (var p in support)
                {
                    var u = p.Image.X - x; var v = p.Image.Y - y;
                    xx += u * u; xy += u * v; yy += v * v;
                    sx += u * (p.Atlas.X - mx) + v * (p.Atlas.Y - my);
                    sy += u * (p.Atlas.Y - my) - v * (p.Atlas.X - mx);
                }
                var minor = ((xx + yy) - Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy)) / (2 * support.Count);
                if (minor < Math.Pow(radius * .09, 2)) continue;
                a = sx / (xx + yy); b = sy / (xx + yy);
                var pose = new MapLocation(a, b, mx - a * x + b * y, my - b * x - a * y,
                    query.Size.Width, query.Size.Height, (double)tight / support.Count) { PlayerPixel = anchor };
                if (pose.Position.X < 0 || pose.Position.Y < 0 || pose.Position.X >= _size.Width || pose.Position.Y >= _size.Height) continue;
                Consider(pose, support.Count);
            }
        }
        var ranked = solutions.OrderByDescending(s => s.Support).Take(2).ToArray();
        if (ranked.Length == 0 || ranked.Length > 1 && ranked[1].Support >= ranked[0].Support * .75) return null;
        return new(ranked[0].Pose, ranked[0].Support, true);
    }

    // 斜线经过插值会出现一串相似的台阶。同一小片的锯齿即使描述子、方向不同，
    // 也不能代替分散的地标。先检查分布，再用原始像素精修几何。
    private static bool SeparatedLandmarks(List<Landmark> support, double radius)
    {
        Span<Point2f> distinct = stackalloc Point2f[6];
        var gap = Math.Max(3, radius * .11);
        var count = 0;
        foreach (var p in support)
        {
            var near = false;
            foreach (var q in distinct[..count])
            {
                var x = p.Image.X - q.X;
                var y = p.Image.Y - q.Y;
                if (x * x + y * y < gap * gap) { near = true; break; }
            }
            if (near) continue;
            distinct[count++] = p.Image;
            if (count == distinct.Length) return true;
        }
        return false;
    }

    private static bool NearPlayer(Landmark point, MapPoint center, double radius)
    {
        var x = point.Image.X - center.X;
        var y = point.Image.Y - center.Y;
        return x * x + y * y <= .36 * radius * radius;
    }

    // 四个分散的锚点只提出一个小范围，不能直接输出。依照投影在原底图逐点检验
    // 额外的描述子，再用全部独立地标重新拟合。第二次拟合不再扩展假设。
    private GeometricMatch? VerifyProjectedTerrain(Query query, MapLocation seed, List<Landmark> anchors)
    {
        var scale = Math.Sqrt(seed.A * seed.A + seed.B * seed.B);
        var radius = 3.25 * scale;
        var cells = _cells.Value;
        var landmarks = new List<Landmark>(anchors);
        void AddNearby(KeyPoint[] points, Mat descriptors)
        {
            if (points.Length == 0 || descriptors.Empty()) return;
            var src = descriptors.AsRows<float>();
            var packed = _descriptors.Type() == MatType.CV_8UC1;
            var compact = packed ? _descriptors.AsRows<byte>() : default;
            var dst = packed ? default : _descriptors.AsRows<float>();
            for (var i = 0; i < points.Length; i++)
            {
                var q = points[i];
                var at = seed.ToAtlas(new(q.Pt.X, q.Pt.Y));
                for (var y = (int)(at.Y - radius) / CellSide; y <= (int)(at.Y + radius) / CellSide; y++)
                for (var x = (int)(at.X - radius) / CellSide; x <= (int)(at.X + radius) / CellSide; x++)
                {
                    if (!cells.TryGetValue((x, y), out var rows)) continue;
                    foreach (var j in rows)
                    {
                        var p = _points[j];
                        var dx = p.Pt.X - at.X; var dy = p.Pt.Y - at.Y;
                        if (dx * dx + dy * dy > radius * radius) continue;
                        var ratio = p.Size / q.Size;
                        var degrees = (p.Angle - q.Angle + 540) % 360 - 180;
                        if (Math.Abs(degrees) > 24 || scale < ratio * .72 || scale > ratio * 1.4) continue;
                        var left = src[i];
                        var squared = 0f;
                        var values = packed ? default : dst[j];
                        var bytes = packed ? compact[j] : default;
                        for (var k = 0; k < left.Length; k++)
                        {
                            var d = left[k] - (packed ? bytes[k] : values[k]);
                            squared += d * d;
                        }
                        if (squared <= 335 * 335)
                            landmarks.Add(new(q.Pt, p.Pt, ratio, degrees * Math.PI / 180, MathF.Sqrt(squared)));
                    }
                }
            }
        }
        AddNearby(query.RawPoints, query.Raw);
        AddNearby(query.MaskedPoints, query.Masked);
        if (FitOriented(landmarks, query) is not { } match || match.Inliers < Math.Max(10, anchors.Count + 4)
            || DistanceInImage(seed, match.Location) > 4) return null;
        var center = seed.PlayerPixel ?? new MapPoint(seed.Width / 2d, seed.Height / 2d);
        var extent = Math.Min(seed.Width, seed.Height) / 2d;
        var close = landmarks.Where(p => NearPlayer(p, center, extent) && p.Distance < 320)
            .Where(p =>
            {
                var q = match.Location.ToMinimap(new(p.Atlas.X, p.Atlas.Y));
                var x = q.X - p.Image.X; var y = q.Y - p.Image.Y;
                return x * x + y * y < 6.25;
            }).DistinctBy(p => p.Atlas).DistinctBy(p => p.Image);
        if (close.Take(3).Count() < 3) return null;
        return match;
    }

    internal static double DistanceInImage(MapLocation first, MapLocation second)
    {
        var pixel = first.ToMinimap(second.Position);
        var anchor = first.PlayerPixel ?? new(first.Width / 2d, first.Height / 2d);
        return Math.Sqrt(Math.Pow(pixel.X - anchor.X, 2) + Math.Pow(pixel.Y - anchor.Y, 2));
    }

    internal bool SupportsCurrentTerrain(Mat crop, MapLocation pose)
    {
        using var query = new Query(crop, pose.PlayerPixel);
        double waiting = 0;
        var neighbors = MatchDescriptors(query.Raw, ref waiting);
        var atlas = new HashSet<Point2f>();
        var source = new HashSet<Point2f>();
        var cells = new HashSet<(int, int)>();
        foreach (var row in neighbors)
            foreach (var m in row.Matches)
            {
                if (m.Distance > 290) continue;
                var q = query.RawPoints[row.QueryIdx].Pt; var p = _points[m.TrainIdx].Pt;
                var projected = pose.ToMinimap(new(p.X, p.Y));
                if (Math.Pow(q.X - projected.X, 2) + Math.Pow(q.Y - projected.Y, 2) > 6.25
                    || atlas.Contains(p) || source.Contains(q)) continue;
                atlas.Add(p); source.Add(q); cells.Add(Cell(q, pose));
                break;
            }
        return source.Count >= 6 && cells.Count >= 3;
    }

    internal sealed class Query : IDisposable
    {
        private readonly Mat _image;
        private readonly Mat _gray;
        private Mat? _icons;
        private readonly double _scale;
        private readonly MapPoint? _scaledPlayer;
        private readonly SIFT _sift;
        private bool _preparedMasked, _hasMask;
        public readonly Mat Raw = new(), Masked = new();
        public KeyPoint[] RawPoints { get; }
        public KeyPoint[] MaskedPoints { get; private set; } = [];
        public int[] ReusedRows { get; private set; } = [];
        public int[] NewRows { get; private set; } = [];
        public Mat NewDescriptors { get; } = new();
        public MapPoint? PlayerPixel { get; }
        public Size Size { get; }
        public bool RecoverTerrain { get; }
        public bool DenseIcons { get; private set; }
        public bool ColorDetail { get; }
        public bool RefineNeighbors { get; }

        public Query(Mat image, MapPoint? playerPixel, int scale = 1, bool enhanceContrast = false,
            bool recoverTerrain = false, bool prepareBoth = false, bool fineDetail = false, bool useChroma = false)
        {
            _image = image; Size = image.Size(); PlayerPixel = playerPixel;
            RecoverTerrain = recoverTerrain || scale != 1;
            // 放大后相似墙角会产生更多近邻。仅在保留足够原图细节的二倍补查中加深检索。
            // 极小图的插值不能补回纹理，维持原预算。原图与遮罩必须使用同样的精度。
            RefineNeighbors = scale == 2 && Math.Min(Size.Width, Size.Height) >= 112;
            ColorDetail = enhanceContrast && scale >= 1 && image.Channels() == 3;
            useChroma &= ColorDetail;
            // 只取一次固定宽度，避免在多种放大倍率上重复提取同一片轮廓。
            _scale = useChroma ? (Size.Width < 96 ? 196d : 256d) / Size.Width : scale < 0 ? 1d / -scale : scale;
            _scaledPlayer = playerPixel is { } player ? new MapPoint(player.X * _scale, player.Y * _scale) : null;
            _gray = useChroma ? Chroma(image) : Gray(image);
            _sift = SIFT.Create(2000, contrastThreshold: useChroma ? .02 : scale != 1 || fineDetail ? .025 : .04);
            try
            {
                if (_scale != 1)
                    Cv2.Resize(_gray, _gray, new((int)Math.Round(image.Width * _scale), (int)Math.Round(image.Height * _scale)),
                        interpolation: scale < 0 ? InterpolationFlags.Area : EnlargementFilter);
                if (enhanceContrast && !useChroma)
                {
                    using var contrast = Cv2.CreateCLAHE(2, new(8, 8));
                    contrast.Apply(_gray, _gray);
                }
                if (prepareBoth && !ColorDetail && TryExtractShared(out var points)) RawPoints = points;
                else RawPoints = NativePoints(Extract(_sift, _gray, _scaledPlayer, null, Raw));
            }
            catch { Dispose(); throw; }
        }

        private InterpolationFlags EnlargementFilter =>
            Size.Width < 112 ? InterpolationFlags.Lanczos4 : InterpolationFlags.Linear;

        // 外沿被补齐的图像中，圆框和方位字容易和圆形建筑形成假匹配。
        private double OuterRatio(bool masked) => MinimapDetector.IsTinyCrop(Size) ? .76 : masked ? .94 : .88;

        private KeyPoint[] Extract(SIFT sift, Mat gray, MapPoint? playerPixel, Mat? icons, Mat descriptors)
        {
            using var mask = QueryMask(gray, playerPixel, OuterRatio(icons != null));
            if (icons != null) mask.SetTo(Scalar.Black, icons);
            sift.DetectAndCompute(gray, mask, out var points, descriptors);
            return points;
        }

        // 稀疏图标不会改写灰度。SIFT 的两张圆形掩码只筛选关键点，可共用一次描述子提取。
        private bool TryExtractShared(out KeyPoint[] rawPoints)
        {
            rawPoints = [];
            if (_image.Channels() != 3) return false;
            var icons = _icons ??= MapIconMask.Create(_image);
            var fraction = Cv2.CountNonZero(icons) / (double)_image.Total();
            if (fraction < .003) { _preparedMasked = true; return false; }
            if (fraction >= .05) return false;
            if (_scale != 1) Cv2.Resize(icons, icons, _gray.Size(), interpolation: InterpolationFlags.Nearest);

            using var descriptors = new Mat();
            using var bounds = QueryMask(_gray, _scaledPlayer, OuterRatio(true));
            _sift.DetectAndCompute(_gray, bounds, out var all, descriptors);
            using var inner = QueryMask(_gray, _scaledPlayer, OuterRatio(false));
            var rawRows = new List<int>();
            var maskedRows = new List<int>();
            var shared = new List<int>();
            var fresh = new List<int>();
            var boundsSize = inner.Size();
            var innerRows = inner.AsRows<byte>();
            var iconRows = icons.AsRows<byte>();
            for (var i = 0; i < all.Length; i++)
            {
                var x = (int)(all[i].Pt.X + .5f);
                var y = (int)(all[i].Pt.Y + .5f);
                if ((uint)x >= boundsSize.Width || (uint)y >= boundsSize.Height) continue;
                var raw = innerRows[y][x] != 0;
                if (raw) rawRows.Add(i);
                if (iconRows[y][x] != 0) continue;
                if (!raw) fresh.Add(maskedRows.Count);
                maskedRows.Add(i);
                shared.Add(raw ? rawRows.Count - 1 : -1);
            }

            CopyRows(descriptors, rawRows, Raw);
            CopyRows(descriptors, maskedRows, Masked);
            CopyRows(Masked, fresh, NewDescriptors);
            rawPoints = NativePoints(rawRows.Select(i => all[i]).ToArray());
            MaskedPoints = NativePoints(maskedRows.Select(i => all[i]).ToArray());
            ReusedRows = shared.ToArray();
            NewRows = fresh.ToArray();
            _preparedMasked = _hasMask = true;
            return true;
        }

        private static void CopyRows(Mat source, List<int> indices, Mat target)
        {
            if (indices.Count == 0) return;
            target.Create(indices.Count, source.Cols, source.Type());
            var inputs = source.AsRows<float>(); var outputs = target.AsRows<float>();
            for (var i = 0; i < indices.Count; i++) inputs[indices[i]].CopyTo(outputs[i]);
        }

        public bool PrepareMasked()
        {
            if (_preparedMasked) return _hasMask;
            _preparedMasked = true;
            if (_image.Channels() != 3) return false;
            var icons = _icons ??= MapIconMask.Create(_image);
            var fraction = Cv2.CountNonZero(icons) / (double)_image.Total();
            if (fraction < .003 && !ColorDetail) return false;
            DenseIcons = fraction >= .05;
            if (_scale != 1) Cv2.Resize(icons, icons, _gray.Size(), interpolation: InterpolationFlags.Nearest);
            if (ColorDetail)
            {
                using var adjusted = EnhanceColorDetail(_image);
                if (_scale != 1) Cv2.Resize(adjusted, adjusted, _gray.Size(), interpolation: EnlargementFilter);
                using var sift = SIFT.Create(2000, contrastThreshold: .02);
                MaskedPoints = NativePoints(Extract(sift, adjusted, _scaledPlayer, icons, Masked));
                return _hasMask = true;
            }
            if (DenseIcons) RemoveIconContrast(_gray, icons);
            MaskedPoints = NativePoints(Extract(_sift, _gray, _scaledPlayer, icons, Masked));
            if (Masked.Rows >= 12 && Raw.Rows >= 12)
            {
                var rawIndex = new Dictionary<(Point2f, float, float), int>();
                for (var i = 0; i < RawPoints.Length; i++)
                    rawIndex.TryAdd((RawPoints[i].Pt, RawPoints[i].Size, RawPoints[i].Angle), i);
                var shared = new int[Masked.Rows]; var fresh = new List<int>();
                var rawRows = Raw.AsRows<float>(); var maskedRows = Masked.AsRows<float>();
                for (var i = 0; i < shared.Length; i++)
                {
                    var p = MaskedPoints[i];
                    if (rawIndex.TryGetValue((p.Pt, p.Size, p.Angle), out var row) && rawRows[row].SequenceEqual(maskedRows[i]))
                        shared[i] = row;
                    else { shared[i] = -1; fresh.Add(i); }
                }
                if (fresh.Count < shared.Length)
                {
                    ReusedRows = shared; NewRows = fresh.ToArray();
                    if (fresh.Count > 0)
                    {
                        NewDescriptors.Create(fresh.Count, 128, MatType.CV_32FC1);
                        var output = NewDescriptors.AsRows<float>();
                        for (var i = 0; i < fresh.Count; i++) maskedRows[fresh[i]].CopyTo(output[i]);
                    }
                }
            }
            return _hasMask = true;
        }

        // 三个通道同时变亮时，最大值与最小值之差仍保留有色地形的边界。
        // 去图标的另一组描述子仍取自明暗图，两组共用原始坐标和地标去重。
        private static Mat Chroma(Mat image)
        {
            var result = new Mat(image.Size(), MatType.CV_8UC1);
            var input = image.AsRows<Vec3b>();
            var output = result.AsRows<byte>();
            var height = image.Height;
            for (var y = 0; y < height; y++)
            {
                var pixels = input[y]; var row = output[y];
                for (var x = 0; x < row.Length; x++)
                {
                    var pixel = pixels[x];
                    var high = Math.Max(pixel.Item0, Math.Max(pixel.Item1, pixel.Item2));
                    var low = Math.Min(pixel.Item0, Math.Min(pixel.Item1, pixel.Item2));
                    row[x] = (byte)(high - low);
                }
            }
            return result;
        }

        // 大幅攻略 HUD 的半透明浅色背景会淹没浅色地标。用局部最暗通道估计三通道
        // 共有的亮度，保留有色轮廓。只用于最后一次补查，不干预正常地形和箭头。
        private static Mat EnhanceColorDetail(Mat image)
        {
            using var dark = new Mat();
            using var channel = new Mat();
            Cv2.ExtractChannel(image, dark, 0);
            var rows = dark.AsRows<byte>();
            var height = image.Height;
            for (var i = 1; i < 3; i++)
            {
                Cv2.ExtractChannel(image, channel, i);
                var input = channel.AsRows<byte>();
                for (var y = 0; y < height; y++)
                {
                    var row = rows[y]; var other = input[y];
                    for (var x = 0; x < row.Length; x++) row[x] = Math.Min(row[x], other[x]);
                }
            }
            var window = Math.Clamp(image.Width / 36 | 1, 5, 23);
            Cv2.Blur(dark, dark, new(window, window));
            var adjusted = Gray(image);
            var gray = adjusted.AsRows<byte>();
            rows = dark.AsRows<byte>();
            for (var y = 0; y < height; y++)
            {
                var row = gray[y]; var veil = rows[y];
                for (var x = 0; x < row.Length; x++)
                    row[x] = (byte)Math.Clamp((int)Math.Round(row[x] + .65 * (125 - veil[x])), 0, 255);
            }
            return adjusted;
        }

        private KeyPoint[] NativePoints(KeyPoint[] points)
        {
            if (_scale == 1) return points;
            // 缩放按像素中心对齐。三倍取点时直接除以三会偏移 1/3 像素，
            // 在极小图上足以让细通道与底图错开。普通尺寸保留原有坐标约定。
            var shift = MinimapDetector.IsTinyCrop(Size) ? .5 / _scale - .5 : 0;
            for (var i = 0; i < points.Length; i++)
            {
                var p = points[i];
                points[i] = new((float)(p.Pt.X / _scale + shift), (float)(p.Pt.Y / _scale + shift),
                    (float)(p.Size / _scale), p.Angle, p.Response, p.Octave, p.ClassId);
            }
            return points;
        }

        public void Dispose()
        {
            _sift.Dispose(); _gray.Dispose(); _icons?.Dispose(); Raw.Dispose(); Masked.Dispose(); NewDescriptors.Dispose();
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

    private static Mat QueryMask(Mat gray, MapPoint? playerPixel, double outer)
    {
        var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.Black);
        var center = playerPixel is { } player ? new Point((int)player.X, (int)player.Y) : new Point(gray.Width / 2, gray.Height / 2);
        var radius = Math.Min(gray.Width, gray.Height) / 2;
        Cv2.Circle(mask, center, (int)(radius * outer), Scalar.White, -1);
        Cv2.Circle(mask, center, (int)(radius * .17), Scalar.Black, -1);
        return mask;
    }

    private MapMatchRow[] MatchMasked(Query query, MapMatchRow[] raw, ref double wait)
    {
        if (raw.Length != query.Raw.Rows || query.ReusedRows.Length == 0)
            return MatchDescriptors(query.Masked, ref wait, query.ColorDetail ? 6 : 2, refine: query.RefineNeighbors);
        var result = new MapMatchRow[query.Masked.Rows];
        var fresh = query.NewRows;
        var extra = fresh.Length == 0 ? [] : MatchDescriptors(query.NewDescriptors, ref wait, minimum: 1, refine: query.RefineNeighbors);
        for (int i = 0, j = 0; i < result.Length; i++)
        {
            var original = query.ReusedRows[i];
            var row = original >= 0 ? raw[original] : extra[j++];
            result[i] = row with { QueryIdx = i };
        }
        return result;
    }

    private MapMatchRow[] MatchDescriptors(Mat descriptors, ref double lockWaitMs, int count = 2, int minimum = 12,
        bool refine = false)
    {
        if (descriptors.Rows < minimum) return [];
        DMatch[][] neighbors;
        if (_compact != null) return _compact.KnnMatch(descriptors, count, refine);
        if (_indexedMatcher == null)
        {
            using var matcher = new BFMatcher(NormTypes.L2);
            neighbors = matcher.KnnMatch(descriptors, _descriptors, count);
        }
        else
        {
            var waiting = Stopwatch.GetTimestamp();
            lock (_matchGate)
            {
                lockWaitMs += Stopwatch.GetElapsedTime(waiting).TotalMilliseconds;
                neighbors = _indexedMatcher.KnnMatch(descriptors, count);
            }
        }
        return MapMatchRow.FromNative(neighbors);
    }

    private GeometricMatch? MatchTerrain(MapMatchRow[] neighbors, KeyPoint[] points, Size size, MapPoint? playerPixel,
        out RecoverySeed? proposal, RecoverySeed? verify = null, bool weak = false)
        => FitTerrain(neighbors, points, size, playerPixel, _points, _size, _isNeighborhood, out proposal, out _, verify, weak);

    // 两张无底图的小地图之间只接受严格匹配，每个像素只能提供一次证据。
    internal static MapLocation? MatchViews(DMatch[][] neighbors, KeyPoint[] guide, KeyPoint[] game, Size size,
        MapPoint anchor, out MapLocation? shift)
        => FitTerrain(MapMatchRow.FromNative(neighbors), guide, size, anchor, game, size, true, out _, out shift, distinct: true) is
            { Inliers: >= 12, Location.Confidence: >= .72 } hit ? hit.Location : null;

    private static GeometricMatch? FitTerrain(MapMatchRow[] neighbors, KeyPoint[] points, Size size, MapPoint? playerPixel,
        KeyPoint[] target, Size targetSize, bool local, out RecoverySeed? proposal, out MapLocation? shift,
        RecoverySeed? verify = null,
        bool weak = false, bool distinct = false)
    {
        proposal = null;
        shift = null;
        if (neighbors.Length < 12) return null;
        var radius = Math.Min(size.Width, size.Height) / 2;
        var ratio = weak ? .84 : .70;
        // 无关楼层往往只有零星近邻。数量连去重前的下限都达不到时，省去排序、分区及拟合。
        var minimum = weak || local ? 12 : 8;
        var viable = 0;
        var strong = 0;
        foreach (var row in neighbors)
        {
            if (row.Length < 2 || row[0].Distance >= ratio * row[1].Distance) continue;
            viable++;
            if (weak && row[0].Distance < .70 * row[1].Distance) strong++;
            if (viable >= minimum && (!weak || strong >= 6)) break;
        }
        if (viable < minimum || weak && strong < 6) return null;
        var matches = neighbors.Where(row => row.Length >= 2 && row[0].Distance < ratio * row[1].Distance)
            .OrderBy(row => row[0].Distance)
            .DistinctBy(row => row[0].TrainIdx);
        if (weak || distinct)
        {
            // 同一个像素的 SIFT 多方向描述子只计作一个地形证据。
            matches = matches.DistinctBy(row => points[row.QueryIdx].Pt)
                .DistinctBy(row => target[row[0].TrainIdx].Pt);
        }
        var pairs = matches.GroupBy(row => ((int)(points[row.QueryIdx].Pt.X * 4 / size.Width),
                (int)(points[row.QueryIdx].Pt.Y * 4 / size.Height)))
            .SelectMany(group => group.Take(12))
            .Select(row => (Q: points[row.QueryIdx].Pt, T: target[row[0].TrainIdx].Pt,
                Strong: row[0].Distance < .70 * row[1].Distance)).ToArray();
        if (pairs.Length < minimum) return null;
        var anchors = weak ? Enumerable.Range(0, pairs.Length).Where(i => pairs[i].Strong).ToArray() : null;
        if (anchors is { Length: < 6 }) return null;

        // 两点求相似变换，以小地图像素误差做一致性检查，避免单应变换过度拟合。
        MapLocation? best = null;
        var bestInliers = new int[pairs.Length];
        var inliers = new int[pairs.Length];
        var bestCount = 0;
        var alternatives = weak ? new List<(MapPoint Position, int Count)>() : null;
        var random = new Random(431);
        var maxSlope = Math.Tan(Math.PI / 15);
        var maximumScale = MaximumAtlasScale(size);
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var i = anchors == null ? random.Next(pairs.Length) : anchors[random.Next(anchors.Length)];
            var j = anchors == null ? random.Next(pairs.Length) : anchors[random.Next(anchors.Length)];
            var dx = pairs[j].Q.X - pairs[i].Q.X; var dy = pairs[j].Q.Y - pairs[i].Q.Y;
            var norm = dx * dx + dy * dy;
            if (norm < radius * radius * .15) continue;
            var tx = pairs[j].T.X - pairs[i].T.X; var ty = pairs[j].T.Y - pairs[i].T.Y;
            var a = (dx * tx + dy * ty) / norm; var b = (dx * ty - dy * tx) / norm;
            if (a <= 0 || Math.Abs(b) > a * maxSlope) continue;
            var scale = Math.Sqrt(a * a + b * b);
            if (scale < .2 || scale > maximumScale) continue;
            double shiftX = pairs[i].T.X - a * pairs[i].Q.X + b * pairs[i].Q.Y;
            double shiftY = pairs[i].T.Y - b * pairs[i].Q.X - a * pairs[i].Q.Y;
            var squaredScale = (double)a * a + (double)b * b;
            var count = 0;
            var supportedAnchors = 0;
            for (var k = 0; k < pairs.Length; k++)
            {
                var x = pairs[k].T.X - shiftX;
                var y = pairs[k].T.Y - shiftY;
                var errorX = (a * x + b * y) / squaredScale - pairs[k].Q.X;
                var errorY = (a * y - b * x) / squaredScale - pairs[k].Q.Y;
                if (errorX * errorX + errorY * errorY > 9) continue;
                inliers[count++] = k;
                if (weak && pairs[k].Strong) supportedAnchors++;
            }
            if (weak)
            {
                if (count < 10 || supportedAnchors < 6 || supportedAnchors < anchors!.Length * .38) continue;
                var x = playerPixel?.X ?? size.Width / 2d;
                var y = playerPixel?.Y ?? size.Height / 2d;
                alternatives!.Add((new(a * x - b * y + shiftX, b * x + a * y + shiftY), count));
            }
            if (count <= bestCount) continue;
            best = new(a, b, shiftX, shiftY, size.Width, size.Height, 0) { PlayerPixel = playerPixel };
            bestCount = count;
            (inliers, bestInliers) = (bestInliers, inliers);
            if (bestCount == pairs.Length) break;
        }
        if (best == null || bestCount < (weak ? 12 : 8) || !weak && bestCount < pairs.Length * .55) return null;
        var selected = bestInliers.Take(bestCount).Select(i => pairs[i]).ToArray();
        var accepted = selected.Select(pair => (pair.Q, pair.T)).ToArray();
        if (weak)
        {
            // 压缩后的弱描述子须由足够多强匹配锚定，紧配准与覆盖面须同时成立。
            var anchor = playerPixel ?? new(size.Width / 2d, size.Height / 2d);
            if (alternatives!.Any(candidate =>
                {
                    var q = best.ToMinimap(candidate.Position);
                    var dx = q.X - anchor.X; var dy = q.Y - anchor.Y;
                    return candidate.Count >= bestCount * .75 && dx * dx + dy * dy > 100;
                })
                || accepted.Select(pair => Cell(pair.Q, best)).Distinct().Count() < 4
                || accepted.Count(pair =>
                {
                    var q = best.ToMinimap(new(pair.T.X, pair.T.Y));
                    var dx = q.X - pair.Q.X; var dy = q.Y - pair.Q.Y;
                    return dx * dx + dy * dy <= 2.25;
                }) < accepted.Length * .65) return null;
        }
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
            var coast = weak
                ? accepted.Length >= 18 && selected.Count(pair => pair.Strong) >= 8
                    && minor >= Math.Pow(radius * .055, 2) && major >= Math.Pow(radius * .20, 2)
                : accepted.Length >= 24 && accepted.Length >= pairs.Length * .85
                    && minor >= Math.Pow(radius * .08, 2) && major >= Math.Pow(radius * .25, 2);
            if (!coast)
            {
                if (!weak && !local && accepted.Length >= pairs.Length * .65 && spanX >= radius * .27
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
        if (distinct && Math.Abs(ra - 1) < .03 && Math.Abs(rb) < .015 && accepted.Length >= 12)
        {
            // 两张北向小地图归一化后比例常相同。图标遮挡时边缘少数地标可拉偏缩放，
            // 另用原内点的位移中位数检验纯平移。只作为整张地形再次核对的备选。
            var mx = accepted.Select(p => p.T.X - p.Q.X).Order().ElementAt(accepted.Length / 2);
            var my = accepted.Select(p => p.T.Y - p.Q.Y).Order().ElementAt(accepted.Length / 2);
            var tight = accepted.Where(p => Math.Pow(p.T.X - p.Q.X - mx, 2)
                + Math.Pow(p.T.Y - p.Q.Y - my, 2) <= 2.25).ToArray();
            if (tight.Length >= 12 && tight.Length >= .7 * accepted.Length
                && tight.Max(p => p.Q.X) - tight.Min(p => p.Q.X) >= radius * .7
                && tight.Max(p => p.Q.Y) - tight.Min(p => p.Q.Y) >= radius * .7)
                shift = result with { A = 1, B = 0, Tx = mx, Ty = my };
        }
        var position = result.Position;
        return position.X >= 0 && position.Y >= 0 && position.X < targetSize.Width && position.Y < targetSize.Height
            ? new(result, accepted.Length, weak) : null;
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

    internal static Mat Gray(Mat image)
    {
        if (image.Channels() == 1) return image.Clone();
        var gray = new Mat();
        Cv2.CvtColor(image, gray, image.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    internal static Mat ReadDescriptors(string path) => Cv2.ImRead(path, ImreadModes.Grayscale);

    internal static FlannBasedMatcher BuildIndex(Mat descriptors, int checks)
    {
        using var tree = new OpenCvSharp.Flann.KDTreeIndexParams(2);
        using var search = new OpenCvSharp.Flann.SearchParams(checks);
        var matcher = new FlannBasedMatcher(tree, search);
        try
        {
            matcher.Add([descriptors]); matcher.Train(); return matcher;
        }
        catch { matcher.Dispose(); throw; }
    }

    internal static int[] SelectSamples(KeyPoint[] points, int maximum) =>
        Enumerable.Range(0, points.Length)
            .GroupBy(i => ((int)points[i].Pt.X / 128, (int)points[i].Pt.Y / 128))
            .SelectMany(group => group.OrderByDescending(i => points[i].Response).Select((index, rank) => (index, rank)))
            .OrderBy(x => x.rank).ThenByDescending(x => points[x.index].Response)
            .Take(maximum).Select(x => x.index).ToArray();

    internal static Point2f[] ReadSearchPoints(string? sidecar, string pointsPath, int rows, Size size)
    {
        if (sidecar != null && File.Exists(sidecar) && new FileInfo(sidecar).Length == rows * 8L)
        {
            using var reader = new BinaryReader(File.OpenRead(sidecar));
            var points = new Point2f[rows];
            for (var i = 0; i < points.Length; i++) points[i] = new(reader.ReadSingle(), reader.ReadSingle());
            if (points.All(p => p.X >= 0 && p.Y >= 0 && p.X < size.Width && p.Y < size.Height)) return points;
        }
        // 旧版搜索描述子采用相同的网格轮选顺序，可直接由关键点恢复行号对应关系。
        using var records = new BinaryReader(File.OpenRead(pointsPath));
        var length = records.BaseStream.Length;
        if (length % 28 != 0 || length / 28 is < 30 or > 2000000 || rows > length / 28)
            throw new InvalidDataException("地图候选关键点格式无效。");
        var keys = new KeyPoint[(int)(length / 28)];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = new(records.ReadSingle(), records.ReadSingle(), records.ReadSingle(), records.ReadSingle(),
                records.ReadSingle(), records.ReadInt32(), records.ReadInt32());
        return SelectSamples(keys, rows).Select(i => keys[i].Pt).ToArray();
    }

    internal void WriteSearchDescriptors(string path, int maximum)
    {
        // 网格轮选，让大地图边缘的局部纹理也能参与候选筛选。
        var chosen = SelectSamples(_points, maximum);
        using (var writer = new BinaryWriter(File.Create(path + ".xy-v1")))
            foreach (var index in chosen)
            {
                writer.Write(_points[index].Pt.X);
                writer.Write(_points[index].Pt.Y);
            }
        using var sample = CopySubset(chosen);
        WriteDescriptors(path, sample);
    }

    private Mat CopySubset(int[] rows)
    {
        var result = new Mat(rows.Length, 128, _descriptors.Type());
        try
        {
            if (_descriptors.Type() == MatType.CV_8UC1)
            {
                var source = _descriptors.AsRows<byte>(); var target = result.AsRows<byte>();
                for (var i = 0; i < rows.Length; i++) source[rows[i]].CopyTo(target[i]);
            }
            else
            {
                var source = _descriptors.AsRows<float>(); var target = result.AsRows<float>();
                for (var i = 0; i < rows.Length; i++) source[rows[i]].CopyTo(target[i]);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static void WriteDescriptors(string path, Mat descriptors)
    {
        using var encoded = new Mat();
        descriptors.ConvertTo(encoded, MatType.CV_8UC1);
        if (!Cv2.ImWrite(path, encoded)) throw new IOException("无法保存地图描述子：" + path);
    }

    public void Dispose()
    {
        foreach (var region in _regions) region.Locator?.Dispose();
        _regions.Clear();
        _indexedMatcher?.Dispose();
        _descriptors.Dispose();
    }
}
