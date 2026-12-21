using System.Buffers;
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
    // 定位只使用坐标、大小和方向。生成候选抽样时还需原始响应值。
    // 磁盘仍为上游 28 字节记录，常驻索引不保留 Octave 和 ClassId。
    internal readonly record struct AtlasPoint(Point2f Pt, float Size, float Angle, float Response);
    private readonly AtlasPoint[] _points;
    private readonly Size _size;
    private readonly string? _resourceId;
    private readonly DescriptorMatcher? _indexedMatcher;
    private readonly MapFeatureIndex? _compact;
    private readonly bool _isNeighborhood;
    private readonly Lazy<PointGrid> _cells;

    // 只计有明确尺寸的描述子、关键点、树、网格行号和局部索引，不估算原生分配器的开销。
    internal long StorageBytes => _descriptors.Total() * _descriptors.ElemSize() + 20L * _points.Length
        + (_compact?.StorageBytes ?? 0) + (_cells.IsValueCreated ? _cells.Value.StorageBytes : 0)
        + _regions.Sum(r => r.Locator?.StorageBytes ?? 0);

    internal double ReadMs { get; }
    internal double DecodeMs { get; }
    internal double BuildMs { get; }
    internal const int ExactSearchLimit = 650;
    private const int LargeIndexRows = 32768;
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

    // 连续存放各网格的行号。只为有邻域查询的地图构造一次，同行等距时保留底图顺序。
    private sealed class PointGrid
    {
        private readonly int _columns, _rows;
        private readonly int[] _offsets, _indices;
        public int Side { get; }
        public long StorageBytes => 4L * (_offsets.Length + _indices.Length);

        public PointGrid(Size size, AtlasPoint[] points)
        {
            // 当前底图均为 256 像素一格。即使给出极大的尺寸也不分配超过 256×256 格。
            Side = Math.Max(256, (Math.Max(size.Width, size.Height) - 1) / 256 + 1);
            _columns = (size.Width - 1) / Side + 1;
            _rows = (size.Height - 1) / Side + 1;
            _offsets = new int[_columns * _rows + 1];
            _indices = new int[points.Length];
            int CellOf(Point2f p) => (int)p.Y / Side * _columns + (int)p.X / Side;
            foreach (var point in points) _offsets[CellOf(point.Pt)]++;
            for (var i = 1; i < _offsets.Length; i++) _offsets[i] += _offsets[i - 1];
            // 前缀和先指向每格的末尾，逆序填充后自然成为每格的起点。
            for (var i = points.Length - 1; i >= 0; i--)
                _indices[--_offsets[CellOf(points[i].Pt)]] = i;
        }

        public ReadOnlySpan<int> Rows(int x, int y)
        {
            if ((uint)x >= _columns || (uint)y >= _rows) return [];
            var cell = y * _columns + x;
            return _indices.AsSpan(_offsets[cell], _offsets[cell + 1] - _offsets[cell]);
        }
    }

    internal void PrepareGrid() => _ = _cells.Value;

    private Lazy<PointGrid> CreateCells() => new(() => new PointGrid(_size, _points));

    private sealed record RecoverySeed(MapLocation Location, HashSet<Point2f> AtlasPoints, int Count);
    internal readonly record struct GeometricMatch(MapLocation Location, int Inliers, bool Supplemental = false, bool CombinedScales = false);

    /// <summary>兼容上游 28 字节关键点记录和 PNG 编码 SIFT 描述子；解析器独立实现。</summary>
    public MapLocator(string featureDirectory) : this(featureDirectory, BuiltInMapAssets.SurfaceMap)
    {
    }

    public MapLocator(string cacheDirectory, MapAsset resource)
        : this(Path.Combine(cacheDirectory, resource.KeypointsPath), Path.Combine(cacheDirectory, resource.DescriptorsPath),
            new Size(resource.Width, resource.Height))
    {
        _resourceId = resource.Id;
    }

    internal static int KeypointCount(string keypointPath)
    {
        var length = new FileInfo(keypointPath).Length;
        if (length % 28 != 0 || length / 28 is < 30 or > 2_000_000)
            throw new InvalidDataException("地图关键点文件格式不正确。");
        return (int)(length / 28);
    }

    private static AtlasPoint[] ReadPoints(string path, Size size)
    {
        if (!BitConverter.IsLittleEndian)
            throw new InvalidDataException("地图关键点文件需要小端字节序。");
        var points = new AtlasPoint[KeypointCount(path)];
        using var stream = File.OpenRead(path);
        // 原记录是五个单精度数和两个 32 位整数。分块读取，跳过末尾两个字段，
        // 避免先分配整张地表的 KeyPoint 数组，也不依赖 OpenCV 结构体的内存布局。
        const int fields = 7;
        Span<float> block = stackalloc float[256 * fields];
        for (var start = 0; start < points.Length;)
        {
            var count = Math.Min(points.Length - start, block.Length / fields);
            stream.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(block[..(count * fields)]));
            for (var i = 0; i < count; i++)
            {
                var row = block.Slice(i * fields, fields);
                var p = new Point2f(row[0], row[1]);
                if (!(p.X >= 0 && p.Y >= 0 && p.X < size.Width && p.Y < size.Height))
                    throw new InvalidDataException("地图关键点坐标超出当前资源范围。");
                points[start + i] = new(p, row[2], row[3], row[4]);
            }
            start += count;
        }
        return points;
    }

    private MapLocator(string keypointPath, string descriptorsPath, Size atlasSize)
    {
        var start = Stopwatch.GetTimestamp();
        _size = atlasSize;
        _points = ReadPoints(keypointPath, atlasSize);
        var count = _points.Length;
        _cells = CreateCells();
        ReadMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        _descriptors = ReadDescriptors(descriptorsPath);
        DecodeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        try
        {
            if (_descriptors.Rows != count || _descriptors.Cols != 128) throw new InvalidDataException("地图关键点与描述子数量不一致。");
            // 磁盘本来就是逐字节的 SIFT。超大场景给更多叶节点预算，保留低纹理区域的候选。
            _compact = new MapFeatureIndex(_descriptors, count <= ExactSearchLimit ? 0 : count >= LargeIndexRows ? 16 : 8);
            BuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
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
            features.DetectAndCompute(gray, null, out var points, _descriptors);
            _points = Array.ConvertAll(points, p => new AtlasPoint(p.Pt, p.Size, p.Angle, p.Response));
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
        var left = Math.Max(0, (int)(center.X - radius) / cells.Side);
        var top = Math.Max(0, (int)(center.Y - radius) / cells.Side);
        var right = Math.Min((_size.Width - 1) / cells.Side, (int)(center.X + radius) / cells.Side);
        var bottom = Math.Min((_size.Height - 1) / cells.Side, (int)(center.Y + radius) / cells.Side);
        for (var y = top; y <= bottom; y++)
            for (var x = left; x <= right; x++)
            {
                foreach (var row in cells.Rows(x, y))
                {
                    var pt = _points[row].Pt;
                    if (Math.Abs(pt.X - center.X) < radius && Math.Abs(pt.Y - center.Y) < radius)
                        indices.Add(row);
                }
            }
        if (indices.Count < 30) return null;
        // 保持原描述子行序，等距近邻的顺序与旧资源一致。
        indices.Sort();
        return new MapLocator(this, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(indices));
    }

    private MapLocator(MapLocator source, ReadOnlySpan<int> indices)
    {
        _isNeighborhood = true;
        _cells = CreateCells();
        _size = source._size;
        _points = new AtlasPoint[indices.Length];
        for (var i = 0; i < indices.Length; i++) _points[i] = source._points[indices[i]];
        _descriptors = source.CopySubset(indices);
        try
        {
            if (_descriptors.Type() == MatType.CV_8UC1)
                _compact = new MapFeatureIndex(_descriptors, indices.Length <= ExactSearchLimit ? 0 : 24);
            else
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
            if (_compact != null && query.RawBytes == null && query.RawPoints.Length != 0) query.PrepareBytes();
            using var rawBuffer = new MapMatchBuffer();
            var rawNeighbors = MatchDescriptors(query.Raw, ref lockWaitMs, neighborCount, refine: query.RefineNeighbors,
                packed: query.RawBytes, buffer: rawBuffer);
            var result = MatchTerrain(rawNeighbors, query.RawPoints, query.Size, query.PlayerPixel, out var seed);
            if (result != null) return result;

            using var maskedBuffer = new MapMatchBuffer();
            var masked = query.PrepareMasked();
            if (_compact != null && masked && query.MaskedBytes == null && query.MaskedPoints.Length != 0) query.PrepareBytes();
            var maskedNeighbors = masked ? MatchMasked(query, rawNeighbors, ref lockWaitMs, maskedBuffer) : [];
            result = MatchTerrain(maskedNeighbors, query.MaskedPoints, query.Size, query.PlayerPixel, out var maskedSeed);
            if (result != null) return result;
            if (maskedSeed != null && (seed == null || maskedSeed.Count > seed.Count)) seed = maskedSeed;
            if (seed != null && query.DenseIcons && !_isNeighborhood)
            {
                // 邻域还须找到分布在不同网格的新地形点。
                using var nearby = CreateLocal(seed.Location);
                if (nearby != null)
                {
                    using var localRawBuffer = new MapMatchBuffer();
                    var localRaw = nearby.MatchDescriptors(query.Raw, ref lockWaitMs, packed: query.RawBytes, buffer: localRawBuffer);
                    result = nearby.MatchTerrain(localRaw, query.RawPoints, query.Size, query.PlayerPixel, out _, seed);
                    if (result != null) return result;
                    using var localMaskedBuffer = new MapMatchBuffer();
                    var localMasked = nearby.MatchDescriptors(query.Masked, ref lockWaitMs, packed: query.MaskedBytes, buffer: localMaskedBuffer);
                    result = nearby.MatchTerrain(localMasked, query.MaskedPoints, query.Size, query.PlayerPixel, out _, seed);
                    if (result != null) return result;
                }
            }

            // 小图的近邻描述子容易混淆。已确认的地形位移只给出待查范围，
            // 不作为内点。至少十个本帧地标重新拟合，并核对箭心、比例和旋转。
            if (_isNeighborhood && trackedPose != null && VerifyProjectedTerrain(query, trackedPose, [], out _) is { } fix)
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

    internal readonly record struct Landmark(Point2f Image, Point2f Atlas, double Scale, double Angle, float Distance);

    internal readonly record struct ScaleEvidence(List<Landmark> Points, MapLocation? Pose, List<Landmark>? Projected);

    // 低清地形的两个近邻有时几乎等距。用 SIFT 的局部方向与尺度提出位置，
    // 再以不同网格中的地标逐一复核，所有误差换算回原始小地图像素。
    private GeometricMatch? RecoverOriented(ReadOnlySpan<MapMatchRow> neighbors, KeyPoint[] points, Query query, ReadOnlySpan<MapMatchRow> masked)
    {
        var landmarks = query.RentLandmarks();
        var maximumScale = MaximumAtlasScale(query.Size);
        void Collect(ReadOnlySpan<MapMatchRow> rows, KeyPoint[] keys, bool extra)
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
        try
        {
            Collect(neighbors, points, false);
            // 单尺度已有可靠解时保持原来的优先顺序。
            var native = landmarks.Count >= 8 ? FitOriented(landmarks, query) : null;
            if (native != null && (query.CrossScale == null || native.Value.Inliers >= 9)) return native;
            var rawCount = landmarks.Count;
            Collect(masked, query.MaskedPoints, true);
            MapLocation? seed = null;
            var match = native ?? (landmarks.Count > rawCount ? FitOriented(landmarks, query, out seed, query.ColorDetail) : null);
            if (query.CrossScale == null || _resourceId == null || match is { Inliers: >= 9 } || landmarks.Count < 4) return match;
            // 先记录三倍图，再用二倍图复核。坐标在取点后已换回原图，不能把同一角点的多种方向算作新地标。
            if (query.CollectScale)
            {
                // 近北向的三个角点只能缩小检索范围。即使三倍图补回了地标，也要等到
                // 同一裁切的二倍图上重新获得独立支持。这里不返回补查位置。
                ScaleEvidence evidence = new([.. landmarks], null, null);
                if (seed != null && VerifyProjectedTerrain(query, seed, [], out var points3) is { Inliers: >= 12 } high)
                    evidence = evidence with { Pose = high.Location, Projected = points3 };
                query.CrossScale.TryAdd(_resourceId, evidence);
                return match;
            }
            if (!query.CrossScale.TryGetValue(_resourceId, out var prior)) return match;
            var combined = FitOriented([.. prior.Points, .. landmarks], query);
            if (combined is { Inliers: >= 10 } fix && IndependentScales(prior.Points, landmarks, fix.Location))
                return fix with { CombinedScales = true };
            if (prior is not { Pose: { } pose, Projected: { } highPoints } || combined != null || match != null) return match;
            var lowPoints = ProjectedLandmarks(query, pose, []);
            if (!IndependentScales(highPoints, lowPoints, pose)
                || FitOriented([.. highPoints, .. lowPoints], query) is not { Inliers: >= 12 } joint
                || DistanceInImage(pose, joint.Location) > 2
                || !IndependentScales(highPoints, lowPoints, joint.Location)) return null;
            return joint with { CombinedScales = true };
        }
        finally { query.ReturnLandmarks(landmarks); }
    }

    internal static bool IndependentScales(List<Landmark> first, List<Landmark> second, MapLocation pose)
    {
        // 两种尺度均须独立支持同一投影。合并时，同一底图点和一个原像素内的重复角点只留一份。
        var pairs = new List<Landmark>();
        bool Add(List<Landmark> group)
        {
            var start = pairs.Count;
            foreach (var p in group)
            {
                var q = pose.ToMinimap(new(p.Atlas.X, p.Atlas.Y));
                var x = q.X - p.Image.X; var y = q.Y - p.Image.Y;
                if (x * x + y * y > 4) continue;
                var repeated = false;
                for (var i = start; i < pairs.Count; i++)
                    if (Same(p, pairs[i])) { repeated = true; break; }
                if (!repeated) pairs.Add(p);
            }
            return pairs.Count - start >= 4;
        }
        static bool Same(Landmark a, Landmark b)
        {
            var dx = a.Image.X - b.Image.X; var dy = a.Image.Y - b.Image.Y;
            return a.Atlas == b.Atlas || dx * dx + dy * dy <= 1;
        }
        if (!Add(first)) return false;
        var split = pairs.Count;
        if (!Add(second)) return false;
        var independent = split;
        for (var i = split; i < pairs.Count; i++)
        {
            var duplicate = false;
            for (var j = 0; j < split; j++)
                if (Same(pairs[i], pairs[j])) { duplicate = true; break; }
            if (!duplicate) independent++;
        }
        return independent >= 10;
    }

    private GeometricMatch? FitOriented(List<Landmark> landmarks, Query query) =>
        FitOriented(landmarks, query, out _, false);

    private GeometricMatch? FitOriented(List<Landmark> landmarks, Query query, out MapLocation? seedHint, bool expand)
    {
        seedHint = null;
        if (landmarks.Count < 8) return null;
        // 超大场景中几个近似笔画常挤掉真正的近邻。仅在三倍取点时为二倍图保留复核机会。
        var projectTiny = expand && query.CollectScale && _points.Length >= LargeIndexRows;
        // 只排序距离和原始序号，等距时保持取点顺序。拟合循环只访问前 160/320 个地标。
        Span<Landmark> ordered = stackalloc Landmark[Math.Min(landmarks.Count, expand ? 320 : 160)];
        var rental = landmarks.Count > 320 ? ArrayPool<(float, int)>.Shared.Rent(landmarks.Count) : null;
        try
        {
            Span<(float Distance, int Row)> keys = rental == null
                ? stackalloc (float, int)[landmarks.Count] : rental.AsSpan(0, landmarks.Count);
            for (var i = 0; i < keys.Length; i++) keys[i] = (landmarks[i].Distance, i);
            keys.Sort();
            for (var i = 0; i < ordered.Length; i++) ordered[i] = landmarks[keys[i].Row];
        }
        finally
        {
            if (rental != null) ArrayPool<(float, int)>.Shared.Return(rental);
        }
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
                var needed = projectTiny && seedHint == null ? 3 : expand ? 4 : 8;
                for (var k = 0; k < ordered.Length; k++)
                {
                    if (count + ordered.Length - k < needed) break;
                    var p = ordered[k];
                    var ex = a * p.Image.X - b * p.Image.Y + ox - p.Atlas.X;
                    var ey = b * p.Image.X + a * p.Image.Y + oy - p.Atlas.Y;
                    var squared = ex * ex + ey * ey;
                    if (squared > 6.25 * scale2 || scale < p.Scale * .72 || scale > p.Scale * 1.4) continue;
                    matches[count++] = (k, squared <= 2.25 * scale2);
                }
                if (count < needed) continue;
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
                    if (needed == 3 && tight == 3 && cells.Count == 3 && len >= radius * radius * .25
                        && CanProjectTriangle(support, angle, scale, anchor, radius))
                        seedHint = new(a, b, ox, oy, query.Size.Width, query.Size.Height, 0) { PlayerPixel = anchor };
                    if (proposed is not { Count: < 3 } || support.Count < 4 || tight < 3 || cells.Count < 3
                        || Math.Abs(angle) > .07 || len < radius * radius * .36) continue;
                    // 重复建筑或地图外圈的一段墙体不足以推断玩家位置，近处也必须有独立地标。
                    if (!support.Any(p => p.Distance < 270 && NearPlayer(p, anchor, radius))) continue;
                    var seed = new MapLocation(a, b, ox, oy, query.Size.Width, query.Size.Height, 0) { PlayerPixel = anchor };
                    if (proposed.Any(p => DistanceInImage(p, seed) < 6)) continue;
                    proposed.Add(seed);
                    if (VerifyProjectedTerrain(query, seed, support, out _) is { } extra)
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
        if (solutions.Count == 0) return null;
        if (solutions.Count == 1) return new(solutions[0].Pose, solutions[0].Support, true);
        var ranked = solutions.OrderByDescending(s => s.Support).Take(2).ToArray();
        if (ranked[1].Support >= ranked[0].Support * .75) return null;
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

    // 只用方向、尺度都相符的三角形引导查找。一个远处的轮廓或一排墙角不能决定搜索位置。
    internal static bool CanProjectTriangle(List<Landmark> points, double angle, double scale, MapPoint center, double radius)
    {
        if (points.Count != 3 || Math.Abs(angle) > .06) return false;
        var close = false;
        foreach (var point in points)
        {
            if (Math.Abs(point.Angle - angle) > .09 || point.Scale < scale * .78 || point.Scale > scale * 1.25)
                return false;
            if (point.Distance < 270 && NearPlayer(point, center, radius)) close = true;
        }
        var a = points[0].Image;
        var b = points[1].Image;
        var c = points[2].Image;
        var area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        return close && Math.Abs(area) >= radius * radius * .04;
    }

    private static bool NearPlayer(Landmark point, MapPoint center, double radius)
    {
        var x = point.Image.X - center.X;
        var y = point.Image.Y - center.Y;
        return x * x + y * y <= .36 * radius * radius;
    }

    // 锚点只提出一个小范围，不能直接输出。依照投影在原底图逐点检验额外的描述子。
    private List<Landmark> ProjectedLandmarks(Query query, MapLocation seed, List<Landmark> anchors)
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
                for (var y = (int)(at.Y - radius) / cells.Side; y <= (int)(at.Y + radius) / cells.Side; y++)
                for (var x = (int)(at.X - radius) / cells.Side; x <= (int)(at.X + radius) / cells.Side; x++)
                {
                    foreach (var j in cells.Rows(x, y))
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
        return landmarks;
    }

    // 再用全部独立地标重新拟合。第二次拟合不再扩展假设。
    private GeometricMatch? VerifyProjectedTerrain(Query query, MapLocation seed, List<Landmark> anchors,
        out List<Landmark> landmarks)
    {
        landmarks = ProjectedLandmarks(query, seed, anchors);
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
        // 限本帧、同一精确矩形。倍率和增强方式可以不同，所有可写处理都在独立 Mat 上完成。
        internal sealed class CropPixels : IDisposable
        {
            private Rect? _region;
            private Mat? _gray, _icons, _color, _tinyTerrainIcons;
            private System.Collections.Concurrent.ConcurrentDictionary<string, ScaleEvidence>? _scales;
            private MapPoint? _scaleAnchor;

            internal System.Collections.Concurrent.ConcurrentDictionary<string, ScaleEvidence>? ForScale(MapPoint? anchor, bool collect)
            {
                if (collect)
                {
                    _scaleAnchor = anchor;
                    _scales = new();
                }
                return _scaleAnchor == anchor ? _scales : null;
            }

            internal string? Leading;

            public CropPixels For(Rect region)
            {
                if (_region != region) Dispose();
                _region = region;
                return this;
            }

            public Mat Grayscale(Mat image) => _gray ??= Gray(image);
            public Mat Icons(Mat image) => _icons ??= MapIconMask.Create(image);
            public Mat Color(Mat image) => _color ??= EnhanceColorDetail(image);

            // 明暗复核只读。极小图需要排除低饱和度标点，不能与地标取点的遮罩混用。
            public Mat TerrainIcons(Mat image) => MinimapDetector.IsTinyCrop(image.Size())
                ? _tinyTerrainIcons ??= MapIconMask.ForTerrain(image) : Icons(image);

            public void Dispose()
            {
                _gray?.Dispose(); _icons?.Dispose(); _color?.Dispose();
                _tinyTerrainIcons?.Dispose();
                _gray = _icons = _color = _tinyTerrainIcons = null;
                _region = null;
                _scales = null;
                _scaleAnchor = null;
                Leading = null;
            }
        }

        public System.Collections.Concurrent.ConcurrentDictionary<string, ScaleEvidence>? CrossScale { get; }
        public bool CollectScale { get; }

        private static readonly System.Collections.Concurrent.ConcurrentBag<List<Landmark>> LandmarkPool = [];

        internal List<Landmark> RentLandmarks() => LandmarkPool.TryTake(out var list) ? list : [];

        internal void ReturnLandmarks(List<Landmark> list)
        {
            list.Clear();
            if (list.Capacity <= 1024) LandmarkPool.Add(list);
        }

        private readonly CropPixels? _pixels;
        private readonly Mat _image;
        private readonly Mat _gray;
        private readonly Mat? _separated;
        // 原尺寸遮罩由本次裁切持有，缩放后的副本只属于当前查询。
        private readonly Mat? _labels, _scaledLabels;
        private readonly bool _maskSeparated;
        private Mat? _icons;
        private double _iconFraction;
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
        public Mat? RawBytes { get; private set; }
        public Mat? MaskedBytes { get; private set; }
        public Mat? ExtraBytes { get; private set; }

        // 进入并行比较前完成转换。同一份不可变的字节行供全图投票和所有内置候选使用。
        // 手动导入的浮点底图仍使用原生匹配器。
        public void PrepareBytes()
        {
            static Mat? Pack(Mat table)
            {
                if (table.Empty()) return null;
                var bytes = new Mat();
                try { table.ConvertTo(bytes, MatType.CV_8UC1); return bytes; }
                catch { bytes.Dispose(); throw; }
            }
            RawBytes ??= Pack(Raw);
            MaskedBytes ??= Pack(Masked);
            ExtraBytes ??= Pack(NewDescriptors);
        }
        public MapPoint? PlayerPixel { get; }
        public Size Size { get; }
        public bool RecoverTerrain { get; }
        public bool DenseIcons { get; private set; }
        public int FeatureWidth => _gray.Width;
        public bool ColorDetail { get; }
        public bool RefineNeighbors { get; }

        public Query(Mat image, MapPoint? playerPixel, int scale = 1, bool enhanceContrast = false,
            bool recoverTerrain = false, bool prepareBoth = false, bool fineDetail = false,
            CropPixels? pixels = null, MinimapChannel channel = MinimapChannel.Gray, int targetWidth = 0,
            Mat? labels = null)
        {
            _image = image; Size = image.Size(); PlayerPixel = playerPixel;
            RecoverTerrain = recoverTerrain || scale != 1;
            // 放大后相似墙角会产生更多近邻。仅在保留足够原图细节的二倍补查中加深检索。
            // 极小图的插值不能补回纹理，维持原预算。原图与遮罩必须使用同样的精度。
            RefineNeighbors = scale == 2 && Math.Min(Size.Width, Size.Height) >= 112;
            ColorDetail = enhanceContrast && scale >= 1 && image.Channels() == 3;
            var useChroma = ColorDetail && channel == MinimapChannel.Chroma;
            var separate = ColorDetail && channel is MinimapChannel.Green or MinimapChannel.Red or MinimapChannel.GreenContrast;
            _maskSeparated = separate && (channel != MinimapChannel.GreenContrast || Size.Width <= 160);
            // 只取一次固定宽度，避免在多种放大倍率上重复提取同一片轮廓。
            if (useChroma) targetWidth = Size.Width < 96 ? 196 : 256;
            _scale = targetWidth > 0 ? (double)targetWidth / Size.Width : scale < 0 ? 1d / -scale : scale;
            _scaledPlayer = playerPixel is { } player ? new MapPoint(player.X * _scale, player.Y * _scale) : null;
            _pixels = pixels;
            if (pixels != null && targetWidth == 0 && MinimapDetector.IsTinyCrop(Size)
                && scale is 2 or 3 && channel == MinimapChannel.Gray)
            {
                CollectScale = scale == 3;
                CrossScale = pixels.ForScale(playerPixel, CollectScale);
            }
            if (separate && channel == MinimapChannel.Green && targetWidth > Size.Width && targetWidth < 2 * Size.Width)
            {
                // 中等大小的水面经视频缩放后常只剩模糊的色带。只加深选中通道的细节，
                // 不锐化原始箭身、图标遮罩或用于跨层复核的亮度图。
                using var band = Separation(image, channel);
                using var smooth = new Mat();
                Cv2.GaussianBlur(band, smooth, new(0, 0), 1.4);
                _separated = new Mat();
                try { Cv2.AddWeighted(band, 1.75, smooth, -.75, 0, _separated); }
                catch { _separated.Dispose(); throw; }
            }
            else _separated = separate ? Separation(image, channel) : null;
            _gray = useChroma ? Chroma(image) : pixels == null && !separate ? Gray(image) : new Mat();
            _sift = SIFT.Create(2000, contrastThreshold: useChroma ? .02 : scale != 1 || fineDetail || _maskSeparated ? .025 : .04);
            try
            {
                var source = _separated ?? (useChroma || pixels == null ? _gray : pixels.Grayscale(image));
                if (labels != null)
                {
                    // 在原尺寸消除亮边。遮挡位置只提供邻域背景，禁止成为任何地标。
                    _labels = labels;
                    _scaledLabels = new Mat();
                    Cv2.Resize(labels, _scaledLabels, new((int)Math.Round(Size.Width * _scale), (int)Math.Round(Size.Height * _scale)),
                        interpolation: InterpolationFlags.Nearest);
                    if (source != _gray) source.CopyTo(_gray);
                    RemoveIconContrast(_gray, labels, 13);
                    source = _gray;
                }
                if (_scale == 1 && source != _gray) source.CopyTo(_gray);
                if (_scale != 1)
                {
                    // 低分辨率的独立颜色边缘用高阶插值保留细线，去图标的明暗图仍沿用常规插值。
                    var filter = scale < 0 ? InterpolationFlags.Area
                        : separate && targetWidth > 0 ? InterpolationFlags.Lanczos4 : EnlargementFilter;
                    Cv2.Resize(source, _gray, new((int)Math.Round(image.Width * _scale), (int)Math.Round(image.Height * _scale)),
                        interpolation: filter);
                }
                if (enhanceContrast && !useChroma)
                {
                    using var contrast = Cv2.CreateCLAHE(2, new(8, 8));
                    contrast.Apply(_gray, _gray);
                }
                if (prepareBoth && !ColorDetail && TryExtractShared(out var points)) RawPoints = points;
                else if (prepareBoth && ColorDetail && Environment.ProcessorCount >= 8 && _gray.Total() >= 30_000)
                {
                    // 颜色增强使用另一幅图和独立的 SIFT，仅读取原图与已定尺寸。两组完成后才会投票。
                    KeyPoint[]? original = null;
                    Parallel.Invoke(() => original = Extract(_sift, _gray, _scaledPlayer, null, Raw), () => PrepareMasked());
                    RawPoints = NativePoints(original!);
                }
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
            if (_scaledLabels != null) mask.SetTo(Scalar.Black, _scaledLabels);
            sift.DetectAndCompute(gray, mask, out var points, descriptors);
            return points;
        }

        private Mat Icons()
        {
            if (_icons != null) return _icons;
            // 先在原图计量。缩放后不能用缩放后的像素数再除以原图面积。
            _icons = _pixels?.Icons(_image).Clone() ?? MapIconMask.Create(_image);
            _iconFraction = Cv2.CountNonZero(_icons) / (double)_image.Total();
            DenseIcons = _iconFraction >= .05;
            if (_scale != 1) Cv2.Resize(_icons, _icons, _gray.Size(), interpolation: InterpolationFlags.Nearest);
            return _icons;
        }

        // 稀疏图标不会改写灰度。SIFT 的两张圆形掩码只筛选关键点，可共用一次描述子提取。
        private bool TryExtractShared(out KeyPoint[] rawPoints)
        {
            rawPoints = [];
            if (_image.Channels() != 3) return false;
            var icons = Icons();
            var fraction = _iconFraction;
            if (fraction < .003) { _preparedMasked = true; return false; }
            // 插值会放大图标对邻近描述子的干扰。放大图与局部跟踪仍按原密度去除亮边。
            // 原尺寸及缩小的全图查询，适量的图标可在同一批取点后按位置排除。
            if (fraction >= .14 || fraction >= .05 && (_pixels == null || _scale > 1 || Size.Width < 112)) return false;

            using var descriptors = new Mat();
            using var bounds = QueryMask(_gray, _scaledPlayer, OuterRatio(true));
            _sift.DetectAndCompute(_gray, bounds, out var all, descriptors);
            using var inner = QueryMask(_gray, _scaledPlayer, OuterRatio(false));
            var length = all.Length;
            var rental = length > 256 ? ArrayPool<int>.Shared.Rent(length * 4) : null;
            try
            {
                Span<int> rows = rental == null ? stackalloc int[length * 4] : rental;
                var rawRows = rows[..length];
                var maskedRows = rows.Slice(length, length);
                var shared = rows.Slice(length * 2, length);
                var fresh = rows.Slice(length * 3, length);
                int rawCount = 0, maskedCount = 0, freshCount = 0;
                var boundsSize = inner.Size();
                var innerRows = inner.AsRows<byte>();
                var iconRows = icons.AsRows<byte>();
                for (var i = 0; i < length; i++)
                {
                    var x = (int)(all[i].Pt.X + .5f);
                    var y = (int)(all[i].Pt.Y + .5f);
                    if ((uint)x >= boundsSize.Width || (uint)y >= boundsSize.Height) continue;
                    var raw = innerRows[y][x] != 0;
                    if (raw) rawRows[rawCount++] = i;
                    if (iconRows[y][x] != 0) continue;
                    if (!raw) fresh[freshCount++] = maskedCount;
                    shared[maskedCount] = raw ? rawCount - 1 : -1;
                    maskedRows[maskedCount++] = i;
                }

                rawPoints = Subset(all, descriptors, rawRows[..rawCount], Raw);
                // 去掉图标后，地标稀疏或原始角点损失超过三成时，保留原图结果，
                // 另从去亮边图提取遮罩描述子。不能把来自外圈的新点当成内圈的保留点。
                if (DenseIcons && (maskedCount < 96 || (maskedCount - freshCount) * 10 < rawCount * 7))
                    return true;
                MaskedPoints = Subset(all, descriptors, maskedRows[..maskedCount], Masked);
                CopyRows(Masked, fresh[..freshCount], NewDescriptors);
                ReusedRows = shared[..maskedCount].ToArray();
                NewRows = fresh[..freshCount].ToArray();
                _preparedMasked = _hasMask = true;
                return true;
            }
            finally
            {
                if (rental != null) ArrayPool<int>.Shared.Return(rental);
            }
        }

        private KeyPoint[] Subset(KeyPoint[] all, Mat descriptors, ReadOnlySpan<int> indices, Mat target)
        {
            CopyRows(descriptors, indices, target);
            var points = new KeyPoint[indices.Length];
            for (var i = 0; i < points.Length; i++) points[i] = all[indices[i]];
            return NativePoints(points);
        }

        private static void CopyRows(Mat source, ReadOnlySpan<int> indices, Mat target)
        {
            if (indices.IsEmpty) return;
            target.Create(indices.Length, source.Cols, source.Type());
            var inputs = source.AsRows<float>(); var outputs = target.AsRows<float>();
            for (var i = 0; i < indices.Length; i++) inputs[indices[i]].CopyTo(outputs[i]);
        }

        public bool PrepareMasked()
        {
            if (_preparedMasked) return _hasMask;
            _preparedMasked = true;
            if (_image.Channels() != 3) return false;
            var icons = Icons();
            var fraction = _iconFraction;
            if (fraction < .003 && !ColorDetail) return false;
            if (ColorDetail)
            {
                using var adjusted = !_maskSeparated ? _pixels?.Color(_image).Clone() ?? EnhanceColorDetail(_image)
                    : EnhanceColorDetail(_separated!);
                if (_labels != null) RemoveIconContrast(adjusted, _labels, 13);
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
        private static Mat Separation(Mat image, MinimapChannel channel)
        {
            var result = new Mat(image.Size(), MatType.CV_8UC1);
            var input = image.AsRows<Vec3b>();
            var output = result.AsRows<byte>();
            var height = image.Height;
            for (var y = 0; y < height; y++)
            {
                var row = input[y]; var target = output[y];
                for (var x = 0; x < row.Length; x++)
                {
                    var p = row[x];
                    target[x] = channel switch
                    {
                        MinimapChannel.Red => p.Item2,
                        MinimapChannel.Green => p.Item1,
                        _ => (byte)Math.Clamp(128 + 2 * p.Item1 - p.Item0 - p.Item2, 0, 255)
                    };
                }
            }
            return result;
        }

        internal static Mat Chroma(Mat image)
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
            var channels = image.Channels();
            if (channels == 1) image.CopyTo(dark);
            else Cv2.ExtractChannel(image, dark, 0);
            var rows = dark.AsRows<byte>();
            var height = image.Height;
            for (var i = 1; i < channels; i++)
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
            RawBytes?.Dispose(); MaskedBytes?.Dispose(); ExtraBytes?.Dispose();
            _scaledLabels?.Dispose();
            _sift.Dispose(); _gray.Dispose(); _separated?.Dispose(); _icons?.Dispose(); Raw.Dispose(); Masked.Dispose(); NewDescriptors.Dispose();
        }
    }

    // SIFT 的描述子覆盖关键点周围的一片区域。即使中心在真地形上，邻近图标的亮边也会污染描述子。
    // 只在密集遮挡的第二次查询时中和这些亮边，遮罩内始终禁止取关键点。
    private static void RemoveIconContrast(Mat gray, Mat icons, int? windowSide = null)
    {
        using var visible = new Mat();
        Cv2.BitwiseNot(icons, visible);
        using var weights = new Mat();
        visible.ConvertTo(weights, MatType.CV_32FC1, 1d / 255);
        using var values = new Mat();
        gray.ConvertTo(values, MatType.CV_32FC1);
        values.SetTo(Scalar.Black, icons);
        var side = windowSide ?? Math.Clamp((int)(Math.Min(gray.Width, gray.Height) * .09) | 1, 15, 75);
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

    private ReadOnlySpan<MapMatchRow> MatchMasked(Query query, ReadOnlySpan<MapMatchRow> raw, ref double wait,
        MapMatchBuffer buffer)
    {
        if (raw.Length != query.Raw.Rows || query.ReusedRows.Length == 0)
            return MatchDescriptors(query.Masked, ref wait, query.ColorDetail ? 6 : 2, refine: query.RefineNeighbors,
                packed: query.MaskedBytes, buffer: buffer);
        var result = buffer.Rows(query.Masked.Rows);
        var fresh = query.NewRows;
        var extra = fresh.Length == 0 ? [] : MatchDescriptors(query.NewDescriptors, ref wait, minimum: 1,
            refine: query.RefineNeighbors, packed: query.ExtraBytes, buffer: buffer);
        // 新增行写在同一块缓冲区的前部，倒序展开不会覆盖还没读到的新行。
        for (int i = result.Length - 1, j = extra.Length - 1; i >= 0; i--)
        {
            var original = query.ReusedRows[i];
            var row = original >= 0 ? raw[original] : extra[j--];
            result[i] = row with { QueryIdx = i };
        }
        return result;
    }

    private ReadOnlySpan<MapMatchRow> MatchDescriptors(Mat descriptors, ref double lockWaitMs, int count = 2,
        int minimum = 12, bool refine = false, Mat? packed = null, MapMatchBuffer? buffer = null)
    {
        if (descriptors.Rows < minimum) return [];
        DMatch[][] neighbors;
        if (_compact != null)
            return packed == null ? _compact.KnnMatch(descriptors, count, refine)
                : _compact.MatchPacked(packed, count, refine, buffer);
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

    // 相对定位直接读另一帧的原生关键点，不为适配底图格式复制整组地标。
    internal readonly record struct TargetPoints(AtlasPoint[]? Atlas, KeyPoint[]? View)
    {
        public Point2f this[int index] => Atlas != null ? Atlas[index].Pt : View![index].Pt;
    }

    private GeometricMatch? MatchTerrain(ReadOnlySpan<MapMatchRow> neighbors, KeyPoint[] points, Size size, MapPoint? playerPixel,
        out RecoverySeed? proposal, RecoverySeed? verify = null, bool weak = false)
        => FitTerrain(neighbors, points, size, playerPixel, new(_points, null), _size, _isNeighborhood, out proposal, out _, verify, weak);

    // 两张无底图的小地图之间只接受严格匹配，每个像素只能提供一次证据。
    internal static MapLocation? MatchViews(DMatch[][] neighbors, KeyPoint[] guide, KeyPoint[] game, Size size,
        MapPoint anchor, out MapLocation? shift)
        => FitTerrain(MapMatchRow.FromNative(neighbors), guide, size, anchor, new(null, game), size, true, out _, out shift, distinct: true) is
            { Inliers: >= 12, Location.Confidence: >= .72 } hit ? hit.Location : null;

    private const int CellLimit = 12;
    internal const int PairLimit = 4 * 4 * CellLimit;

    // 保留原先的稳定排序、逐级去重和分组顺序。每格最多 12 项，无需为每次拟合
    // 建立多份近邻表和分组对象。等距时按行号排序，使后续固定种子的抽样顺序不变。
    internal static int CollectPairs(ReadOnlySpan<MapMatchRow> neighbors, KeyPoint[] points, Size size,
        TargetPoints target, double ratio, bool distinct, Span<(Point2f Q, Point2f T, bool Strong)> pairs)
    {
        var rental = neighbors.Length > 256 ? ArrayPool<(float, int)>.Shared.Rent(neighbors.Length) : null;
        try
        {
            Span<(float Distance, int Row)> sorted = rental == null
                ? stackalloc (float, int)[neighbors.Length] : rental.AsSpan(0, neighbors.Length);
            var length = 0;
            for (var i = 0; i < neighbors.Length; i++)
            {
                var row = neighbors[i].Matches;
                if (row.Length >= 2 && row[0].Distance < ratio * row[1].Distance)
                    sorted[length++] = (row[0].Distance, i);
            }
            sorted = sorted[..length];
            sorted.Sort();
            var capacity = Math.Min(length, PairLimit);
            var train = new HashSet<int>(capacity);
            var image = distinct ? new HashSet<Point2f>(capacity) : null;
            var atlas = distinct ? new HashSet<Point2f>(capacity) : null;
            Span<byte> groups = stackalloc byte[16];
            Span<byte> counts = stackalloc byte[16];
            groups.Clear();
            counts.Clear();
            byte used = 0;
            foreach (var (_, index) in sorted)
            {
                var row = neighbors[index];
                var best = row[0];
                if (!train.Add(best.TrainIdx)) continue;
                var q = points[row.QueryIdx].Pt;
                var t = target[best.TrainIdx];
                if (distinct && (!image!.Add(q) || !atlas!.Add(t))) continue;
                var x = (int)(q.X * 4 / size.Width);
                var y = (int)(q.Y * 4 / size.Height);
                if ((uint)x >= 4 || (uint)y >= 4) continue;
                var cell = y * 4 + x;
                if (groups[cell] == 0) groups[cell] = ++used;
                var group = groups[cell] - 1;
                if (counts[group] == CellLimit) continue;
                pairs[group * CellLimit + counts[group]++] = (q, t, best.Distance < .70 * row[1].Distance);
            }
            // 按各格第一次出现的次序收紧，跳过未写入的尾部。
            var count = 0;
            for (var i = 0; i < used; i++)
            {
                pairs.Slice(i * CellLimit, counts[i]).CopyTo(pairs[count..]);
                count += counts[i];
            }
            return count;
        }
        finally
        {
            if (rental != null) ArrayPool<(float, int)>.Shared.Return(rental);
        }
    }

    private static GeometricMatch? FitTerrain(ReadOnlySpan<MapMatchRow> neighbors, KeyPoint[] points, Size size, MapPoint? playerPixel,
        TargetPoints target, Size targetSize, bool local, out RecoverySeed? proposal, out MapLocation? shift,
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
        Span<(Point2f Q, Point2f T, bool Strong)> pairs = stackalloc (Point2f, Point2f, bool)[PairLimit];
        var pairCount = CollectPairs(neighbors, points, size, target, ratio, weak || distinct, pairs);
        if (pairCount < minimum) return null;
        pairs = pairs[..pairCount];
        Span<int> anchors = weak ? stackalloc int[pairCount] : [];
        if (weak)
        {
            var count = 0;
            for (var i = 0; i < pairs.Length; i++)
                if (pairs[i].Strong) anchors[count++] = i;
            if (count < 6) return null;
            anchors = anchors[..count];
        }

        // 两点求相似变换，以小地图像素误差做一致性检查，避免单应变换过度拟合。
        MapLocation? best = null;
        // 每格最多 12 个点。两组索引复用同一段连续存储，不为每个模型另行分配。
        Span<int> indices = stackalloc int[pairs.Length * 2];
        var bestInliers = indices[..pairs.Length];
        var inliers = indices[pairs.Length..];
        var bestCount = 0;
        var alternatives = weak ? new List<(MapPoint Position, int Count)>() : null;
        var random = new Random(431);
        var maxSlope = Math.Tan(Math.PI / 15);
        var maximumScale = MaximumAtlasScale(size);
        // 弱解仍需收集可能引起歧义的次优位置，不能只按当前最佳内点数剪枝。
        var required = weak ? 10 : Math.Max(8, (int)Math.Ceiling(pairs.Length * .55));
        for (var attempt = 0; attempt < 400; attempt++)
        {
            var i = weak ? anchors[random.Next(anchors.Length)] : random.Next(pairs.Length);
            var j = weak ? anchors[random.Next(anchors.Length)] : random.Next(pairs.Length);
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
            var needed = weak ? required : Math.Max(required, bestCount + 1);
            for (var k = 0; k < pairs.Length; k++)
            {
                if (count + pairs.Length - k < needed) break;
                var x = pairs[k].T.X - shiftX;
                var y = pairs[k].T.Y - shiftY;
                var errorX = (a * x + b * y) / squaredScale - pairs[k].Q.X;
                var errorY = (a * y - b * x) / squaredScale - pairs[k].Q.Y;
                if (errorX * errorX + errorY * errorY > 9) continue;
                inliers[count++] = k;
                if (weak && pairs[k].Strong) supportedAnchors++;
            }
            if (count < needed) continue;
            if (weak)
            {
                if (count < 10 || supportedAnchors < 6 || supportedAnchors < anchors.Length * .38) continue;
                var x = playerPixel?.X ?? size.Width / 2d;
                var y = playerPixel?.Y ?? size.Height / 2d;
                alternatives!.Add((new(a * x - b * y + shiftX, b * x + a * y + shiftY), count));
            }
            if (count <= bestCount) continue;
            best = new(a, b, shiftX, shiftY, size.Width, size.Height, 0) { PlayerPixel = playerPixel };
            bestCount = count;
            var swap = bestInliers;
            bestInliers = inliers;
            inliers = swap;
            if (bestCount == pairs.Length) break;
        }
        if (best == null || bestCount < (weak ? 12 : 8) || !weak && bestCount < pairs.Length * .55) return null;
        var selected = new (Point2f Q, Point2f T, bool Strong)[bestCount];
        for (var i = 0; i < bestCount; i++) selected[i] = pairs[bestInliers[i]];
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

    private static int[] SelectSamples(AtlasPoint[] points, int maximum) =>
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
        var keys = ReadPoints(pointsPath, size);
        if (rows > keys.Length) throw new InvalidDataException("地图候选关键点格式无效。");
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

    private Mat CopySubset(ReadOnlySpan<int> rows)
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
