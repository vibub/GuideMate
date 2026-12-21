using System.Collections.Concurrent;
using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;
using CropPixels = GuideMate.Vision.MapLocator.Query.CropPixels;

namespace GuideMate.Vision;

public sealed record MapLayerComparison(string Id, int Inliers, bool Supplemental, double Score, double? ToneError,
    bool DistinctPassages, bool DistinctDetails, double? CoverageScore = null);
public sealed record MapCropComparison(MinimapCandidate Crop, int Scale, IReadOnlyList<string> Maps)
{
    public IReadOnlyList<MapLayerComparison>? Layers { get; init; }
    public bool Enhanced { get; init; }
    public bool UsedChroma { get; init; }
    internal MinimapChannel Channel { get; init; }
    internal bool CombinedScales { get; init; }
    internal int FeatureWidth { get; init; }
    public int RawPoints { get; init; }
    public int MaskedPoints { get; init; }
    public int FirstBatchSize { get; init; }
    public int DeferredMaps { get; init; }
    public int StrongestInliers { get; init; }
    public bool Supplemental { get; init; }
    public IReadOnlyDictionary<string, double>? CandidateMs { get; init; }
    public double ElapsedMs { get; init; }
}

public sealed record MapSearchResult(MinimapObservation? Observation, string? MapId, IReadOnlyList<string> Candidates,
    bool Ambiguous, MapMatchDiagnostics Diagnostics)
{
    public string? FailureStage { get; init; }
    public bool UsedEnlargement { get; init; }
    public bool UsedContrastRetry { get; init; }
    public bool VerifiedNativeDetail { get; init; }
    public MinimapCandidate? EvidenceRegion { get; init; }
    public int CropCount { get; init; }
    public double ExtractMs { get; init; }
    public double VoteMs { get; init; }
    public double GeometryMs { get; init; }
    public double RimMs { get; init; }
}

/// <summary>低成本描述子索引筛出候选地图，再由各底图独立验证几何位置。</summary>
public sealed class MapAtlasSet : IDisposable
{
    // 离线基准可单独关闭入口，默认配置与两路实用路径共用同一个实现。
    public bool UseSpatialVotes { private get; init; } = true;
    public bool UseHudRim { private get; init; } = true;
    public bool UseCandidatePriority { private get; init; } = true;

    private const int CandidateLimit = 6;
    // 常驻的地表和独立场景另计。闲置的分层索引和解码明暗图各有字节预算。
    private const long LayerBudget = 26L * 1024 * 1024;
    private const long TerrainBudget = 6L * 1024 * 1024;
    // 两路共用并发上限。核心充足时给慢候选留一个额外位置，降低传送后的尾部延迟。
    // 保留另一侧同时检索的余量，避免每路分别启动一整组线程。
    private static readonly ParallelOptions GeometryWorkers = new()
    {
        MaxDegreeOfParallelism = Environment.ProcessorCount >= 12 ? 3 : Math.Clamp(Environment.ProcessorCount / 2, 1, 2),
        TaskScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default,
            Math.Clamp(Environment.ProcessorCount / 2, 1, Environment.ProcessorCount >= 12 ? 4 : 3)).ConcurrentScheduler
    };
    private const int QuerySampleLimit = 128;
    // 1440p 实测游戏圆周常有约 300 像素。更大的攻略特写另走放大 HUD 的圆周复核。
    private const int MagnifiedGameHudSide = 352;
    private const int LayerSampleLimit = 1024;
    private const int SceneSampleLimit = 4096;
    private readonly string _directory;
    private readonly Dictionary<string, string[]> _smallFamilies;
    private readonly string[] _scenes;
    private readonly string[] _wideScenes;
    private readonly Dictionary<string, MapAsset> _resources;
    private readonly ConcurrentBag<SpatialVotes> _votePool = [];
    private readonly MapLayerIndex _layers;
    private readonly MapResourceCache<MapLocator> _locators;
    private readonly MapResourceCache<Mat> _terrain;
    private readonly Mat _descriptors = new();
    private readonly List<string> _sampleIds = [];
    private readonly List<string> _broadLayers = [];
    private readonly List<int> _descriptorMaps = [];
    private readonly List<Point2f> _descriptorPoints = [];
    private readonly Lazy<MapFeatureIndex?> _searchIndex;
    internal double ReadSamplesMs { get; private set; }
    internal double BuildSamplesMs { get; private set; }
    internal long IdleLayerBytes => _locators.RetainedBytes;
    internal long TerrainBytes => _terrain.RetainedBytes;

    public MapAtlasSet(string cacheDirectory, IReadOnlyList<MapAsset> resources)
    {
        _directory = cacheDirectory;
        _resources = resources.ToDictionary(map => map.Id, StringComparer.Ordinal);
        _layers = new MapLayerIndex(_resources);
        _locators = new(LayerBudget, id => new MapLocator(_directory, _resources[id]), value => value.StorageBytes);
        _terrain = new(TerrainBudget, name => Cv2.ImRead(Path.Combine(_directory, name), ImreadModes.Grayscale),
            mat => mat.Total() * mat.ElemSize());
        _scenes = resources.Where(m => !m.Id.Contains('/')).Select(m => m.Id).ToArray();
        // 超大场景的全局样本占比低。缩小查询未能辨认时，仍用原像素验证这些场景。
        _wideScenes = resources.Where(m => !m.Id.Contains('/') && (m.Width > 8192 || m.Height > 8192))
            .Select(m => m.Id).ToArray();
        _smallFamilies = resources.GroupBy(m => m.Id.Split('/')[0], StringComparer.Ordinal)
            .Where(g => g.Count() is > 1 and <= 4).ToDictionary(g => g.Key, g => g.Select(m => m.Id).ToArray(), StringComparer.Ordinal);
        _searchIndex = new(LoadSearchIndex);
    }

    private MapFeatureIndex? LoadSearchIndex()
    {
        var start = Stopwatch.GetTimestamp();
        // 每个楼层通常贡献一批地标，避免行号和坐标列表从零反复翻倍。
        var capacity = Math.Min(512, _resources.Values.Count(m => m.SearchDescriptorsPath != null)) * LayerSampleLimit;
        _descriptorMaps.Capacity = _descriptorPoints.Capacity = capacity;
        var samples = new List<Mat>();
        try
        {
            foreach (var map in _resources.Values)
            {
                if (map.SearchDescriptorsPath is not { } path) continue;
                var sampled = MapLocator.ReadDescriptors(Path.Combine(_directory, path));
                samples.Add(sampled);
                if (sampled.Cols != 128 || sampled.Rows is < 1 or > SceneSampleLimit)
                    throw new InvalidDataException("地图候选特征格式无效：" + map.Name);

                _descriptorPoints.AddRange(MapLocator.ReadSearchPoints(map.SearchPointsPath == null ? null : Path.Combine(_directory, map.SearchPointsPath),
                    Path.Combine(_directory, map.KeypointsPath), sampled.Rows,
                    new Size(map.Width, map.Height)));
                _descriptorMaps.AddRange(Enumerable.Repeat(_sampleIds.Count, sampled.Rows));
                _sampleIds.Add(map.Id);
                if (map.Placement != null && sampled.Rows == SceneSampleLimit)
                    _broadLayers.Add(map.Id);
            }
            if (samples.Count == 0) return null;
            Cv2.VConcat(samples, _descriptors);
        }
        finally
        {
            foreach (var sample in samples) sample.Dispose();
            ReadSamplesMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var build = Stopwatch.GetTimestamp();
        var index = new MapFeatureIndex(_descriptors, 12);
        BuildSamplesMs = Stopwatch.GetElapsedTime(build).TotalMilliseconds;
        return index;
    }

    // 保持公开接口原有的生命周期。内部临时查询使用租约，切换图层后可以释放。
    public MapLocator GetLocator(string mapId)
    {
        using var pinned = _locators.Acquire(mapId, pin: true);
        return pinned.Value;
    }

    internal MapResourceCache<MapLocator>.Lease AcquireLocator(string mapId) =>
        _locators.Acquire(mapId, pin: mapId == BuiltInMapAssets.SurfaceMap.Id);

    public bool HasCompetingLayer(MapLocation position, bool appearanceChanged = false) =>
        position.MapId?.StartsWith("Teyvat/LayeredMap_", StringComparison.Ordinal) == true
        || appearanceChanged && position.MapId == BuiltInMapAssets.SurfaceMap.Id && _layers.HasUnplacedLayers
        || _layers.Near(position, currentFix: true).Any();

    private static (bool Searched, MapLocator.GeometricMatch? Match, double LockWaitMs) Compare(
        MapLocator locator, MapLocator.Query query, Func<bool>? shouldStop, RegionVote[] regions)
    {
        if (shouldStop?.Invoke() == true) return default;
        MapMatchDiagnostics timing = default;
        var match = regions.Length == 0 ? locator.Locate(query, out timing) : null;
        if (match != null || !query.RecoverTerrain || regions.Length == 0) return (true, match, timing.LockWaitMs);
        MapLocator.GeometricMatch? regional = null;
        var excluded = new List<MapPoint>();
        foreach (var region in regions)
        {
            if (shouldStop?.Invoke() == true || excluded.Count == 2) break;
            if (region.Landmarks < 5) continue;
            if (excluded.Any(p => Math.Abs(p.X - region.Center.X) <= 512 && Math.Abs(p.Y - region.Center.Y) <= 512)) continue;
            excluded.Add(region.Center);
            if (locator.LocateRegion(region.Center, query, shouldStop) is not { Inliers: >= 12 } hit) continue;
            if (regional is { } previous && !MapTrackConfirmation.AreCompatible(previous.Location, hit.Location))
                return (true, null, timing.LockWaitMs);
            regional = hit with { Supplemental = true };
        }
        return (true, regional, timing.LockWaitMs);
    }

    private (bool Searched, MapLocator.GeometricMatch? Match, double LockWaitMs) CompareCandidate(
        string id, MapLocator.Query query, Func<bool>? shouldStop, RegionVote[] regions)
    {
        if (shouldStop?.Invoke() == true) return default;
        using var locator = AcquireLocator(id);
        return Compare(locator.Value, query, shouldStop, regions);
    }

    public void WarmUpScenes(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // 地表解码和全局候选树互不依赖。限制为两个任务，树内仍按固定顺序构造。
        var surface = BuiltInMapAssets.SurfaceMap.Id;
        Parallel.Invoke(new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount >= 4 ? 2 : 1, CancellationToken = token
        }, () =>
        {
            if (_resources.ContainsKey(surface)) GetLocator(surface).PrepareGrid();
        }, () =>
        {
            ArrowShapeMatcher.WarmUp();
            _ = _searchIndex.Value;
            foreach (var id in _scenes.Concat(_smallFamilies.Values.SelectMany(group => group)).Distinct())
            {
                token.ThrowIfCancellationRequested();
                if (id != surface) GetLocator(id);
            }
            // 只提前加载全局采样已达上限的大图，不额外遍历所有楼层的关键点文件。
            // 与地表解码并行，预热后立即归还，仍按闲置字节预算淘汰。
            var remaining = LayerBudget / 4;
            foreach (var id in _broadLayers.Take(CandidateLimit))
            {
                token.ThrowIfCancellationRequested();
                // 每行 128 字节描述子，加上关键点、树节点和行号的预留。
                var rows = MapLocator.KeypointCount(Path.Combine(_directory, _resources[id].KeypointsPath));
                if (rows * 192L > remaining) continue;
                using var layer = AcquireLocator(id);
                remaining -= layer.Value.StorageBytes;
            }
        });
        // 其余分层延至首张有相关候选的画面，沿用两路共用的并发上限。
    }

    public static IReadOnlyList<MapAsset> BuildAssets(string cacheDirectory, IReadOnlyList<MapAssetSource> sources, CancellationToken token)
    {
        var maps = new List<MapAsset>(sources.Count);
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            var map = source.ImagePath == null
                ? new MapAsset(source.Id, source.Name, source.Width, source.Height, source.KeypointsPath!, source.DescriptorsPath!)
                : GenerateFeatures(cacheDirectory, source, token);
            if (map == null) continue;
            map = map with { Placement = source.Placement };

            // 逐张试载，安装时的内存用量由最大单张底图决定。
            using var locator = new MapLocator(cacheDirectory, map);
            if (map.Id != BuiltInMapAssets.SurfaceMap.Id)
            {
                var searchPath = Path.ChangeExtension(map.DescriptorsPath, "search.png");
                // 独立场景的小型图组会整体复核，不需要挤占全局候选的采样预算。
                var limit = map.Placement == null ? LayerSampleLimit
                    : Math.Clamp(map.Width * map.Height / 1500, LayerSampleLimit, SceneSampleLimit);
                locator.WriteSearchDescriptors(Path.Combine(cacheDirectory, searchPath),
                    map.Id.Contains('/') ? limit : SceneSampleLimit);
                map = map with { SearchDescriptorsPath = searchPath, SearchPointsPath = searchPath + ".xy-v1" };
            }
            maps.Add(map);
        }
        token.ThrowIfCancellationRequested();
        using var trial = new MapAtlasSet(cacheDirectory, maps);
        // 安装校验仍需实际读取整份候选索引，不能因为启动时延后构造而跳过试载。
        _ = trial._searchIndex.Value;
        return maps;
    }

    private static MapAsset? GenerateFeatures(string cacheDirectory, MapAssetSource source, CancellationToken token)
    {
        var imagePath = source.ImagePath!;
        using var image = Cv2.ImRead(Path.Combine(cacheDirectory, imagePath), ImreadModes.Unchanged);
        if (image.Empty() || image.Width > 8192 || image.Height > 8192)
        {
            if (source.Optional) return null;
            throw new InvalidDataException("地图底图尺寸或格式无效：" + source.Name);
        }
        using var gray = MapLocator.Gray(image);
        using var mask = new Mat();
        if (image.Channels() == 4)
        {
            Cv2.ExtractChannel(image, mask, 3);
            Cv2.Threshold(mask, mask, 127, 255, ThresholdTypes.Binary);
        }
        // 大画布地下层有大片透明区。按面积提高提取上限，保留有效区域内的次强地标。
        var limit = source.Id.Contains('/') ? Math.Clamp(gray.Width * gray.Height / 450, 4000, 18000) : 18000;
        using var features = SIFT.Create(limit);
        using var descriptors = new Mat();
        features.DetectAndCompute(gray, mask, out var points, descriptors);
        if (points.Length < 30)
        {
            if (source.Optional) return null;
            throw new InvalidDataException("地图底图缺少可识别的地形纹理：" + source.Name);
        }
        var additional = MapLayerVariants.Append(cacheDirectory, source, image.Size(), ref points, descriptors, token);
        var keypointsPath = Path.ChangeExtension(imagePath, "guidemate.kp.bin");
        var descriptorsPath = Path.ChangeExtension(imagePath, "guidemate.mat.png");
        using (var writer = new BinaryWriter(File.Create(Path.Combine(cacheDirectory, keypointsPath))))
            foreach (var point in points)
            {
                writer.Write(point.Pt.X); writer.Write(point.Pt.Y); writer.Write(point.Size);
                writer.Write(point.Angle); writer.Write(point.Response); writer.Write(point.Octave); writer.Write(point.ClassId);
            }
        MapLocator.WriteDescriptors(Path.Combine(cacheDirectory, descriptorsPath), descriptors);
        var terrainPath = Path.ChangeExtension(imagePath, "terrain-v2.png");
        MapTerrainContrast.Write(gray, Path.Combine(cacheDirectory, terrainPath));
        return new(source.Id, source.Name, image.Width, image.Height, keypointsPath, descriptorsPath)
            { TerrainContrastPath = terrainPath, AdditionalTerrains = additional };
    }

    public MapSearchResult Search(Mat frame, bool automaticRegion, bool gameHud, string? activeMapId,
        Func<bool>? shouldStop = null, Action<MapCropComparison>? compared = null, MapLocation? recentPosition = null)
        => SearchCore(frame, automaticRegion, gameHud, activeMapId, shouldStop, null, recentPosition, compared);

    public MapSearchResult? VerifyCurrentFrame(Mat image, MinimapObservation hint, bool automaticRegion, Func<bool> expired)
    {
        var r = hint.Region;
        if (expired() || r.X < 0 || r.Y < 0 || r.Right > image.Width || r.Bottom > image.Height
            || Math.Min(r.Width, r.Height) < 64 && !MinimapDetector.IsTinyCrop(r.Size)
            || automaticRegion && MinimapDetector.IsFullMap(image)) return null;
        using var crop = new Mat(image, r);
        var anchor = hint.Location.PlayerPixel ?? new MapPoint(r.Width / 2d, r.Height / 2d);
        var arrow = MapLocator.DetectArrow(crop, anchor, true);
        var player = arrow?.PixelCenter ?? MinimapDetector.FindCroppedPlayer(crop, anchor);
        if (player is not { } current) return null;
        // 候选只传递搜索区域。新帧重新检测箭心、检索所有地图并竞争相似楼层。
        return SearchCore(image, false, false, hint.Location.MapId, expired, new(r, current, arrow?.Score ?? .45),
            hint.Location, preferredRetry: hint.PreferredRetry);
    }

    private MapSearchResult SearchCore(Mat frame, bool automaticRegion, bool gameHud, string? activeMapId,
        Func<bool>? shouldStop, MinimapCandidate? hint, MapLocation? previous = null, Action<MapCropComparison>? compared = null,
        MinimapRetry? preferredRetry = null)
    {
        var started = Stopwatch.GetTimestamp();
        var lockWaitMs = 0d;
        var checkedMaps = new HashSet<string>(StringComparer.Ordinal);
        var surface = BuiltInMapAssets.SurfaceMap.Id;
        var nearby = _layers.Near(previous).Take(6).ToArray();
        var cropCount = 0;
        using var pixels = new CropPixels();
        using var spatial = !UseSpatialVotes ? null :
            _votePool.TryTake(out var available) ? available : new SpatialVotes(_votePool);
        double extractMs = 0, voteMs = 0, geometryMs = 0, rimMs = 0;
        var sawArrow = false;
        var sawRegion = false;
        var sawVotes = false;
        var enlarged = false;
        var contrastRetry = false;
        var verifiedNative = false;
        var sparseReduced = false;
        var denseReduced = false;
        Rect? expandTiny = null;
        Rect? equivalentReducedRegion = null;
        Rect? detailedRegion = null;
        Rect? sparseSmall = null;
        Rect? gamePreview = null;
        Rect? sparseTerrain = null;
        var triedChroma = false;
        var triedBand = false;
        var triedLabels = false;
        MinimapCandidate? evidence = null;
        MapSearchResult? provisional = null;
        var attempts = new HashSet<(Rect Region, int X, int Y, int Scale, bool Contrast, bool Weak, int Width)>();
        MapSearchResult Result(string? failureStage, MinimapObservation? observation = null, string? id = null, bool ambiguous = false)
            => new(observation, id, [.. checkedMaps], ambiguous,
                new(Stopwatch.GetElapsedTime(started).TotalMilliseconds - lockWaitMs, lockWaitMs))
            {
                FailureStage = failureStage,
                UsedEnlargement = enlarged,
                UsedContrastRetry = contrastRetry, VerifiedNativeDetail = verifiedNative,
                EvidenceRegion = evidence, CropCount = cropCount,
                ExtractMs = extractMs, VoteMs = voteMs, GeometryMs = geometryMs, RimMs = rimMs
            };

        MapSearchResult? SearchCandidate(MinimapCandidate candidate, int scale, bool enhanceContrast = false,
            bool recoverTerrain = false, MinimapChannel channel = MinimapChannel.Gray, int targetWidth = 0,
            LayerRecheck? recheck = null)
        {
            if (shouldStop?.Invoke() == true) return Result("expired");
            var trial = (candidate.Region, X: (int)Math.Round(candidate.Player.X), Y: (int)Math.Round(candidate.Player.Y),
                scale, enhanceContrast, recoverTerrain, targetWidth);
            var useChroma = channel == MinimapChannel.Chroma;
            var checkLabels = channel == MinimapChannel.MaskedGray;
            if (checkLabels)
            {
                if (triedLabels || frame.Channels() != 3) return null;
                triedLabels = true;
            }
            else if (channel != MinimapChannel.Gray && !useChroma)
            {
                if (triedBand || frame.Channels() != 3) return null;
                triedBand = true;
            }
            else if (useChroma)
            {
                if (triedChroma) return null;
                triedChroma = true;
            }
            else if ((!recoverTerrain && attempts.Contains((trial.Region, trial.X, trial.Y, scale, enhanceContrast, true, targetWidth)))
                     || !attempts.Add(trial)) return null;
            using var crop = new Mat(frame, candidate.Region);
            if (MinimapDetector.IsMapSymbol(crop, candidate.Player)) return null;
            // 大地图淡入时缩放条可能还没出现，水道的蓝色尖角也可能像箭头。
            // 攻略移动过的小地图须在原图上看清箭身或圆周，不能仅靠地形命中。
            if (automaticRegion && !gameHud
                && (candidate.Region.X + candidate.Player.X >= frame.Width * .30
                    || candidate.Region.Y + candidate.Player.Y >= frame.Height * .40)
                && MinimapDetector.FindPlayerCenter(crop, candidate.Player, Math.Min(crop.Width, crop.Height) / 2d) == null
                && !MinimapDetector.HasHudRim(frame, candidate.Region, candidate.Player, requireRadial: true))
                return null;
            using var labels = checkLabels ? MapIconMask.BrightLabels(crop) : null;
            if (checkLabels && labels == null) return null;
            sawRegion = true;
            evidence ??= candidate;
            cropCount++;
            var tick = Stopwatch.GetTimestamp();
            var cropStarted = tick;
            // 缩小过的放大 HUD 没有可靠解，再从原像素提取浅色地标。手动框选的首轮不付这笔开销。
            var fineDetail = scale == 1 && !enhanceContrast && trial.Region != gamePreview
                && (trial.Region == equivalentReducedRegion
                || attempts.Contains((trial.Region, trial.X, trial.Y, -2, false, true, 0)));
            using var query = new MapLocator.Query(crop, candidate.Player, scale, enhanceContrast, recoverTerrain,
                prepareBoth: true, fineDetail: fineDetail, pixels: pixels.For(candidate.Region),
                channel: channel, targetWidth: targetWidth, labels: labels);
            query.PrepareMasked();
            query.PrepareBytes();
            // 最窄的实测圆框在像素舍入时可能截掉一圈地标。只在去掉图标后仍有
            // 一整批地标时保留扩区机会，不为低纹理、强遮挡的失败帧重复全图检索。
            if (scale == 3 && channel == MinimapChannel.Gray && MinimapDetector.IsTinyCrop(crop.Size())
                && crop.Width <= 64 && query.MaskedPoints.Length >= QuerySampleLimit)
                expandTiny ??= candidate.Region;
            if (scale == 1 && !enhanceContrast)
            {
                if (MapLocator.CanEnlarge(crop.Size()) && query.RawPoints.Length < QuerySampleLimit)
                    sparseSmall = candidate.Region;
                if (query.RawPoints.Length < crop.Width * crop.Height * .003)
                    sparseTerrain ??= candidate.Region;
            }
            // 缩小后也保留浅色地标，但决定是否需要增强时只统计原对比度下的点。
            // SIFT 默认每个倍频程分三层，响应值的对比度门槛也相应除以三。
            if (scale < 0)
            {
                sparseReduced = query.RawPoints.Count(p => p.Response >= .04f / 3) < QuerySampleLimit;
                denseReduced = !sparseReduced && query.MaskedPoints.Length >= QuerySampleLimit / 2;
            }
            // 两种尺度都已有充足地标，去掉图标后仍有完整采样且至少保留一半地标时，
            // 省去额外的暗部增强。保留低纹理、密集遮挡和有历史位置时的补查。
            if (fineDetail && !sparseReduced && previous == null && activeMapId == null
                && query.RawPoints.Length >= QuerySampleLimit * 2
                && query.MaskedPoints.Length >= Math.Min(QuerySampleLimit * 2, (query.RawPoints.Length + 1) / 2))
                detailedRegion = candidate.Region;
            extractMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            // 几何匹配要求整张描述子表至少有 12 行，无纹理的裁切无需载入候选索引。
            if (query.RawPoints.Length < 12 && query.MaskedPoints.Length < 12) return null;
            // 普通游戏小地图的缩略图只用于加速。地标不足时直接回原图，保留原来的
            // 灰度门槛及色差补查，避免将少量放大的噪声当成充足地形。
            if (scale < 0 && trial.Region == gamePreview && query.RawPoints.Length < 80 && query.MaskedPoints.Length < 80)
                return null;
            tick = Stopwatch.GetTimestamp();
            var votes = new Dictionary<string, double>(StringComparer.Ordinal);
            spatial?.Reset(query.Size);
            Vote(query, votes, spatial);
            if (shouldStop?.Invoke() == true) return Result("expired");
            voteMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            sawVotes |= votes.Count > 0;
            var selected = votes.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
                .Take(CandidateLimit).Select(x => x.Key).ToList();
            var regions = spatial?.Regions(_sampleIds) ?? [];
            // 历史补查有单独的预算，不挤占新画面的全局候选。传送到另一地区时仍可直接胜出。
            // 当前画面的强分层候选也要和它自己的相邻楼层竞争。
            var leading = selected.FirstOrDefault();
            // 颜色边缘的近邻排序可能与灰度完全不同。实测同一裁切首次投票的首选单独补查。
            if (channel != MinimapChannel.Gray)
            {
                if (pixels.Leading != null) selected.Add(pixels.Leading);
            }
            else pixels.Leading ??= leading;
            if (leading != null && regions.Any(r => r.MapId == leading && r.Landmarks >= 5))
                selected.AddRange(_layers.Siblings(leading).Take(5));
            // 保留原有六张候选，补入最集中的局部地形，避免弱楼层被大片重复纹理挤出。
            selected.AddRange(regions.Select(r => r.MapId).Distinct().Take(2));
            if (UseSpatialVotes && votes.Count > 0 && (scale < 0 || Math.Min(crop.Width, crop.Height) <= 165 || enhanceContrast))
            {
                // 独立大地图的候选采样相对稀疏。低分辨率查询成本小，补查已预热的场景与它们的分层。
                if (scale < 0) selected.AddRange(_scenes);
                foreach (var family in _smallFamilies.Values) selected.AddRange(family);
            }
            if (_resources.ContainsKey(surface)) selected.Insert(0, surface);
            if (fineDetail) selected.AddRange(_wideScenes);
            if (query.ColorDetail) selected.AddRange(_scenes);
            selected.AddRange(nearby);
            if (recheck != null) selected.AddRange(recheck.Hits.Select(h => h.Id));
            if (activeMapId != null && _resources.ContainsKey(activeMapId)) selected.Insert(0, activeMapId);

            // 同一候选裁切的描述子只提取一次。不同地图的几何查询使用各自的索引，
            // 全部完成后再比较同一批地图，超时不发布部分结果。
            var order = OrderCandidates(selected, leading, votes, regions, activeMapId, nearby);
            var (ids, firstCount) = order;
            var times = compared != null ? new double[ids.Length] : null;
            string? nativeId = null;
            MapLocator.GeometricMatch? nativeMatch = null;
            MapLocator.GeometricMatch? VerifyNative(string id, MapLocator.GeometricMatch match)
            {
                // 全图的补查解只提出一个位置。用未增强、未缩放的原像素独立匹配局部底图，
                // 复核箭心和两个方向的投影。出现位置重叠的楼层时仍须完整比较。
                if (!match.Supplemental || scale >= 0
                    || !_wideScenes.Contains(id) || shouldStop?.Invoke() == true) return null;
                if (id == nativeId) return nativeMatch;
                nativeId = id;
                nativeMatch = null;
                if (HasCompetingLayer(match.Location with { MapId = id }, appearanceChanged: true)) return null;
                using var candidateMap = AcquireLocator(id);
                using var local = candidateMap.Value.CreateLocal(match.Location);
                if (local == null || shouldStop?.Invoke() == true) return null;
                using var detail = new MapLocator.Query(crop, candidate.Player, pixels: pixels);
                if (local.Locate(detail, out _) is { Supplemental: false } fix && SameFootprint(match.Location, fix.Location))
                    nativeMatch = fix;
                return nativeMatch;
            }
            bool CanFinishFirstBatch(List<MapHit> first)
            {
                if (recheck != null) return false;
                // 几何上有多个解时，只允许同一落点的上下层经本帧独立核实后省去远处场景。
                if (first.Count > 1)
                    return provisional == null && HasDistinctLayerLead(crop, pixels, first, leading, shouldStop);
                // 仅靠旧位置进入首轮的候选不能截断本帧的全局竞争。
                var (id, match) = first[0];
                if (id != leading && (id == activeMapId || nearby.Contains(id))) return false;
                // 同一帧已有另一份裁切待复核，直接完成剩余竞争，避免再提取一遍原像素。
                if (match.Supplemental && provisional != null) return false;
                return match.Supplemental ? VerifyNative(id, match) is { Inliers: >= 18 } : match.Inliers >= 18;
            }

            tick = Stopwatch.GetTimestamp();
            var batch = CompareBatch(query, order, candidate == hint && scale == 1 && channel == MinimapChannel.Gray ? previous : null,
                shouldStop, CanFinishFirstBatch, times);
            geometryMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            if (batch == null || shouldStop?.Invoke() == true) return Result("expired");
            var (testedCount, hits, wait) = batch.Value;
            lockWaitMs += wait;
            for (var i = 0; i < testedCount; i++) checkedMaps.Add(ids[i]);
            // 放大 HUD 只在增强的原像素查询补查分块，避免每种尺度都建局部索引。
            if (hits.Count == 0 && recoverTerrain && (Math.Min(crop.Width, crop.Height) < 256 || enhanceContrast))
            {
                foreach (var id in regions.Select(r => r.MapId).Distinct().Take(2))
                {
                    if (shouldStop?.Invoke() == true) return Result("expired");
                    var areas = regions.Where(r => r.MapId == id && r.Landmarks >= 5).ToArray();
                    if (areas.Length == 0) continue;
                    tick = Stopwatch.GetTimestamp();
                    var retry = CompareCandidate(id, query, shouldStop, areas);
                    geometryMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                    lockWaitMs += retry.LockWaitMs;
                    if (!retry.Searched || shouldStop?.Invoke() == true) return Result("expired");
                    if (retry.Match is { } regionalHit) hits.Add(new(id, regionalHit));
                }
            }
            var tested = new HashSet<string>(ids.Take(testedCount), StringComparer.Ordinal);
            bool CompareExtra(IEnumerable<string> extraIds)
            {
                var startedExtra = Stopwatch.GetTimestamp();
                foreach (var id in extraIds)
                {
                    var extra = CompareCandidate(id, query, shouldStop, []);
                    if (!extra.Searched || shouldStop?.Invoke() == true) return false;
                    tested.Add(id);
                    checkedMaps.Add(id);
                    lockWaitMs += extra.LockWaitMs;
                    if (extra.Match is { } extraHit) hits.Add(new(id, extraHit));
                }
                geometryMs += Stopwatch.GetElapsedTime(startedExtra).TotalMilliseconds;
                return true;
            }
            var alignedOnly = hits.Count == 0 && query.CollectScale;
            if (alignedOnly && spatial != null && votes.Count > 0)
            {
                if (shouldStop?.Invoke() == true) return Result("expired");
                tick = Stopwatch.GetTimestamp();
                var aligned = AlignedLayers(query, spatial.Aligned);
                voteMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                if (!CompareExtra(aligned.Where(id => !tested.Contains(id)))) return Result("expired");
            }
            // 传送时按本帧最强解重新找覆盖该地点的图层，即使上一次在另一个地区。
            if (hits.Count != 0)
            {
                var leader = hits.MaxBy(h => h.Match.Inliers);
                var here = leader.Match.Location with { MapId = leader.Id };
                if (!CompareExtra(_layers.Near(here, currentFix: true).Where(id => !tested.Contains(id)).Take(6)))
                    return Result("expired");
            }
            void Report(List<MapLayerComparison>? layers)
            {
                compared?.Invoke(new(candidate, scale, [.. tested])
                {
                    Layers = layers, Enhanced = enhanceContrast, UsedChroma = useChroma, RawPoints = query.RawPoints.Length,
                    Channel = channel, FeatureWidth = query.FeatureWidth, CombinedScales = hits.Any(h => h.Match.CombinedScales),
                    FirstBatchSize = firstCount, DeferredMaps = ids.Count(id => !tested.Contains(id)),
                    StrongestInliers = hits.Count == 0 ? 0 : hits.Max(h => h.Match.Inliers),
                    Supplemental = hits.Count > 0 && hits.All(h => h.Match.Supplemental),
                    CandidateMs = Enumerable.Range(0, testedCount).ToDictionary(i => ids[i], i => times![i]),
                    MaskedPoints = query.MaskedPoints.Length, ElapsedMs = Stopwatch.GetElapsedTime(cropStarted).TotalMilliseconds
                });
            }
            if (hits.Count == 0)
            {
                Report(null);
                return null;
            }
            tick = Stopwatch.GetTimestamp();
            List<MapLayerComparison>? layers = compared == null ? null : [];
            var winner = ChooseMap(crop, pixels, hits, shouldStop, layers, provisional?.MapId, out var passageLeader);
            var nextScale = alignedOnly && winner == null && passageLeader != null && provisional == null
                && hits.All(h => h.Match.Supplemental) ? new LayerRecheck(passageLeader, hits) : null;
            if (winner == null && hits.Count > 1 && scale <= 1 && !enhanceContrast && !fineDetail
                && VerifyLayerDetail(crop, pixels, candidate.Player, hits, shouldStop) is { } checkedHit)
            {
                winner = checkedHit;
                verifiedNative = true;
            }
            if (winner == null && hits.Count > 1 && !enhanceContrast && scale > 0 && crop.Channels() == 3
                && Math.Min(crop.Width, crop.Height) is >= 112 and <= 165 && Math.Max(crop.Width, crop.Height) <= 256
                && SurfaceContender(crop, pixels, hits, shouldStop) is { } contender)
            {
                enlarged = contrastRetry = true;
                winner = VerifySurfaceOverlap(crop, pixels, candidate.Player, hits, contender, shouldStop);
            }
            if (enhanceContrast && hits.Count >= 2 && crop.Channels() == 3 && crop.Width >= 112
                && (winner == null || winner.Value.Id == surface) && hits.All(h => h.Match.Supplemental))
                winner = RecheckWeakSurface(crop, pixels, candidate.Player, hits, winner, shouldStop, layers);
            if (winner is { } chosen && ConflictsWithSmallMap(crop, pixels, chosen, shouldStop, layers))
                winner = null;
            Report(layers);
            geometryMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            if (shouldStop?.Invoke() == true) return Result("expired");
            // 三倍图补查可能同时找回上下层共用的墙角。只有通道明暗指向同组唯一一层，
            // 几何还未分胜负时，才用同一裁切再做一次二倍全局检索。二倍图不会触发三倍补查。
            if (nextScale != null)
                return SearchCandidate(candidate, 2, enhanceContrast: true, recoverTerrain: true,
                    recheck: nextScale) ?? Result("ambiguous", ambiguous: true);
            if (recheck != null && !recheck.Confirms(winner?.Id, passageLeader, hits))
                return Result("ambiguous", ambiguous: true);
            if (winner is { } best)
            {
                if ((channel != MinimapChannel.Gray || targetWidth != 0) && best.Match.Inliers < 10) return null;
                var location = MinimapDetector.RefinePlayerPixel(crop, best.Match.Location);
                if (provisional?.Observation is { } earlier)
                {
                    var p = earlier.Location.ToMinimap(location.Position);
                    // 两个裁切可能分别以箭身包围盒和轮廓重心为锚点。对照同一原图像素的
                    // 投影，不能把两种箭心估计的差值算作地形位移。
                    var center = location.PlayerPixel ?? new(location.Width / 2d, location.Height / 2d);
                    var x = center.X + candidate.Region.X - earlier.Region.X;
                    var y = center.Y + candidate.Region.Y - earlier.Region.Y;
                    var first = earlier.Location.PlayerPixel ?? new(earlier.Region.Width / 2d, earlier.Region.Height / 2d);
                    var tolerance = Math.Max(8, Math.Min(location.Width, location.Height) * .035);
                    if (provisional.MapId != best.Id || Math.Abs(x - first.X) > tolerance || Math.Abs(y - first.Y) > tolerance
                        || (p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y) > 64)
                        return Result("ambiguous", ambiguous: true);
                }
                var preference = MinimapRetry.ForNextFrame(scale, enhanceContrast, channel, targetWidth, best.Match.CombinedScales);
                var result = Result(null, new(candidate.Region, location) { PreferredRetry = preference }, best.Id);
                if (!best.Match.Supplemental || provisional != null || recheck != null) return result;
                if (hits.Count == 1)
                {
                    tick = Stopwatch.GetTimestamp();
                    var native = VerifyNative(best.Id, best.Match);
                    geometryMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                    if (shouldStop?.Invoke() == true) return Result("expired");
                    if (native is { } check)
                    {
                        verifiedNative = true;
                        return Result(null, new(candidate.Region, check.Location with { PlayerPixel = location.PlayerPixel }), best.Id);
                    }
                }
                // 放大图或缩小图的补充几何只能作为后续原像素核验的候选。
                // 内点少于 9 时，重复纹理很容易在压缩小地图中形成假解，
                // 即使整帧搜索已经结束也不能把它作为最终位置返回。
                if (best.Match.Inliers >= 9) provisional ??= result;
                else if (candidate.Region == detailedRegion) detailedRegion = null;
                return null;
            }
            // 同一玩家的备选裁切尺寸只用于找回小地图，不能覆盖已发现的场景冲突。
            return Result("ambiguous", ambiguous: true);
        }

        if (frame.Empty() || Math.Min(frame.Width, frame.Height) < 64 && !MinimapDetector.IsTinyCrop(frame.Size()))
            return Result("region");
        if (shouldStop?.Invoke() == true) return Result("expired");
        MinimapCandidate? small = null;
        MinimapCandidate? lowContrast = null;
        var triedHudTerrain = false;
        var rimStart = Stopwatch.GetTimestamp();
        if (automaticRegion && MinimapDetector.IsFullMap(frame))
        {
            rimMs = Stopwatch.GetElapsedTime(rimStart).TotalMilliseconds;
            return Result("full_map");
        }
        var gameRim = automaticRegion && UseHudRim ? MinimapDetector.FindGameHud(frame) : null;
        if (gameRim != null && !MinimapDetector.IsGameHudCandidate(gameRim, frame.Width, frame.Height)) gameRim = null;
        if (!gameHud && gameRim != null && gameRim.Region.Width < frame.Height * .15) gameRim = null;
        // 厚边框的内圈容易截掉区分相邻层的通道。先用两侧都有暗边的亮圈定准
        // 圆心和半径，再让所有候选层比较同一份地形，不用第二次裁切推翻冲突。
        if (gameRim != null && MinimapDetector.RefineBrightRim(frame, gameRim) is { } exact
            && MinimapDetector.IsGameHudCandidate(exact, frame.Width, frame.Height)) gameRim = exact;
        var nativeRim = gameRim != null && Math.Min(gameRim.Region.Width, gameRim.Region.Height) < MagnifiedGameHudSide;
        if (nativeRim && gameRim != null)
        {
            rimMs = Stopwatch.GetElapsedTime(rimStart).TotalMilliseconds;
            if (Math.Min(gameRim.Region.Width, gameRim.Region.Height) >= 256)
            {
                gamePreview = gameRim.Region;
                if (SearchCandidate(gameRim, -2, recoverTerrain: true) is { } preview) return preview;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            }
            if (SearchCandidate(gameRim, 1, recoverTerrain: true) is { } native) return native;
            // 实测箭心和圆周已有地形支持，所有竞争图与落点邻层均已复核。保留这份
            // 候选给下一张新图确认，避免增强同一帧或以远处特效为箭心再搜一次。
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            rimStart = Stopwatch.GetTimestamp();
        }
        // 小图标也会满足部分圆周条件，没有地形支持时仍给大 HUD 独立的机会。
        var large = automaticRegion && UseHudRim && (gameRim == null || gameRim.Region.Width < frame.Height * .14)
            ? MinimapDetector.FindLargeHud(frame) : null;
        if (large != null && gameHud && !MinimapDetector.IsGameHudCandidate(large, frame.Width, frame.Height)) large = null;
        if (large != null)
        {
            rimMs += Stopwatch.GetElapsedTime(rimStart).TotalMilliseconds;
            if (SearchCandidate(large, -2, recoverTerrain: true) is { } fast) return fast;
            if (provisional != null) gameRim = null;
            rimStart = Stopwatch.GetTimestamp();
        }
        // 正常箭身、实测外圈和地形已经同时指向放大的 HUD。直接寻找这个尺度的第二个
        // 圆弧，避免把建筑内圈当作缩小地图，对同一箭心再猜多个半径。
        var rim = gameRim ?? (automaticRegion && UseHudRim ? MinimapDetector.FindHudByRim(frame, largeOnly: provisional != null) : null);
        rimMs += Stopwatch.GetElapsedTime(rimStart).TotalMilliseconds;
        if (rim != null && gameHud && !MinimapDetector.IsGameHudCandidate(rim, frame.Width, frame.Height)) rim = null;
        if (rim == null && provisional != null) rim = large;
        // 同一箭心周围有两圈边缘时，内圈常是环形建筑。先用实测外圈复核，
        // 避免从内墙再次推测多个尺寸，把同一张小地图反复送去全图搜索。
        static bool InsideHud(MinimapCandidate inner, MinimapCandidate outer) =>
            inner.Region.Width <= outer.Region.Width * .65
            && Math.Abs(outer.Player.X + outer.Region.X - inner.Player.X - inner.Region.X) <= outer.Region.Width * .05
            && Math.Abs(outer.Player.Y + outer.Region.Y - inner.Player.Y - inner.Region.Y) <= outer.Region.Height * .05;
        if (large != null && rim != null && InsideHud(rim, large))
            rim = large;
        var largeRim = rim != null && !(nativeRim && rim == gameRim)
            && Math.Min(rim.Region.Width, rim.Region.Height) >= 256;
        if (rim != null && !largeRim && (gameHud || MapLocator.CanEnlarge(rim.Region.Size)))
        {
            // 原生小 HUD 也先尝试实测圆弧，避免在相同箭心反复猜尺寸。失败仍保留原候选。
            if (rim != gameRim && SearchCandidate(rim, 1, recoverTerrain: true) is { } compact) return compact;
            if (rim != gameRim && provisional == null && MinimapDetector.RefineBrightRim(frame, rim) is { } refined
                && MapLocator.CanEnlarge(refined.Region.Size)
                && (!gameHud || MinimapDetector.IsGameHudCandidate(refined, frame.Width, frame.Height)))
            {
                enlarged = true;
                if (SearchCandidate(refined, 2) is { } detail) return detail;
            }
        }
        // 箭头紧贴白标时，普通圆检测可能只看到内圈。在按箭身大小猜半径前，
        // 先用能同时核实尾凹口和外圈的候选，给它与普通放大 HUD 相同的两级检查。
        var recovered = automaticRegion && !largeRim && gameRim == null ? MinimapDetector.FindHudRecoveryCandidate(frame) : null;
        // 后面还会以原尺寸或放大两倍重试同一裁切。游戏整窗的范围限制适用于所有重试。
        if (recovered != null && gameHud && !MinimapDetector.IsGameHudCandidate(recovered, frame.Width, frame.Height))
            recovered = null;
        if (recovered != null && Math.Min(recovered.Region.Width, recovered.Region.Height) >= 256
            && (rim == null || InsideHud(rim, recovered)))
        {
            rim = recovered;
            largeRim = true;
        }
        if (!largeRim && rim != null && provisional == null && MinimapDetector.FindOuterHud(frame, rim) is { } outer
            && Math.Min(outer.Region.Width, outer.Region.Height) >= 256 && InsideHud(rim, outer)
            && (!gameHud || MinimapDetector.IsGameHudCandidate(outer, frame.Width, frame.Height)))
        {
            rim = outer;
            largeRim = true;
        }
        if (largeRim && rim != null)
        {
            var samePlayer = large != null && provisional == null && previous == null && activeMapId == null
                && Math.Abs(large.Player.X + large.Region.X - rim.Player.X - rim.Region.X) < large.Region.Width * .02
                && Math.Abs(large.Player.Y + large.Region.Y - rim.Player.Y - rim.Region.Y) < large.Region.Height * .02;
            // 两次圆弧测量指向同一箭心，且第一次的原图可完整采样、去标后仍有半份样本时，
            // 第二次先查原像素，避免缺图地区反复用同样的缩小图匹配全部场景。
            if (samePlayer && denseReduced && large != null
                && Math.Abs(large.Region.Width - rim.Region.Width) < large.Region.Width * .05
                && Math.Abs(large.Region.Height - rim.Region.Height) < large.Region.Height * .05)
                equivalentReducedRegion = rim.Region;
            // 首次缩小后地标稀少且未给出任何位置时，另一张近似裁切易丢失同一批细节。
            // 优先用原像素增强对比度，失败再补回第二次缩小查询。
            var enhanceFirst = samePlayer && sparseReduced && large != null
                && Math.Abs(large.Region.Width - rim.Region.Width) < large.Region.Width * .12;
            if (equivalentReducedRegion == null && !enhanceFirst
                && SearchCandidate(rim, -2, recoverTerrain: true) is { } fast) return fast;
            // 缩小后连一次常规抽样都凑不齐的地形，先查局部对比度和颜色细节。
            // 失败仍要用原始灰度复核，普通画面保留较便宜的原像素查询优先。
            if (sparseReduced && provisional == null)
            {
                contrastRetry = true;
                if (SearchCandidate(rim, 1, enhanceContrast: true, recoverTerrain: true) is { } enhanced) return enhanced;
                if (enhanceFirst && SearchCandidate(rim, -2, recoverTerrain: true) is { } reducedRetry) return reducedRetry;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            }
            if (SearchCandidate(rim, 1, recoverTerrain: true) is { } native) return native;
            if (equivalentReducedRegion != null && detailedRegion == null
                && SearchCandidate(rim, -2, recoverTerrain: true) is { } reduced) return reduced;
            if (!contrastRetry && provisional == null && detailedRegion != rim.Region)
            {
                contrastRetry = true;
                if (SearchCandidate(rim, 1, enhanceContrast: true, recoverTerrain: true) is { } enhanced) return enhanced;
            }
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        // 上一张图在原大小找不到地形时，新图先查曾成功的处理方式。仍要重新取点、
        // 全图投票和核对新落点，失败再试原图。可重叠楼层继续优先用原始纹理。
        if (hint != null && previous != null && preferredRetry is { } retry
            && retry.Supports(hint.Region.Size) && (retry.Channel == MinimapChannel.Gray || frame.Channels() == 3)
            && !HasCompetingLayer(previous, appearanceChanged: true))
        {
            enlarged = retry.Scale > 1;
            contrastRetry = retry.Enhanced;
            if (SearchCandidate(hint, retry.Scale, enhanceContrast: retry.Enhanced, recoverTerrain: retry.Enhanced,
                channel: retry.Channel, targetWidth: retry.TargetWidth) is { } verified)
                return verified;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        if (hint != null && Math.Min(hint.Region.Width, hint.Region.Height) >= 256
            && SearchCandidate(hint, -2, recoverTerrain: true) is { } quick) return quick;
        // 游戏整窗中，霍夫圆与从箭心向外测得的边缘都相符时，保留实测尺寸和
        // 放大复查，省去同一箭身按固定倍数猜半径。手动选区和其他圆心仍独立处理。
        var measured = largeRim || gameRim != null || (gameHud && rim != null && provisional == null
            && MinimapDetector.HasHudRim(frame, rim.Region, rim.Player, requireRadial: true)) ? rim : null;
        // 所有常规圆周都失败后，优先核对带有实测圆环的微小箭身。已有圆周时，
        // 另一处的图标也必须有独立圆环，不能按图标大小猜多个半径反复全图检索。
        MinimapCandidate? compressed = null;
        var checkedCompressed = automaticRegion && UseHudRim && gameRim == null && large == null && recovered == null && rim == null;
        if (checkedCompressed)
        {
            rimStart = Stopwatch.GetTimestamp();
            compressed = MinimapDetector.FindCompressedHud(frame);
            rimMs += Stopwatch.GetElapsedTime(rimStart).TotalMilliseconds;
            if (gameHud && compressed != null && MinimapDetector.IsTinyCrop(compressed.Region.Size))
            {
                measured = compressed;
                enlarged = contrastRetry = true;
                if (SearchCandidate(compressed, 3, enhanceContrast: true, recoverTerrain: true) is { } exactSmall)
                    return exactSmall;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            }
        }
        foreach (var candidate in hint == null ? SearchRegions(frame, automaticRegion, gameHud, () => sawArrow = true, measured) : [hint])
        {
            if (small == null && MapLocator.CanEnlarge(candidate.Region.Size)) small = candidate;
            var side = Math.Min(candidate.Region.Width, candidate.Region.Height);
            if (side >= 256 && lowContrast == null
                && (!automaticRegion || MinimapDetector.IsGameHudCandidate(candidate, frame.Width, frame.Height)))
                lowContrast = candidate;
            if (side < 96) continue;
            var recoverTerrain = !triedHudTerrain && (!automaticRegion
                || MinimapDetector.IsGameHudCandidate(candidate, frame.Width, frame.Height));
            triedHudTerrain |= recoverTerrain;
            // 传送后通常还在使用已锁定的大选区。与整帧检测到的大 HUD 一样，先缩回
            // 地标的常见尺度。旧位置只触发这个顺序，不能限制本帧的地图或位置。
            if (!automaticRegion && hint == null && previous != null && side >= 256
                && SearchCandidate(candidate, -2, recoverTerrain: true) is { } arrival) return arrival;
            if (SearchCandidate(candidate, 1, recoverTerrain: recoverTerrain) is { } result) return result;
        }

        if (shouldStop?.Invoke() == true) return Result("expired");
        if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        if (rim != null)
        {
            evidence = rim;
            if (SearchCandidate(rim, 1, recoverTerrain: true) is { } byRim) return byRim;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            if (MapLocator.CanEnlarge(rim.Region.Size)) small = rim;
            else lowContrast = rim;
        }
        if (!largeRim && recovered != null)
        {
            if (recovered.Region != small?.Region
                && SearchCandidate(recovered, 1, recoverTerrain: true) is { } result) return result;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            if (MapLocator.CanEnlarge(recovered.Region.Size)) small = recovered;
            else lowContrast = recovered;
        }
        if (compressed != null)
        {
            small = compressed;
            if (compressed.Region.Width >= 96 && SearchCandidate(compressed, 1, recoverTerrain: true) is { } native)
                return native;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        // 大号青色特效也可能带圆环。首轮无地形支持时，先检查左上方独立的小圆周，
        // 再为大圆环的同一裁切反复增强。小圆心须在大圆心左上，且有轴向分离。
        // 历史选区、裁过的输入或有楼层冲突的帧不走这一分支。
        if (automaticRegion && gameHud && UseHudRim && hint == null && !checkedCompressed
            && evidence is { Region.Width: >= 112 } wrongSize && shouldStop?.Invoke() != true
            && MinimapDetector.FindCompressedHud(frame) is { } other
            && other.Region.X + other.Player.X < wrongSize.Region.X + wrongSize.Player.X
            && other.Region.Bottom <= wrongSize.Region.Y + wrongSize.Player.Y
            && (other.Region.Right <= wrongSize.Region.X + wrongSize.Player.X || other.Region.Bottom <= wrongSize.Region.Top)
            && MinimapDetector.IsGameHudCandidate(other, frame.Width, frame.Height))
        {
            enlarged = contrastRetry = true;
            var tiny = MinimapDetector.IsTinyCrop(other.Region.Size);
            if (SearchCandidate(other, tiny ? 3 : 2, enhanceContrast: true, recoverTerrain: true) is { } compact)
                return compact;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            if (tiny && SearchCandidate(other, 2, enhanceContrast: true, recoverTerrain: true) is { } detail)
                return detail;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        // 只有实测圆周或已锁定选区可用色差补查。大一些的输入只查地标稀少、
        // 两个强通道接近的地形。很小的输入放大后再查，排除没有色差的灰图。
        var measuredCrop = gameRim ?? compressed ?? hint ?? (!automaticRegion && previous != null ? small ?? evidence : null);
        var color = measuredCrop == null || frame.Channels() != 3 ? default : MeasureColor(frame, measuredCrop.Region);
        MapSearchResult? SearchChroma(MinimapCandidate target)
        {
            if (triedChroma || frame.Channels() != 3 || target != measuredCrop || target.Region.Width >= MagnifiedGameHudSide) return null;
            contrastRetry = true;
            var match = SearchCandidate(target, 1, enhanceContrast: true, recoverTerrain: true, channel: MinimapChannel.Chroma);
            return match ?? (provisional == null ? null : Result(null, provisional.Observation, provisional.MapId));
        }
        // 灰度地标缺失，或者去标后颜色边界仍丰富时，先做一次固定宽度的色差检索。
        // 低色差且地标充足时保留常规查询顺序，不再追加近似灰图。
        if (measuredCrop is { Region.Width: >= 112 and <= 256 } measuredColor
            && (measuredColor.Region == sparseTerrain && !color.Dominant && !color.Neutral
                || gameHud && color.Rich && measuredColor.Region.Width <= 160 && measuredColor.Region != sparseSmall)
            && SearchChroma(measuredColor) is { } colorHit) return colorHit;
        if (measuredCrop is { Region.Width: > 256 } larger && larger.Region == sparseTerrain
            && !color.Neutral && !color.Dominant && SearchChroma(larger) is { } largeColor) return largeColor;
        if (gameHud && measuredCrop is { } weakCrop && weakCrop.Region == sparseTerrain)
        {
            var side = weakCrop.Region.Width;
            if (side is > 160 and <= 256 && color.Warm)
            {
                enlarged = contrastRetry = true;
                if (SearchCandidate(weakCrop, 2, enhanceContrast: true, recoverTerrain: true, channel: MinimapChannel.Red)
                    is { } sand) return sand;
            }
            else if (side is >= 112 and <= 256 && triedChroma && !color.Dominant)
            {
                contrastRetry = true;
                if (SearchCandidate(weakCrop, 1, enhanceContrast: true, recoverTerrain: true, channel: MinimapChannel.GreenContrast)
                    is { } fine) return fine;
            }
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        if (lowContrast != null && detailedRegion != lowContrast.Region)
        {
            // 攻略编辑器常把小地图放大数倍，缩回采样尺度能抑制压缩块和描边。
            if (lowContrast.Region != rim?.Region && Math.Min(lowContrast.Region.Width, lowContrast.Region.Height) >= 256
                && SearchCandidate(lowContrast, -2, recoverTerrain: true) is { } reduced) return reduced;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            // 仅补查一个可信尺寸的裁切。增强后的特征仍需通过完整的底图竞争与位置验证。
            contrastRetry = true;
            if (SearchCandidate(lowContrast, 1, enhanceContrast: true, recoverTerrain: true) is { } result) return result;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        if (small == null && !sawRegion)
        {
            if (automaticRegion) small = MinimapDetector.FindEnlargedCandidate(frame, gameHud);
            else if (MapLocator.CanEnlarge(frame.Size())
                     && MapLocator.DetectArrow(frame, new(frame.Width / 2d, frame.Height / 2d), true)?.PixelCenter is { } player)
                small = new(new(0, 0, frame.Width, frame.Height), player, 0);
        }
        if (small != null)
        {
            enlarged = true;
            // 锁区后的输入已经裁过，无法再从整窗测圆。复核新帧或跨层重捕时，
            // 仍须在当前图里看见箭身，再用同一套小图地形检索，不能沿用旧层。
            var measuredSmall = small == measuredCrop;
            // 大片单色雾和沙地里的微弱色差容易在灰度化时消失。地标不足时
            // 优先增强颜色；有足够灰度细节的海岸和道路先查未增强的放大图。
            var sparse = small.Region == sparseSmall;
            var enhanceSmall = measuredSmall && (small.Region.Width < 112
                || sparse && color.Dominant);
            contrastRetry |= enhanceSmall;
            // 直径仅五十多像素时，三倍取点能保留更多细窄的通道。投影和楼层竞争仍使用
            // 原始尺寸，新帧仍须独立通过地形验证。失败再试通常的两倍尺度。
            var tiny = measuredSmall && MinimapDetector.IsTinyCrop(small.Region.Size);
            if (tiny)
            {
                if (SearchCandidate(small, 3, enhanceContrast: true, recoverTerrain: true) is { } detail) return detail;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            }
            if (SearchCandidate(small, 2, enhanceContrast: enhanceSmall, recoverTerrain: enhanceSmall) is { } result) return result;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            if (measuredSmall)
            {
                contrastRetry = true;
                // 常规放大仍缺地标时，先检查白色方位字与黑描边的影响，避免逐一试色。
                if (small.Region.Width < 96 && SearchCandidate(small, 2, enhanceContrast: true, recoverTerrain: true,
                    channel: MinimapChannel.MaskedGray) is { } clean) return clean;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
                // 暖色低纹理地图在固定二倍尺度上可能只留下等高线。对非标准尺寸的
                // 选区再按统一宽度取点，仍回原图坐标进行完整地图和邻层竞争。
                if (small.Region.Width is >= 112 and <= 160 && small.Region.Width * 2 != 256
                    && small.Region == sparseTerrain && color.Warm
                    && SearchCandidate(small, 2, enhanceContrast: true, recoverTerrain: true, targetWidth: 256)
                        is { } normalized) return normalized;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
                if (!tiny && SearchCandidate(small, enhanceSmall || sparse ? 2 : 1, enhanceContrast: !enhanceSmall,
                    recoverTerrain: !enhanceSmall) is { } detail) return detail;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
                // 常规色差查询优先于新增的扩圈，避免外圈建筑干扰已有解。
                if (small.Region.Width is > 56 and < 112
                    && !color.Neutral && SearchChroma(small) is { } colored) return colored;
                if (expandTiny == small.Region && small == compressed)
                {
                    var r = small.Region;
                    var edge = r.Width == MinimapDetector.MinimumTinySide ? 1 : 2;
                    if (r.X >= edge && r.Y >= edge && r.Right + edge <= frame.Width && r.Bottom + edge <= frame.Height)
                    {
                        // 原图仍有空间时补回外圈的 1～2 个像素，保持同一箭心。竞争图冲突已提前返回。
                        var wider = new MinimapCandidate(new(r.X - edge, r.Y - edge, r.Width + edge * 2, r.Height + edge * 2),
                            new(small.Player.X + edge, small.Player.Y + edge), small.Score);
                        if (SearchCandidate(wider, 3, enhanceContrast: true, recoverTerrain: true) is { } expanded)
                            return expanded;
                        if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
                    }
                }
                if (small.Region.Width <= 56
                    && !color.Neutral && SearchChroma(small) is { } colorDetail) return colorDetail;
            }
        }
        if (shouldStop?.Invoke() == true) return Result("expired");
        // 只在实测圆周、常规查询全部失败时补查独立的颜色边缘。地形和楼层复核始终读未改变的原图。
        if (sawVotes && measuredCrop is { } target && frame.Channels() == 3 && target.Region.Width < MagnifiedGameHudSide)
        {
            var side = target.Region.Width;
            var sparse = target.Region == sparseTerrain;
            if (side is >= 112 and <= 256 && (color.Rich || sparse)
                && SearchChroma(target) is { } chroma) return chroma;

            if (color.Band(target.Region.Size, sparse) is { } method && method.Supports(target.Region.Size))
            {
                enlarged |= method.Scale > 1;
                contrastRetry = true;
                if (SearchCandidate(target, method.Scale, enhanceContrast: true, recoverTerrain: true,
                    channel: method.Channel, targetWidth: method.TargetWidth) is { } detail) return detail;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            }
            // 两次取点都因缩放失去细小轮廓时，如果原图上仍有充足地标，可在
            // 二、三倍之间复核一次。只补已有实测箭心、圆周和完整去标样本的图。
            if (expandTiny == target.Region && target == compressed && side >= 60)
            {
                if (SearchCandidate(target, 2, enhanceContrast: true, recoverTerrain: true, targetWidth: 160)
                    is { } middle) return middle;
                if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            }
        }
        // 相邻帧的地标数可能刚好跨过抽样上限，使本帧改用原尺寸增强。
        // 有邻层时仍先用本帧的全部证据竞争。没有解也没有冲突，才在同一裁切
        // 补查上帧成功的增强二倍图。SearchCandidate 会跳过本帧已经试过的组合。
        if (sawVotes && hint != null && small == hint
            && preferredRetry is { Scale: 2, Enhanced: true, Channel: MinimapChannel.Gray, TargetWidth: 0 })
        {
            if (SearchCandidate(hint, 2, enhanceContrast: true, recoverTerrain: true) is { } verified) return verified;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        return Result(!sawRegion ? sawArrow ? "region" : "arrow" : sawVotes ? "terrain" : "candidates");
    }

    private readonly record struct TerrainColor(double Range, double Lead, double RedMinusBlue)
    {
        public bool Dominant => Lead >= 16;
        public bool Neutral => Range < 16;
        public bool Rich => Range >= 40;
        public bool Warm => RedMinusBlue >= 32;
        public bool Cool => RedMinusBlue <= -40;

        // 色差查询之外只选一个通道。雾和海面常吞掉灰度边缘，沙地偏红，
        // 去掉强主色后再将地标投回原像素，所有通道共用跨层验证。
        public MinimapRetry? Band(Size size, bool sparse)
        {
            var side = size.Width;
            if (MinimapDetector.IsTinyCrop(size))
                return Cool ? new(2, true, MinimapChannel.Red) : new(3, true, MinimapChannel.Green);
            if (side < 96 && Rich)
                return new(3, true, MinimapChannel.Green, Warm ? 256 : 0);
            if (side is > 160 and <= 256 && sparse && Warm)
                return new(2, true, MinimapChannel.Red);
            if (side is >= 112 and <= 256 && sparse)
                return new(1, true, MinimapChannel.GreenContrast);
            if (side is >= 112 and <= 256 && Cool)
                return new(2, true, MinimapChannel.Green, 320);
            if (side > 256 && Rich)
                return new(1, true, MinimapChannel.Green);
            return null;
        }
    }

    private static TerrainColor MeasureColor(Mat frame, Rect region)
    {
        if (frame.Channels() != 3) return default;
        using var crop = new Mat(frame, region);
        var color = Cv2.Mean(crop);
        var high = Math.Max(color.Val0, Math.Max(color.Val1, color.Val2));
        var low = Math.Min(color.Val0, Math.Min(color.Val1, color.Val2));
        var middle = color.Val0 + color.Val1 + color.Val2 - high - low;
        return new(high - low, high - middle, color.Val2 - color.Val0);
    }

    // 每批全部结束后按原顺序收集结果。失败或超时不使用已完成的部分结果。
    private (int Count, List<MapHit> Hits, double LockWaitMs)? CompareBatch(MapLocator.Query query,
        (string[] Ids, int FirstCount) order, MapLocation? localHint,
        Func<bool>? shouldStop, Func<List<MapHit>, bool> canFinish, double[]? times)
    {
        var (ids, firstCount) = order;
        var hits = new List<MapHit>();
        var lockWaitMs = 0d;
        var comparisons = new (bool Searched, MapLocator.GeometricMatch? Match, double LockWaitMs)[ids.Length];
        void CompareMap(int i)
        {
            if (shouldStop?.Invoke() == true) return;
            var start = times == null ? 0 : Stopwatch.GetTimestamp();
            var id = ids[i];
            // 同一建筑内切层时，单独缩小旧层的检索范围会抬高它的匹配率。只有
            // 超大场景需要临时邻域，分层图都按完整索引比较，避免偏向旧层。
            if (localHint != null && id == localHint.MapId && _wideScenes.Contains(id))
            {
                using var candidateMap = AcquireLocator(id);
                using var local = candidateMap.Value.CreateLocal(localHint);
                if (local?.Locate(query, out _) is { } fix && MapLocator.DistanceInImage(localHint, fix.Location) < 40)
                {
                    comparisons[i] = (true, fix, 0);
                    if (times != null) times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    return;
                }
            }
            comparisons[i] = CompareCandidate(id, query, shouldStop, []);
            if (times != null) times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        bool CompareRange(int start, int end)
        {
            var parallel = end - start > 1 && GeometryWorkers.MaxDegreeOfParallelism > 1;
            if (parallel) Parallel.For(start, end, GeometryWorkers, CompareMap);
            else for (var i = start; i < end; i++) CompareMap(i);
            double wait = 0;
            for (var i = start; i < end; i++)
            {
                var comparison = comparisons[i];
                if (!comparison.Searched) return false;
                wait = parallel ? Math.Max(wait, comparison.LockWaitMs) : wait + comparison.LockWaitMs;
                if (comparison.Match is { } hit) hits.Add(new(ids[i], hit));
            }
            lockWaitMs += wait;
            return shouldStop?.Invoke() != true;
        }

        if (!CompareRange(0, firstCount)) return null;
        if (firstCount == ids.Length || hits.Count > 0 && canFinish(hits))
            return (firstCount, hits, lockWaitMs);
        if (shouldStop?.Invoke() == true || !CompareRange(firstCount, ids.Length)) return null;
        return (ids.Length, hits, lockWaitMs);
    }

    private static bool SameFootprint(MapLocation reduced, MapLocation native)
    {
        // 比较箭心和两个相隔较远的点。只有箭心重合而朝向或比例不同的重复纹理不能通过。
        var center = reduced.PlayerPixel ?? new MapPoint(reduced.Width / 2d, reduced.Height / 2d);
        var radius = Math.Min(reduced.Width, reduced.Height) * .36;
        bool Agrees(MapPoint point)
        {
            var other = reduced.ToMinimap(native.ToAtlas(point));
            var x = other.X - point.X;
            var y = other.Y - point.Y;
            return x * x + y * y <= 16;
        }
        return Agrees(center) && Agrees(new(center.X + radius, center.Y)) && Agrees(new(center.X, center.Y + radius));
    }

    private (string[] Ids, int FirstCount) OrderCandidates(List<string> selected, string? leading,
        Dictionary<string, double> votes, RegionVote[] regions, string? activeMapId, string[] nearby)
    {
        var ids = selected.Distinct(StringComparer.Ordinal).ToArray();
        if (!UseSpatialVotes || !UseCandidatePriority || leading == null || ids.Length <= 4)
            return (ids, ids.Length);

        // 大场景的主图可能没有投票表。分散的近邻也会在许多图上凑出五票，
        // 所以同时看最集中的区域和总票数，保留与领先者相近的竞争图。
        var priority = new HashSet<string>(nearby, StringComparer.Ordinal) { BuiltInMapAssets.SurfaceMap.Id, leading };
        if (activeMapId != null) priority.Add(activeMapId);
        foreach (var region in regions)
        {
            if (region.Weight < regions[0].Weight * .75) break;
            if (region.Landmarks >= 5) priority.Add(region.MapId);
        }
        priority.UnionWith(_layers.Siblings(leading));
        if (_smallFamilies.TryGetValue(leading.Split('/')[0], out var group)) priority.UnionWith(group);
        foreach (var id in ids)
            if (votes.GetValueOrDefault(id) >= votes[leading] * .80) priority.Add(id);
        return (ids.OrderByDescending(priority.Contains).ToArray(), ids.Count(priority.Contains));
    }

    internal readonly record struct MapHit(string Id, MapLocator.GeometricMatch Match);

    internal sealed record LayerRecheck(string Leader, List<MapHit> Hits)
    {
        // 二倍图必须重新找齐三倍图上的每一个对手，且每层各自的投影吻合。
        // 不允许合并两个尺度的地标来凑够这次独立复核。
        public bool Confirms(string? winner, string? passageLeader, List<MapHit> current) =>
            winner == Leader && passageLeader == Leader && current.All(h => !h.Match.CombinedScales)
            && Hits.All(a => current.Any(b => a.Id == b.Id && SameFootprint(a.Match.Location, b.Match.Location)));
    }

    // 缩小或普通灰度图中只有一层通过严格几何、其他层仅有补查解时，仍要求当前原图
    // 独立验证同一落点及周围地形。旧位置、其他地点或未登记的分层不能解除冲突。
    private MapHit? VerifyLayerDetail(Mat crop, CropPixels pixels, MapPoint player, List<MapHit> hits, Func<bool>? shouldStop)
    {
        var best = hits.MaxBy(h => h.Match.Inliers);
        if (best.Match is not { Supplemental: false, Inliers: >= 12 }
            || hits.Any(h => h.Id != best.Id && !h.Match.Supplemental)) return null;
        var rivals = DistinctSiblings(crop, pixels, best, hits, requireLead: false, shouldStop);
        if (rivals.Length == 0) return null;
        using var detail = new MapLocator.Query(crop, player, fineDetail: true, pixels: pixels);
        var fix = CompareCandidate(best.Id, detail, shouldStop, []).Match;
        if (fix is not { Supplemental: false, Inliers: >= 12 } verified
            || !SameFootprint(best.Match.Location, verified.Location)) return null;
        foreach (var (layer, _) in rivals)
        {
            var comparison = CompareCandidate(layer.Id, detail, shouldStop, []);
            if (!comparison.Searched || comparison.Match is { } rival && !LeadsByGeometry(verified.Inliers, rival.Inliers))
                return null;
        }
        return new(best.Id, verified);
    }

    // 地表没有明暗图。当前分层必须领先，且地表和同组每个对手都独立解出同一地点。
    // 历史只负责提供候选，不能消除几何平局或解释登记位置偏差。
    private string? SurfaceContender(Mat crop, CropPixels pixels, List<MapHit> hits, Func<bool>? shouldStop)
    {
        var surface = BuiltInMapAssets.SurfaceMap.Id;
        var ground = hits.FirstOrDefault(h => h.Id == surface);
        if (ground.Id == null || hits.Any(h => h.Match.Supplemental)) return null;
        var top = hits.MaxBy(h => h.Match.Inliers);
        if (top.Match.Inliers < 18 || ground.Match.Inliers >= top.Match.Inliers
            || LeadsByGeometry(top.Match.Inliers, ground.Match.Inliers)
            || _resources[top.Id].Placement is not { GroupId.Length: > 0 } from) return null;
        var projections = _layers.ProjectFromSurface(ground.Match.Location).ToArray();
        foreach (var hit in hits)
        {
            if (hit.Id == surface) continue;
            if (_resources[hit.Id].Placement?.GroupId != from.GroupId
                || hit.Id != top.Id && !LeadsByGeometry(top.Match.Inliers, hit.Match.Inliers)
                || !projections.Any(p => p.Layer.Id == hit.Id && SameFootprint(p.Pose, hit.Match.Location))) return null;
        }
        if (shouldStop?.Invoke() == true) return null;
        var gray = pixels.Grayscale(crop);
        var icons = pixels.TerrainIcons(crop);
        return MeasureLayer(gray, icons, _resources[top.Id], top.Match.Location)
            is { CoverageScore: >= .70, ToneError: <= 12 } ? top.Id : null;
    }

    // 必须在增强后的同帧中重新找到所有对手，不能用某层丢失地标作为胜出依据。
    private MapHit? VerifySurfaceOverlap(Mat crop, CropPixels pixels, MapPoint player, List<MapHit> hits, string contender, Func<bool>? shouldStop)
    {
        if (shouldStop?.Invoke() == true) return null;
        using var detail = new MapLocator.Query(crop, player, 2, enhanceContrast: true, prepareBoth: true, pixels: pixels);
        detail.PrepareMasked();
        var verified = new List<MapHit>(hits.Count);
        foreach (var hit in hits)
        {
            var match = CompareCandidate(hit.Id, detail, shouldStop, []).Match;
            if (match is not { Supplemental: false } next || !SameFootprint(hit.Match.Location, next.Location))
                return null;
            verified.Add(new(hit.Id, next));
        }
        var best = verified.First(h => h.Id == contender);
        if (best.Match.Inliers < 18 || verified.Any(h => h.Id != contender && !LeadsByGeometry(best.Match.Inliers, h.Match.Inliers)))
            return null;
        return ChooseMap(crop, pixels, verified, shouldStop, null, null, out _)?.Id == contender ? best : null;
    }

    // 增强会把地表和地下共用的墙同时放大。两边都只有补查解时，地表的内点
    // 再多也不能推翻同一落点上吻合的原图明暗。投影只用于否决，不能充当地标。
    private MapHit? RecheckWeakSurface(Mat crop, CropPixels pixels, MapPoint player, List<MapHit> hits,
        MapHit? winner, Func<bool>? shouldStop, List<MapLayerComparison>? diagnostic)
    {
        var surface = hits.FirstOrDefault(h => h.Id == BuiltInMapAssets.SurfaceMap.Id);
        if (surface.Id == null) return winner;
        var gray = pixels.Grayscale(crop);
        var icons = pixels.TerrainIcons(crop);
        var projected = _layers.ProjectFromSurface(surface.Match.Location).ToArray();
        foreach (var (layer, pose) in projected)
        {
            if (shouldStop?.Invoke() == true) return null;
            var rival = hits.FirstOrDefault(h => h.Id == layer.Id);
            if (rival.Id == null || !SameFootprint(pose, rival.Match.Location)) continue;
            var terrain = MeasureLayer(gray, icons, layer, rival.Match.Location);
            if (terrain is not { CoverageScore: >= .50, ToneError: <= 14 }) continue;
            diagnostic?.Add(new(layer.Id, rival.Match.Inliers, true, terrain.Score, terrain.ToneError,
                false, false, terrain.CoverageScore));
            // 多个楼层有可能覆盖此处时保留冲突。仅允许唯一楼层同时得到两组独立
            // 几何证据及地形明暗的支持，且增强前的图像不能也指向地表。
            if (hits.Count != 2 || projected.Length != 1 || rival.Match.Inliers < 9
                || terrain is not { CoverageScore: >= .55, ToneError: <= 12 }) return null;
            // 使用普通 HUD 的地标宽度重新取点。大图上只有最低限度支持时保留原始细节。
            var native = crop.Width > 256 && rival.Match.Inliers < 10;
            using var detail = new MapLocator.Query(crop, player, native ? 1 : 2, recoverTerrain: true,
                prepareBoth: true, fineDetail: true, pixels: pixels, targetWidth: native ? 0 : 224);
            detail.PrepareMasked();
            detail.PrepareBytes();
            var check = CompareCandidate(rival.Id, detail, shouldStop, []).Match;
            if (check is not { Inliers: >= 9 } other || other.Inliers + rival.Match.Inliers < 19
                || !SameFootprint(rival.Match.Location, other.Location)
                || !SameFootprint(pose, other.Location)) return null;
            var ground = CompareCandidate(surface.Id, detail, shouldStop, []);
            return ground.Searched && ground.Match == null ? rival : null;
        }
        return winner;
    }

    private static bool LeadsByGeometry(int winner, int runnerUp) =>
        winner - runnerUp >= 6 && winner >= runnerUp * 1.3;

    // 单一地点在相邻层也常能匹配几十个共用的墙角。只有全局投票和严格几何
    // 共同领先、其他解都能按登记原点投到这个地点，才检查本帧是否能明确分层。
    // 这里只决定是否继续检索远处场景。随后仍要独立补查落点附近的图层并裁决。
    private bool HasDistinctLayerLead(Mat crop, CropPixels pixels, List<MapHit> hits, string? leading, Func<bool>? shouldStop)
    {
        var best = hits.MaxBy(h => h.Match.Inliers);
        return best.Id == leading && best.Match is { Supplemental: false, Inliers: >= 18 }
            && DistinctSiblings(crop, pixels, best, hits, requireLead: true, shouldStop).Length != 0;
    }

    // 只比较已登记且投影到同一地点的相邻层。提前结束全图搜索时几何和纹理都必须领先。
    // 复核冲突时先检查覆盖和明暗差异，调用方仍须回到原图上逐层重做几何检索。
    private (MapAsset Layer, MapLocation Pose)[] DistinctSiblings(Mat crop, CropPixels pixels, MapHit best, List<MapHit> hits,
        bool requireLead, Func<bool>? shouldStop)
    {
        if (crop.Channels() != 3 || _resources[best.Id].Placement == null) return [];
        var siblings = _layers.ProjectSiblings(best.Id, best.Match.Location).Take(7).ToArray();
        if (siblings.Length is 0 or > 6) return [];
        foreach (var other in hits)
        {
            if (other.Id == best.Id) continue;
            if (requireLead && !LeadsByGeometry(best.Match.Inliers, other.Match.Inliers)
                || !siblings.Any(s => s.Layer.Id == other.Id && SameFootprint(s.Pose, other.Match.Location))) return [];
        }
        if (shouldStop?.Invoke() == true) return [];
        var gray = pixels.Grayscale(crop);
        var icons = pixels.TerrainIcons(crop);
        var current = MeasureLayer(gray, icons, _resources[best.Id], best.Match.Location);
        if (current is not { Score: >= .60, ToneError: <= 14 }
            || requireLead && current is not { Score: >= .75, CoverageScore: >= .70 }) return [];
        foreach (var (layer, pose) in siblings)
        {
            if (shouldStop?.Invoke() == true) return [];
            var other = MeasureLayer(gray, icons, layer, pose);
            if (other == null || !double.IsFinite(other.ToneError) || other.ToneError < 24
                || (requireLead ? current.Score - other.Score < .10 : current.CoverageScore - other.CoverageScore < .18)
                || !MapTerrainContrast.DistinctAcrossCells(current, other)) return [];
        }
        return siblings;
    }

    private MapTerrainContrast.Evidence? MeasureLayer(Mat gray, Mat icons, MapAsset layer, MapLocation pose)
    {
        if (layer.TerrainContrastPath is not { } path) return null;
        using var reference = _terrain.Acquire(path);
        return MapTerrainContrast.Measure(gray, icons, pose, layer, reference.Value);
    }

    // 平行边缘也可能凑成几何补查解。只在当前层自身的纹理和明暗都与原图明显
    // 不符时排除它。邻层也很相似只能说明有冲突，不能因此让无明暗图的地表胜出。
    private static bool ContradictedByTerrain(MapHit hit, MapTerrainContrast.Evidence? terrain) =>
        hit.Match.Supplemental && terrain != null && double.IsFinite(terrain.ToneError)
        && (terrain is { Score: < .25, ToneError: >= 24 } || MapTerrainContrast.ContradictsPassages(terrain));

    // 小图上地表和地下可能只剩相同的墙角。落点附近的楼层即使未单独凑够
    // 地标，仍然可以否决地表解。反向投影只能指出冲突，不能直接选定地下层。
    private bool ConflictsWithSmallMap(Mat crop, CropPixels pixels, MapHit hit, Func<bool>? shouldStop, List<MapLayerComparison>? diagnostic)
    {
        if (crop.Channels() != 3 || crop.Width >= 112) return false;
        var asset = _resources[hit.Id];
        if (hit.Match.Supplemental && MinimapDetector.IsTinyCrop(crop.Size()) && asset.TerrainContrastPath != null)
        {
            // 散布在圆弧上的锯齿也可能支持同一个变换。极小选区的补查解还须得到
            // 圆内明暗支持。有配准表的分层另外要求通道的绝对亮度相符。
            var gray = pixels.Grayscale(crop);
            var icons = pixels.TerrainIcons(crop);
            var terrain = MeasureLayer(gray, icons, asset, hit.Match.Location);
            if (terrain == null) return true;
            if (diagnostic != null && !diagnostic.Any(d => d.Id == hit.Id))
                diagnostic.Add(new(hit.Id, hit.Match.Inliers, true, terrain.Score,
                    double.IsFinite(terrain.ToneError) ? terrain.ToneError : null, false, false, terrain.CoverageScore));
            return terrain.Score < .20 || asset.Placement != null
                && (terrain.Score < .40 || double.IsFinite(terrain.ToneError) && terrain.ToneError >= 28);
        }
        if (hit.Id == BuiltInMapAssets.SurfaceMap.Id)
        {
            var layers = _layers.ProjectFromSurface(hit.Match.Location).ToArray();
            if (layers.Length == 0) return false;
            var gray = pixels.Grayscale(crop);
            var icons = pixels.TerrainIcons(crop);
            foreach (var (layer, pose) in layers)
            {
                if (shouldStop?.Invoke() == true) return true;
                var other = MeasureLayer(gray, icons, layer, pose);
                if (other == null || !double.IsFinite(other.ToneError)) continue;
                diagnostic?.Add(new(layer.Id, 0, false, other.Score, other.ToneError, false, false, other.CoverageScore));
                if (other is { Score: >= .30, ToneError: <= 16 }) return true;
            }
        }
        return false;
    }

    private bool ConflictsWithSibling(Mat crop, CropPixels pixels, MapHit hit, Func<bool>? shouldStop, List<MapLayerComparison>? diagnostic)
    {
        var layer = _resources[hit.Id];
        if (layer.Placement == null || layer.TerrainContrastPath == null || crop.Channels() != 3) return false;
        var nearby = _layers.ProjectSiblings(hit.Id, hit.Match.Location).Take(6).ToArray();
        if (nearby.Length == 0 && !hit.Match.Supplemental) return false;
        var gray = pixels.Grayscale(crop);
        var icons = pixels.TerrainIcons(crop);
        var current = MeasureLayer(gray, icons, layer, hit.Match.Location);
        if (current == null || !double.IsFinite(current.ToneError)
            || !hit.Match.Supplemental && current.ToneError <= 14) return false;
        diagnostic?.Add(new(hit.Id, hit.Match.Inliers, hit.Match.Supplemental, current.Score, current.ToneError, false, false));
        if (ContradictedByTerrain(hit, current)) return true;
        foreach (var (sibling, pose) in nearby)
        {
            if (shouldStop?.Invoke() == true) return true;
            var other = MeasureLayer(gray, icons, sibling, pose);
            if (other == null || !double.IsFinite(other.ToneError)) continue;
            var clear = MapTerrainContrast.MatchesPassages(other, current);
            diagnostic?.Add(new(sibling.Id, 0, false, other.Score, other.ToneError, clear,
                MapTerrainContrast.DistinctAcrossCells(other, current)));
            // 裁边和像素舍入会稍微降低投影的细节分，明暗一致且轮廓相近就不能信任唯一几何解。
            if (clear && (other.Score >= .60 && other.Score >= current.Score - .04
                || current.ToneError >= 28 && other.Score >= .40)) return true;
            // 小裁切可能只剩共用墙面。单个补查解需要通道明暗或多个分散区域来区分相似楼层。
            if (hit.Match.Supplemental && other.ToneError <= 14 && other.Score >= .60
                && other.Score >= current.Score - .04 && !MapTerrainContrast.MatchesPassages(current, other)
                && !MapTerrainContrast.DistinctAcrossCells(current, other)) return true;
        }
        return false;
    }

    // 弱地标得到两个相容的楼层解时，再用登记的楼层原点复核。每个对手的独立
    // 几何必须与投影一致，且本帧的通道明暗须胜过覆盖该点的所有同组异层。
    // 投影自身不能产生定位，缺少配准、候选过多或有同样吻合的图层时保留冲突。
    private bool VerifyRegisteredPassages(Mat gray, Mat icons, (MapHit Hit, MapTerrainContrast.Evidence Terrain)[] scores,
        Func<bool>? shouldStop)
    {
        var top = scores[0];
        if (!top.Hit.Match.Supplemental || top.Terrain.Score < .75) return false;
        var siblings = _layers.ProjectSiblings(top.Hit.Id, top.Hit.Match.Location).Take(7).ToArray();
        if (siblings.Length is 0 or > 6) return false;
        foreach (var rival in scores.Skip(1))
            if (!siblings.Any(s => s.Layer.Id == rival.Hit.Id && SameFootprint(s.Pose, rival.Hit.Match.Location)))
                return false;
        foreach (var (layer, pose) in siblings)
        {
            if (shouldStop?.Invoke() == true) return false;
            var other = MeasureLayer(gray, icons, layer, pose);
            if (other == null || top.Terrain.Score - other.Score < .06
                || !MapTerrainContrast.MatchesPassages(top.Terrain, other)) return false;
        }
        return true;
    }

    // 三层以上重叠时，小底图可能在共用区域得分很高，大底图也可能复用别层的墙。
    // 只允许同组、同一落点的严格几何解逐层举证，必须逐一分清每个对手。
    private bool SeparatesProjectedLayers((MapHit Hit, MapTerrainContrast.Evidence Terrain) candidate,
        (MapHit Hit, MapTerrainContrast.Evidence Terrain)[] scores)
    {
        if (scores.Length < 3 || candidate.Terrain.ToneError > 14) return false;
        var siblings = _layers.ProjectSiblings(candidate.Hit.Id, candidate.Hit.Match.Location).Take(7).ToArray();
        if (siblings.Length > 6 || siblings.Length != scores.Length - 1) return false;
        foreach (var other in scores)
        {
            if (other.Hit.Id == candidate.Hit.Id) continue;
            if (!siblings.Any(s => s.Layer.Id == other.Hit.Id && SameFootprint(s.Pose, other.Hit.Match.Location))
                || other.Terrain.CoverageScore > candidate.Terrain.CoverageScore
                || MapTerrainContrast.MatchesPassages(other.Terrain, candidate.Terrain)
                || MapTerrainContrast.DistinctAcrossCells(other.Terrain, candidate.Terrain)) return false;
            if (!MapTerrainContrast.MatchesPassages(candidate.Terrain, other.Terrain)
                && !LeadsByVisibleTerrain(candidate, other)) return false;
        }
        return true;
    }

    private bool LeadsByVisibleTerrain((MapHit Hit, MapTerrainContrast.Evidence Terrain) candidate,
        (MapHit Hit, MapTerrainContrast.Evidence Terrain) other)
    {
        if (candidate.Terrain.CoverageScore - other.Terrain.CoverageScore < .06) return false;
        if (MapTerrainContrast.DistinctAcrossCells(candidate.Terrain, other.Terrain)) return true;
        // 比较被裁掉的部分时，两张底图必须已独立定位在同一组楼层的同一地点。
        return _resources[candidate.Hit.Id].Placement is { } from
            && _resources[other.Hit.Id].Placement is { } to && from.GroupId == to.GroupId && from.Floor != to.Floor
            && SameFootprint(MapLayerIndex.Project(candidate.Hit.Match.Location, from, to), other.Hit.Match.Location)
            && MapTerrainContrast.MatchesUncoveredEdges(candidate.Terrain, other.Terrain)
            && !MapTerrainContrast.MatchesPassages(other.Terrain, candidate.Terrain)
            && !MapTerrainContrast.DistinctAcrossCells(other.Terrain, candidate.Terrain);
    }

    private MapHit? ChooseMap(Mat crop, CropPixels pixels, List<MapHit> hits, Func<bool>? shouldStop, List<MapLayerComparison>? diagnostic,
        string? sameFrameCandidate, out string? passageLeader)
    {
        passageLeader = null;
        // 同一走廊可能在别层也有轮廓。即使只有一层通过几何，也要排除亮暗明显反向的情况。
        if (hits.Count == 1) return ConflictsWithSibling(crop, pixels, hits[0], shouldStop, diagnostic) ? null : hits[0];
        // 地表没有明暗图，不能与分层图直接比得分。先排除被原图明确否决的补查解，
        // 避免平行边缘凑出的高票层在下面的纯几何分支中直接胜出。
        var gray = crop.Channels() == 3 ? pixels.Grayscale(crop) : null;
        var icons = gray == null ? null : pixels.TerrainIcons(crop);
        var evidence = new List<(MapHit Hit, MapTerrainContrast.Evidence Terrain)>();
        if (gray != null && icons != null && hits.Any(h => _resources[h.Id].TerrainContrastPath == null)
            && hits.Any(h => h.Match.Supplemental && _resources[h.Id] is { Placement: not null, TerrainContrastPath: not null }))
        {
            var remaining = new List<MapHit>();
            foreach (var hit in hits)
            {
                if (shouldStop?.Invoke() == true) return null;
                var layer = _resources[hit.Id];
                if (hit.Match.Supplemental && layer is { Placement: not null, TerrainContrastPath: not null }
                    && MeasureLayer(gray, icons, layer, hit.Match.Location) is { } terrain)
                {
                    if (ContradictedByTerrain(hit, terrain))
                    {
                        diagnostic?.Add(new(hit.Id, hit.Match.Inliers, true, terrain.Score, terrain.ToneError, false, false));
                        continue;
                    }
                    evidence.Add((hit, terrain));
                }
                remaining.Add(hit);
            }
            hits = remaining;
            if (hits.Count == 1) return hits[0];
        }
        var ranked = hits.OrderByDescending(x => x.Match.Inliers).ToArray();
        var best = ranked[0];
        var runnerUp = ranked[1].Match.Inliers;
        var clear = LeadsByGeometry(best.Match.Inliers, runnerUp)
            && (!best.Match.Supplemental || ranked.All(hit => hit.Match.Supplemental));
        // 地表和旧缓存可能没有纹理图。只有在几何上已明确胜过它们时，才可在剩余楼层间分胜负。
        var unscored = ranked.FirstOrDefault(h => _resources[h.Id].TerrainContrastPath == null);
        if (gray == null || icons == null || unscored.Id != null && (best.Match.Supplemental
            || !LeadsByGeometry(best.Match.Inliers, unscored.Match.Inliers)))
            return clear ? best : null;

        foreach (var hit in ranked)
        {
            if (shouldStop?.Invoke() == true) return null;
            if (_resources[hit.Id].TerrainContrastPath == null || evidence.Any(e => e.Hit.Id == hit.Id)) continue;
            var terrain = MeasureLayer(gray, icons, _resources[hit.Id], hit.Match.Location);
            if (terrain == null) return clear ? best : null;
            evidence.Add((hit, terrain));
        }
        if (evidence.Count < 2) return clear ? best : null;
        var scores = evidence.OrderByDescending(x => x.Terrain.Score).ToArray();
        var top = scores[0];
        if (diagnostic != null)
            foreach (var (hit, terrain) in scores)
                diagnostic.Add(new(hit.Id, hit.Match.Inliers, hit.Match.Supplemental, terrain.Score,
                    double.IsFinite(terrain.ToneError) ? terrain.ToneError : null,
                    scores.All(s => s.Hit.Id == hit.Id || MapTerrainContrast.MatchesPassages(terrain, s.Terrain)),
                    scores.All(s => s.Hit.Id == hit.Id || MapTerrainContrast.DistinctAcrossCells(terrain, s.Terrain)),
                    terrain.CoverageScore));
        // 只为独立尺度复核记录通道指向，不参与本轮几何裁决。
        if (unscored.Id == null && MinimapDetector.IsTinyCrop(crop.Size()) && top.Hit.Match.Inliers >= 9
            && top.Terrain.ToneError <= 14 && _resources[top.Hit.Id].Placement is { GroupId.Length: > 0 } origin
            && scores.Skip(1).All(other => _resources[other.Hit.Id].Placement is { } to
                && to.GroupId == origin.GroupId && to.Floor != origin.Floor
                && SameFootprint(MapLayerIndex.Project(top.Hit.Match.Location, origin, to), other.Hit.Match.Location)
                && MapTerrainContrast.MatchesPassages(top.Terrain, other.Terrain)))
            passageLeader = top.Hit.Id;

        // 不同图组也有同一地点的近似底图。小图分不出通道与细节时，
        // 不能依据两张底图保存的地标数量决定玩家所在层。
        if (Math.Min(crop.Width, crop.Height) < 112 && top.Terrain is { Score: >= .60, ToneError: <= 16 }
            && _resources[top.Hit.Id].Placement is { } from)
        {
            foreach (var rival in scores.Skip(1))
            {
                if (rival.Terrain is not { Score: >= .50, ToneError: <= 16 }
                    || _resources[rival.Hit.Id].Placement is not { } to || from.GroupId == to.GroupId) continue;
                if (SameFootprint(MapLayerIndex.Project(top.Hit.Match.Location, from, to), rival.Hit.Match.Location)
                    && !MapTerrainContrast.MatchesPassages(top.Terrain, rival.Terrain)
                    && !MapTerrainContrast.DistinctAcrossCells(top.Terrain, rival.Terrain)) return null;
            }
        }
        // 大小地图的采样比例不同，通道形状一致时高分辨率底图的几何内点往往更多。
        // 只给出经严格几何及所有竞争图上的明暗差异共同验证过的唯一解。
        if (!clear && unscored.Id == null)
        {
            foreach (var hit in scores)
            {
                if (hit.Terrain.Score < .62 || top.Terrain.Score - hit.Terrain.Score > .04) break;
                if (hit.Hit.Match is { Supplemental: false, Inliers: >= 12 }
                    && scores.All(rival => hit.Hit.Id == rival.Hit.Id
                        || MapTerrainContrast.MatchesPassages(hit.Terrain, rival.Terrain)))
                    return hit.Hit;
            }
        }
        var geometryLeader = scores.First(s => s.Hit.Id == best.Id);
        // 另一层即使只找到少量地标，也能从多处通道证明几何领先者
        // 对应的是一张明显过亮或过暗的底图。只否决旧解，不把少量地标提升为确认。
        if (geometryLeader.Terrain.ToneError >= 28
            && scores.Any(other => other.Hit.Id != best.Id && other.Terrain.Score >= .40
                && MapTerrainContrast.MatchesPassages(other.Terrain, geometryLeader.Terrain)))
        {
            if (top.Hit.Id == best.Id) return null;
            clear = false;
        }
        if (clear && top.Hit.Id != best.Id && top.Terrain.Score >= .65 && top.Terrain.ToneError <= 12
            && double.IsFinite(geometryLeader.Terrain.ToneError) && geometryLeader.Terrain.ToneError >= 24
            && geometryLeader.Terrain.Score < top.Terrain.Score - .04)
            clear = false;
        if (top.Terrain.Score < .70) return clear ? best : null;
        // 一张裁边较窄的图也能在共同区域里得到高分。仅当严格地标、包含可见边缘的
        // 相似度和多处分散的差异细节一致时，才消除这种平局。地图面积本身不参与评分。
        if (!clear)
        {
            foreach (var candidate in scores)
            {
                if (top.Terrain.Score - candidate.Terrain.Score > .04) break;
                if (candidate.Hit.Match is not { Supplemental: false, Inliers: >= 12 }
                    || candidate.Hit.Match.Inliers < .8 * best.Match.Inliers
                    || candidate.Terrain.CoverageScore < .70) continue;
                if (unscored.Id == null && scores.All(other => candidate.Hit.Id == other.Hit.Id
                        || LeadsByVisibleTerrain(candidate, other))) return candidate.Hit;
                // 地表没有明暗数据，候选自身必须在严格几何上先独立胜过地表。
                if ((unscored.Id == null || LeadsByGeometry(candidate.Hit.Match.Inliers, unscored.Match.Inliers))
                    && SeparatesProjectedLayers(candidate, scores))
                    return candidate.Hit;
            }
        }
        var gap = top.Terrain.Score - scores[1].Terrain.Score;
        if (unscored.Id != null && !LeadsByGeometry(top.Hit.Match.Inliers, unscored.Match.Inliers)) return null;
        // 多层共享的墙体可能让另一层的地标更多。只有细节和通道亮度在多个分区
        // 同时胜过每个对手时，才可推翻地标数量的排序。全是补查解时仍保留待复核状态。
        if (unscored.Id == null && gap >= .06
            && (top.Hit.Match is { Supplemental: false, Inliers: >= 12 }
                || top.Hit.Match.Inliers == best.Match.Inliers && ranked.All(h => h.Match.Supplemental))
            && scores.Skip(1).All(rival => MapTerrainContrast.MatchesPassages(top.Terrain, rival.Terrain))
            // 本帧另一裁切的独立胜出也可复核，调用方还会对照两次投影坐标。历史不能提供这份证据。
            && (scores.Skip(1).All(rival => MapTerrainContrast.DistinctAcrossCells(top.Terrain, rival.Terrain))
                || sameFrameCandidate == top.Hit.Id && top.Terrain.Score >= .75
                || VerifyRegisteredPassages(gray, icons, scores, shouldStop)))
            return top.Hit;
        var corroborated = top.Hit.Id == best.Id && best.Match.Inliers >= runnerUp * 1.1;
        // 同轮廓楼层只在严格几何、整体纹理和所有相近对手的差异区域都支持时解除冲突。
        var distinct = gap >= (corroborated ? .06 : .10)
            || top.Hit.Match.Inliers >= Math.Max(12, best.Match.Inliers) && top.Terrain.Score >= .80 && gap >= .01
            && scores.Skip(1).All(rival => top.Terrain.Score - rival.Terrain.Score >= .10
                || MapTerrainContrast.DistinctAcrossCells(top.Terrain, rival.Terrain));
        if (!top.Hit.Match.Supplemental && distinct)
            return top.Hit;
        return clear && (top.Hit.Id == best.Id || gap < .045) ? best : null;
    }

    private static IEnumerable<MinimapCandidate> SearchRegions(Mat frame, bool automaticRegion, bool gameHud, Action playerFound, MinimapCandidate? measured)
    {
        if (automaticRegion)
        {
            var regions = MinimapDetector.Candidates(frame, gameHud, playerFound, measured).Take(4);
            // 攻略可能移动小地图，保留同一批候选。常见 HUD 先验只影响比对顺序。
            foreach (var candidate in gameHud ? regions : regions.OrderByDescending(
                candidate => MinimapDetector.IsGameHudCandidate(candidate, frame.Width, frame.Height)))
                yield return candidate;
        }
        else
        {
            var center = new MapPoint(frame.Width / 2d, frame.Height / 2d);
            var arrow = MapLocator.DetectArrow(frame, center, true);
            var anchor = arrow?.PixelCenter ?? (frame.Channels() == 3 ? MinimapDetector.FindCroppedPlayer(frame, center) : null);
            if (anchor is { } player)
            {
                playerFound();
                yield return new(new(0, 0, frame.Width, frame.Height), player, arrow?.Score ?? .45);
            }
        }
    }

    // 首批候选没有地形支持时，补查三倍地标中被等距采样跳过的行。去标优先，
    // 两张表合计最多再查三批。原有候选及相邻楼层的竞争保持不变。
    private IEnumerable<string> AlignedLayers(MapLocator.Query query, MapLayerVotes votes)
    {
        const int maximum = 6 * QuerySampleLimit;
        Span<Point2f> sources = stackalloc Point2f[maximum];
        using var batch = new Mat(maximum, 128, MatType.CV_8UC1);
        var rows = batch.AsRows<byte>();
        var count = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            var table = pass == 0 ? query.MaskedBytes : query.RawBytes;
            if (table == null || table.Rows <= QuerySampleLimit) continue;
            var points = pass == 0 ? query.MaskedPoints : query.RawPoints;
            var descriptors = table.AsRows<byte>();
            var sampled = 0;
            var length = points.Length;
            for (var i = 0; i < length && count < maximum; i++)
            {
                if (sampled * length / QuerySampleLimit == i)
                {
                    sampled++;
                    continue;
                }
                descriptors[i].CopyTo(rows[count]);
                sources[count++] = points[i].Pt;
            }
        }
        if (count > 0 && _searchIndex.Value is { } index)
        {
            using var samples = new Mat(batch, new Rect(0, 0, batch.Cols, count));
            using var buffer = new MapMatchBuffer();
            var nearest = index.MatchPacked(samples, Math.Min(MapLayerVotes.NeighborLimit, _descriptorMaps.Count), false, buffer);
            for (var i = 0; i < count; i++)
            {
                var row = nearest[i].Matches;
                if (row.Length == 0) continue;
                var limit = VoteLimit(row[0]);
                foreach (var match in row)
                {
                    if (match.Distance > limit) break;
                    votes.Add(_descriptorMaps[match.TrainIdx], sources[i], _descriptorPoints[match.TrainIdx], match.Distance);
                }
            }
        }
        return votes.Best().Select(i => _sampleIds[i]);
    }

    private static double VoteLimit(MapNeighbor first) => Math.Min(350, first.Distance * 1.18 + 28);

    private readonly record struct RegionVote(string MapId, MapPoint Center, double Weight, int Landmarks);
    private sealed class SpatialVotes(ConcurrentBag<SpatialVotes> pool) : IDisposable
    {
        private const int Cell = 512;
        public MapLayerVotes Aligned { get; } = new();
        private readonly Dictionary<(int Id, int X, int Y), (ulong Mask, double Weight)> _bins = [];
        private Size _size;

        // 位置投票用到数千个网格。仅复用字典容量，每个尺度都从空表开始。
        public void Reset(Size size)
        {
            _bins.Clear();
            _size = size;
        }

        public void Dispose()
        {
            _bins.Clear();
            pool.Add(this);
        }

        public void Add(int id, Point2f atlas, Point2f source, double weight)
        {
            var x = (int)atlas.X / Cell;
            var y = (int)atlas.Y / Cell;
            var sx = Math.Clamp((int)(source.X * 8 / _size.Width), 0, 7);
            var sy = Math.Clamp((int)(source.Y * 8 / _size.Height), 0, 7);
            var bit = 1UL << (sy * 8 + sx);
            for (var dy = 0; dy <= 1; dy++)
                for (var dx = 0; dx <= 1; dx++)
                {
                    var key = (id, x + dx, y + dy);
                    ref var value = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_bins, key, out _);
                    if ((value.Mask & bit) == 0)
                        value = (value.Mask | bit, value.Weight + weight);
                }
        }

        public RegionVote[] Regions(List<string> ids) => _bins.Where(b => System.Numerics.BitOperations.PopCount(b.Value.Mask) >= 3)
            .Select(b => new RegionVote(ids[b.Key.Id], new(b.Key.X * Cell, b.Key.Y * Cell), b.Value.Weight,
                System.Numerics.BitOperations.PopCount(b.Value.Mask)))
            .OrderByDescending(b => b.Weight).ThenBy(b => b.MapId, StringComparer.Ordinal).ToArray();
    }

    private void Vote(MapLocator.Query query, Dictionary<string, double> votes, SpatialVotes? spatial)
    {
        if (_searchIndex.Value is not { } searchIndex) return;
        // 原图和遮罩独立等距抽样，保留两份投票的顺序和权重。共用的地标只查一次
        // 全局近邻。只读索引的检索队列由各路独立持有。
        var raw = Math.Min(QuerySampleLimit, query.Raw.Rows);
        var masked = Math.Min(QuerySampleLimit, query.Masked.Rows);
        if (raw + masked == 0) return;
        using var batch = new Mat(raw + masked, 128, MatType.CV_8UC1);
        var rows = batch.AsRows<byte>();
        Span<int> indices = stackalloc int[raw + masked];
        var count = 0;
        if (raw > 0)
        {
            var source = query.RawBytes!.AsRows<byte>();
            for (var i = 0; i < raw; i++)
            {
                source[i * query.RawPoints.Length / raw].CopyTo(rows[count]);
                indices[i] = count++;
            }
        }
        if (masked > 0)
        {
            var source = query.MaskedBytes!.AsRows<byte>();
            for (var i = 0; i < masked; i++)
            {
                var row = i * query.MaskedPoints.Length / masked;
                var shared = query.ReusedRows.Length == 0 ? -1 : query.ReusedRows[row];
                if (shared >= 0 && raw > 0)
                {
                    // 反查等距抽样是否选中过这个原图行。被跳过的行仍需独立检索。
                    var n = query.RawPoints.Length;
                    var index = (shared * raw + n - 1) / n;
                    if (index < raw && index * n / raw == shared)
                    {
                        indices[raw + i] = index;
                        continue;
                    }
                }
                source[row].CopyTo(rows[count]);
                indices[raw + i] = count++;
            }
        }
        using var samples = new Mat(batch, new Rect(0, 0, batch.Cols, count));
        using var buffer = new MapMatchBuffer();
        var neighbors = searchIndex.MatchPacked(samples, Math.Min(12, _descriptorMaps.Count), false, buffer);
        // 行号在同一份只读索引内稳定。时间戳标记本行已经投过票的地图，避免重复哈希长地图名。
        var size = _sampleIds.Count;
        if (query.CollectScale) spatial?.Aligned.Reset(query.Size, size);
        Span<int> seen = size <= 512 ? stackalloc int[size] : new int[size];
        Span<double> weights = size <= 512 ? stackalloc double[size] : new double[size];
        seen.Clear();
        weights.Clear();
        for (var i = 0; i < indices.Length; i++)
        {
            var row = neighbors[indices[i]].Matches;
            if (row.Length == 0) continue;
            var limit = VoteLimit(row[0]);
            var competing = 0;
            foreach (var match in row)
            {
                if (match.Distance > limit) break;
                var id = _descriptorMaps[match.TrainIdx];
                if (seen[id] == i + 1) continue;
                seen[id] = i + 1;
                weights[id] += (350 - match.Distance) / 350;
                competing++;
            }
            if (spatial == null || competing == 0) continue;
            var source = i < raw ? query.RawPoints[i * query.RawPoints.Length / raw].Pt
                : query.MaskedPoints[(i - raw) * query.MaskedPoints.Length / masked].Pt;
            var rarity = 1 / (350 * Math.Sqrt(competing));
            for (var rank = 0; rank < row.Length; rank++)
            {
                var match = row[rank];
                if (match.Distance > limit) break;
                var id = _descriptorMaps[match.TrainIdx];
                var point = _descriptorPoints[match.TrainIdx];
                spatial.Add(id, point, source, (350 - match.Distance) * rarity);
                if (query.CollectScale && rank < MapLayerVotes.NeighborLimit)
                    spatial.Aligned.Add(id, source, point, match.Distance);
            }
        }
        for (var i = 0; i < size; i++)
            if (seen[i] != 0) votes.Add(_sampleIds[i], weights[i]);
    }

    public void Dispose()
    {
        _locators.Dispose();
        _terrain.Dispose();
        _votePool.Clear();
        _descriptors.Dispose();
    }
}
