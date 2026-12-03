using System.Collections.Concurrent;
using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GuideMate.Vision;

public sealed record MapCropComparison(MinimapCandidate Crop, int Scale, IReadOnlyList<string> Maps);

public sealed record MapSearchResult(MinimapObservation? Observation, string? MapId, IReadOnlyList<string> Candidates,
    bool Ambiguous, MapMatchDiagnostics Diagnostics)
{
    public string? FailureStage { get; init; }
    public bool UsedEnlargement { get; init; }
    public bool UsedContrastRetry { get; init; }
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

    private const int CandidateLimit = 6;
    private const int RecentCandidateLimit = 12;
    private static readonly ParallelOptions GeometryWorkers = new()
    {
        MaxDegreeOfParallelism = Environment.ProcessorCount >= 4 ? 2 : 1,
        TaskScheduler = new ConcurrentExclusiveSchedulerPair(TaskScheduler.Default,
            Math.Clamp(Environment.ProcessorCount / 2, 1, 4)).ConcurrentScheduler
    };
    private const int QuerySampleLimit = 128;
    private const int LayerSampleLimit = 1024;
    private const int SceneSampleLimit = 4096;
    private readonly string _directory;
    private readonly Dictionary<string, string[]> _smallFamilies;
    private readonly Dictionary<string, MapAsset> _resources;
    private readonly ConcurrentDictionary<string, Lazy<MapLocator>> _locators = new(StringComparer.Ordinal);
    private readonly Mat _descriptors = new();
    private readonly List<string> _descriptorMaps = [];
    private readonly List<Point2f> _descriptorPoints = [];
    private readonly DescriptorMatcher? _searchIndex;
    private readonly object _searchGate = new();
    private readonly object _candidateGate = new();
    private readonly Dictionary<string, CandidateLocator> _recentCandidates = new(StringComparer.Ordinal);
    private long _candidateUse;

    private sealed class CandidateLocator(Lazy<MapLocator> locator)
    {
        public readonly Lazy<MapLocator> Locator = locator;
        public long LastUsed;
        public int Readers;
    }

    public MapAtlasSet(string cacheDirectory, IReadOnlyList<MapAsset> resources)
    {
        _directory = cacheDirectory;
        _resources = resources.ToDictionary(map => map.Id, StringComparer.Ordinal);
        _smallFamilies = resources.GroupBy(m => m.Id.Split('/')[0], StringComparer.Ordinal)
            .Where(g => g.Count() is > 1 and <= 4).ToDictionary(g => g.Key, g => g.Select(m => m.Id).ToArray(), StringComparer.Ordinal);
        var samples = new List<Mat>();
        try
        {
            foreach (var map in resources)
            {
                if (map.SearchDescriptorsPath is not { } path) continue;
                using var sampled = MapLocator.ReadDescriptors(Path.Combine(_directory, path));
                if (sampled.Cols != 128 || sampled.Rows is < 1 or > SceneSampleLimit)
                    throw new InvalidDataException("地图候选特征格式无效：" + map.Name);
                var sample = new Mat();
                samples.Add(sample);
                _descriptorPoints.AddRange(MapLocator.ReadSearchPoints(map.SearchPointsPath == null ? null : Path.Combine(_directory, map.SearchPointsPath),
                    Path.Combine(_directory, map.KeypointsPath), sampled.Rows,
                    new Size(map.Width, map.Height)));
                sampled.ConvertTo(sample, MatType.CV_32FC1);
                _descriptorMaps.AddRange(Enumerable.Repeat(map.Id, sample.Rows));
            }
            if (samples.Count > 0)
            {
                Cv2.VConcat(samples, _descriptors);
                _searchIndex = MapLocator.BuildIndex(_descriptors, 48);
            }
        }
        catch { Dispose(); throw; }
        finally
        {
            foreach (var sample in samples) sample.Dispose();
        }
    }

    public MapLocator GetLocator(string mapId)
    {
        if (_locators.TryGetValue(mapId, out var cached)) return cached.Value;
        Lazy<MapLocator> locator;
        lock (_candidateGate)
        {
            if (!_locators.TryGetValue(mapId, out locator!))
            {
                locator = _recentCandidates.Remove(mapId, out var entry) ? entry.Locator : OpenLocator(mapId);
                _locators[mapId] = locator;
            }
        }
        return locator.Value;
    }

    private Lazy<MapLocator> OpenLocator(string id) => new(() => new MapLocator(_directory, _resources[id]));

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
        if (_locators.TryGetValue(id, out var cached)) return Compare(cached.Value, query, shouldStop, regions);

        CandidateLocator? entry = null;
        Lazy<MapLocator>? evicted = null;
        lock (_candidateGate)
        {
            if (!_locators.TryGetValue(id, out cached))
            {
                if (!_recentCandidates.TryGetValue(id, out entry))
                {
                    entry = new(OpenLocator(id));
                    if (_recentCandidates.Count == RecentCandidateLimit)
                    {
                        // 正在比较的索引不能淘汰。遇到更多并发调用时，单次使用超出的索引。
                        var oldest = _recentCandidates.Where(pair => pair.Value.Readers == 0)
                            .OrderBy(pair => pair.Value.LastUsed).FirstOrDefault();
                        if (oldest.Value != null)
                        {
                            _recentCandidates.Remove(oldest.Key);
                            evicted = oldest.Value.Locator;
                        }
                    }
                    if (_recentCandidates.Count < RecentCandidateLimit) _recentCandidates.Add(id, entry);
                }
                entry.Readers++;
                entry.LastUsed = ++_candidateUse;
            }
        }
        if (evicted?.IsValueCreated == true) evicted.Value.Dispose();
        if (entry == null) return Compare(cached!.Value, query, shouldStop, regions);

        try { return Compare(entry.Locator.Value, query, shouldStop, regions); }
        finally
        {
            bool dispose;
            lock (_candidateGate)
            {
                entry.Readers--;
                dispose = entry.Readers == 0
                    && (!_recentCandidates.TryGetValue(id, out var retained) || retained != entry)
                    && (!_locators.TryGetValue(id, out cached) || cached != entry.Locator);
            }
            if (dispose && entry.Locator.IsValueCreated) entry.Locator.Value.Dispose();
        }
    }

    public void WarmUpScenes(CancellationToken token = default)
    {
        // 大型场景索引在开始采帧前建好。底图楼层索引小、数量多，仍在实际命中时加载。
        foreach (var id in _resources.Keys.Where(id => !id.Contains('/')))
        {
            token.ThrowIfCancellationRequested();
            GetLocator(id);
        }
    }

    public static IReadOnlyList<MapAsset> BuildAssets(string cacheDirectory, IReadOnlyList<MapAssetSource> sources, CancellationToken token)
    {
        var maps = new List<MapAsset>(sources.Count);
        foreach (var source in sources)
        {
            token.ThrowIfCancellationRequested();
            var map = source.ImagePath == null
                ? new MapAsset(source.Id, source.Name, source.Width, source.Height, source.KeypointsPath!, source.DescriptorsPath!)
                : GenerateFeatures(cacheDirectory, source);
            if (map == null) continue;

            // 逐张试载，安装时的内存用量由最大单张底图决定。
            using var locator = new MapLocator(cacheDirectory, map);
            if (map.Id != BuiltInMapAssets.SurfaceMap.Id)
            {
                var searchPath = Path.ChangeExtension(map.DescriptorsPath, "search.png");
                locator.WriteSearchDescriptors(Path.Combine(cacheDirectory, searchPath),
                    map.Id.Contains('/') ? LayerSampleLimit : SceneSampleLimit);
                map = map with { SearchDescriptorsPath = searchPath, SearchPointsPath = searchPath + ".xy-v1" };
            }
            maps.Add(map);
        }
        token.ThrowIfCancellationRequested();
        using var trial = new MapAtlasSet(cacheDirectory, maps);
        return maps;
    }

    private static MapAsset? GenerateFeatures(string cacheDirectory, MapAssetSource source)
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
        using var features = SIFT.Create(source.Id.Contains('/') ? 4000 : 18000);
        using var descriptors = new Mat();
        features.DetectAndCompute(gray, mask, out var points, descriptors);
        if (points.Length < 30)
        {
            if (source.Optional) return null;
            throw new InvalidDataException("地图底图缺少可识别的地形纹理：" + source.Name);
        }
        var keypointsPath = Path.ChangeExtension(imagePath, "guidemate.kp.bin");
        var descriptorsPath = Path.ChangeExtension(imagePath, "guidemate.mat.png");
        using (var writer = new BinaryWriter(File.Create(Path.Combine(cacheDirectory, keypointsPath))))
            foreach (var point in points)
            {
                writer.Write(point.Pt.X); writer.Write(point.Pt.Y); writer.Write(point.Size);
                writer.Write(point.Angle); writer.Write(point.Response); writer.Write(point.Octave); writer.Write(point.ClassId);
            }
        MapLocator.WriteDescriptors(Path.Combine(cacheDirectory, descriptorsPath), descriptors);
        return new(source.Id, source.Name, image.Width, image.Height, keypointsPath, descriptorsPath);
    }

    public MapSearchResult Search(Mat frame, bool automaticRegion, bool gameHud, string? activeMapId,
        Func<bool>? shouldStop = null, Action<MapCropComparison>? compared = null)
        => SearchCore(frame, automaticRegion, gameHud, activeMapId, shouldStop, null, compared: compared);

    public MapSearchResult? VerifyCurrentFrame(Mat image, MinimapObservation hint, bool automaticRegion, Func<bool> expired)
    {
        var r = hint.Region;
        if (expired() || r.X < 0 || r.Y < 0 || r.Right > image.Width || r.Bottom > image.Height
            || r.Width < 64 || r.Height < 64 || automaticRegion && MinimapDetector.IsFullMap(image)) return null;
        using var crop = new Mat(image, r);
        var anchor = hint.Location.PlayerPixel ?? new MapPoint(r.Width / 2d, r.Height / 2d);
        var arrow = MapLocator.DetectArrow(crop, anchor, true);
        var player = arrow?.PixelCenter ?? MinimapDetector.FindPlayerCenter(crop, anchor, Math.Min(r.Width, r.Height) / 2d);
        if (player is not { } current) return null;
        // 候选只传递搜索区域。新帧重新检测箭心、检索所有地图并竞争相似楼层。
        return SearchCore(image, false, false, hint.Location.MapId, expired, new(r, current, arrow?.Score ?? .45), hint.Location);
    }

    private MapSearchResult SearchCore(Mat frame, bool automaticRegion, bool gameHud, string? activeMapId,
        Func<bool>? shouldStop, MinimapCandidate? hint, MapLocation? previous = null, Action<MapCropComparison>? compared = null)
    {
        var started = Stopwatch.GetTimestamp();
        var lockWaitMs = 0d;
        var checkedMaps = new HashSet<string>(StringComparer.Ordinal);
        var surface = BuiltInMapAssets.SurfaceMap.Id;
        var cropCount = 0;
        double extractMs = 0, voteMs = 0, geometryMs = 0, rimMs = 0;
        var sawArrow = false;
        var sawRegion = false;
        var sawVotes = false;
        var enlarged = false;
        var contrastRetry = false;
        MinimapCandidate? evidence = null;
        MapSearchResult? provisional = null;
        var attempts = new HashSet<(Rect Region, int X, int Y, int Scale, bool Contrast, bool Weak)>();
        MapSearchResult Result(string? failureStage, MinimapObservation? observation = null, string? id = null, bool ambiguous = false)
            => new(observation, id, [.. checkedMaps], ambiguous,
                new(Stopwatch.GetElapsedTime(started).TotalMilliseconds - lockWaitMs, lockWaitMs))
            {
                FailureStage = failureStage,
                UsedEnlargement = enlarged,
                UsedContrastRetry = contrastRetry, EvidenceRegion = evidence, CropCount = cropCount,
                ExtractMs = extractMs, VoteMs = voteMs, GeometryMs = geometryMs, RimMs = rimMs
            };

        MapSearchResult? SearchCandidate(MinimapCandidate candidate, int scale, bool enhanceContrast = false,
            bool recoverTerrain = false)
        {
            if (shouldStop?.Invoke() == true) return Result("expired");
            var trial = (candidate.Region, (int)Math.Round(candidate.Player.X), (int)Math.Round(candidate.Player.Y), scale, enhanceContrast, recoverTerrain);
            if (!attempts.Add(trial)) return null;
            using var crop = new Mat(frame, candidate.Region);
            if (MinimapDetector.IsMapSymbol(crop, candidate.Player)) return null;
            sawRegion = true;
            evidence ??= candidate;
            cropCount++;
            var tick = Stopwatch.GetTimestamp();
            using var query = new MapLocator.Query(crop, candidate.Player, scale, enhanceContrast, recoverTerrain, prepareBoth: true);
            var masked = query.PrepareMasked();
            extractMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            tick = Stopwatch.GetTimestamp();
            var votes = new Dictionary<string, double>(StringComparer.Ordinal);
            var spatial = UseSpatialVotes ? new SpatialVotes(query.Size) : null;
            Vote(query.Raw, query.RawPoints, votes, spatial, ref lockWaitMs);
            if (shouldStop?.Invoke() == true) return Result("expired");
            if (masked) Vote(query.Masked, query.MaskedPoints, votes, spatial, ref lockWaitMs);
            voteMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            sawVotes |= votes.Count > 0;
            var selected = votes.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
                .Take(CandidateLimit).Select(x => x.Key).ToList();
            var regions = spatial?.Regions() ?? [];
            // 保留原有六张候选，补入最集中的局部地形，避免弱楼层被大片重复纹理挤出。
            selected.AddRange(regions.Select(r => r.MapId).Distinct().Take(2));
            if (UseSpatialVotes && Math.Min(crop.Width, crop.Height) <= 165)
                foreach (var family in selected.Take(3).Select(id => id.Split('/')[0]).Distinct().ToArray())
                    if (_smallFamilies.TryGetValue(family, out var siblings)) selected.AddRange(siblings);
            if (_resources.ContainsKey(surface)) selected.Insert(0, surface);
            if (activeMapId != null && _resources.ContainsKey(activeMapId)) selected.Insert(0, activeMapId);

            // 同一候选裁切的描述子只提取一次。不同地图的几何查询使用各自的索引，
            // 全部完成后再比较同一批地图，超时不发布部分结果。
            var ids = selected.Distinct(StringComparer.Ordinal).ToArray();
            var comparisons = new (bool Searched, MapLocator.GeometricMatch? Match, double LockWaitMs)[ids.Length];
            void CompareMap(int i)
            {
                if (shouldStop?.Invoke() == true) return;
                var id = ids[i];
                if (id == previous?.MapId && candidate == hint && scale == 1 && previous != null)
                {
                    using var local = GetLocator(id).CreateLocal(previous);
                    if (local?.Locate(query, out _) is { } fix && MapLocator.DistanceInImage(previous, fix.Location) < 40)
                    {
                        comparisons[i] = (true, fix, 0);
                        return;
                    }
                }
                RegionVote[] localRegions = [];
                comparisons[i] = id == surface || id == activeMapId
                    ? Compare(GetLocator(id), query, shouldStop, localRegions) : CompareCandidate(id, query, shouldStop, localRegions);
            }

            tick = Stopwatch.GetTimestamp();
            var parallel = ids.Length > 1 && GeometryWorkers.MaxDegreeOfParallelism > 1;
            if (parallel) Parallel.For(0, ids.Length, GeometryWorkers, CompareMap);
            else
                for (var i = 0; i < ids.Length; i++) CompareMap(i);

            geometryMs += Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            var hits = new List<(string Id, MapLocator.GeometricMatch Match)>();
            var compareLockWait = 0d;
            for (var i = 0; i < ids.Length; i++)
            {
                var comparison = comparisons[i];
                if (!comparison.Searched) continue;
                checkedMaps.Add(ids[i]);
                compareLockWait = parallel ? Math.Max(compareLockWait, comparison.LockWaitMs)
                    : compareLockWait + comparison.LockWaitMs;
                if (comparison.Match is { } hit) hits.Add((ids[i], hit));
            }
            if (compared != null)
                compared(new(candidate, scale, ids.Where((_, i) => comparisons[i].Searched).ToArray()));
            lockWaitMs += compareLockWait;
            if (comparisons.Any(comparison => !comparison.Searched) || shouldStop?.Invoke() == true)
                return Result("expired");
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
                    if (retry.Match is { } regionalHit) hits.Add((id, regionalHit));
                }
            }
            if (hits.Count == 0) return null;
            var ranked = hits.OrderByDescending(x => x.Match.Inliers).ToArray();
            var best = ranked[0];
            if (ranked.Length == 1 || IsClearWinner(best.Match.Inliers, ranked[1].Match.Inliers)
                && (!best.Match.Supplemental || ranked.All(hit => hit.Match.Supplemental)))
            {
                var location = best.Match.Location;
                if (provisional?.Observation is { } earlier)
                {
                    var p = earlier.Location.ToMinimap(location.Position);
                    var center = earlier.Location.PlayerPixel ?? new(earlier.Region.Width / 2d, earlier.Region.Height / 2d);
                    var dx = p.X - center.X; var dy = p.Y - center.Y;
                    if (provisional.MapId != best.Id || dx * dx + dy * dy > 64)
                        return Result("ambiguous", ambiguous: true);
                }
                var result = Result(null, new(candidate.Region, location), best.Id);
                if (!best.Match.Supplemental) return result;
                provisional ??= result;
                return null;
            }
            // 同一玩家的备选裁切尺寸只用于找回小地图，不能覆盖已发现的场景冲突。
            return Result("ambiguous", ambiguous: true);
        }

        if (frame.Empty() || Math.Min(frame.Width, frame.Height) < 64) return Result("region");
        if (shouldStop?.Invoke() == true) return Result("expired");
        MinimapCandidate? small = null;
        MinimapCandidate? lowContrast = null;
        var triedHudTerrain = false;
        var rimStart = Stopwatch.GetTimestamp();
        var rim = automaticRegion && UseHudRim ? MinimapDetector.FindHudByRim(frame) : null;
        rimMs = Stopwatch.GetElapsedTime(rimStart).TotalMilliseconds;
        if (rim != null && gameHud && !MinimapDetector.IsGameHudCandidate(rim, frame.Width, frame.Height)) rim = null;
        var largeRim = rim != null && Math.Min(rim.Region.Width, rim.Region.Height) >= 256;
        if (largeRim)
        {
            // 对同一实测圆弧用两个尺度验证，保留在其他位置另找 HUD 的机会。
            if (SearchCandidate(rim!, -2, recoverTerrain: true) is { } fast) return fast;
            if (provisional == null)
            {
                contrastRetry = true;
                if (SearchCandidate(rim!, 1, enhanceContrast: true, recoverTerrain: true) is { } enhanced) return enhanced;
            }
            if (SearchCandidate(rim!, 1, recoverTerrain: true) is { } native) return native;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        foreach (var candidate in hint == null ? SearchRegions(frame, automaticRegion, gameHud, () => sawArrow = true, largeRim ? rim : null) : [hint])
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
        if (automaticRegion && !largeRim && MinimapDetector.FindHudRecoveryCandidate(frame) is { } recovered)
        {
            if (recovered.Region != small?.Region
                && SearchCandidate(recovered, 1, recoverTerrain: true) is { } result) return result;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
            if (MapLocator.CanEnlarge(recovered.Region.Size)) small = recovered;
            else lowContrast = recovered;
        }
        if (lowContrast != null)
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
            if (SearchCandidate(small, 2) is { } result) return result;
            if (provisional != null) return Result(null, provisional.Observation, provisional.MapId);
        }
        return Result(!sawRegion ? sawArrow ? "region" : "arrow" : sawVotes ? "terrain" : "candidates");
    }

    private static bool IsClearWinner(int winner, int runnerUp) => winner - runnerUp >= 6 && winner >= runnerUp * 1.3;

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
            if (ArrowDetector.DetectNear(frame, center) is { PixelCenter: { } player } arrow)
            {
                playerFound();
                yield return new(new(0, 0, frame.Width, frame.Height), player, arrow.Score);
            }
        }
    }

    private sealed record RegionVote(string MapId, MapPoint Center, double Weight, int Landmarks);
    private sealed class SpatialVotes
    {
        private const int Cell = 512;
        private readonly Dictionary<(string Id, int X, int Y), (ulong Mask, double Weight)> _bins = [];
        private readonly Size _size;

        public SpatialVotes(Size size) => _size = size;

        public void Add(string id, Point2f atlas, Point2f source, double weight)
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
                    var value = _bins.GetValueOrDefault(key);
                    if ((value.Mask & bit) == 0)
                        _bins[key] = (value.Mask | bit, value.Weight + weight);
                }
        }

        public RegionVote[] Regions() => _bins.Where(b => System.Numerics.BitOperations.PopCount(b.Value.Mask) >= 3)
            .Select(b => new RegionVote(b.Key.Id, new(b.Key.X * Cell, b.Key.Y * Cell), b.Value.Weight,
                System.Numerics.BitOperations.PopCount(b.Value.Mask)))
            .OrderByDescending(b => b.Weight).ThenBy(b => b.MapId, StringComparer.Ordinal).ToArray();
    }

    private void Vote(Mat features, KeyPoint[] points, Dictionary<string, double> votes, SpatialVotes? spatial, ref double lockWaitMs)
    {
        if (_searchIndex == null || features.Empty()) return;
        using var samples = new Mat();
        if (features.Rows > QuerySampleLimit)
        {
            samples.Create(QuerySampleLimit, features.Cols, features.Type());
            var source = features.AsRows<float>(); var target = samples.AsRows<float>();
            for (var i = 0; i < QuerySampleLimit; i++) source[i * features.Rows / QuerySampleLimit].CopyTo(target[i]);
        }
        var started = Stopwatch.GetTimestamp();
        DMatch[][] neighbors;
        lock (_searchGate)
        {
            lockWaitMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            neighbors = _searchIndex.KnnMatch(samples.Empty() ? features : samples, Math.Min(12, _descriptorMaps.Count));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var competing = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < neighbors.Length; i++)
        {
            var row = neighbors[i];
            if (row.Length == 0) continue;
            var limit = Math.Min(350, row[0].Distance * 1.18 + 28);
            seen.Clear();
            var source = points[i * features.Rows / neighbors.Length].Pt;
            competing.Clear();
            if (spatial != null)
                foreach (var match in row)
                    if (match.Distance <= limit) competing.Add(_descriptorMaps[match.TrainIdx]);
            var rarity = 1 / (350 * Math.Sqrt(Math.Max(1, competing.Count)));
            foreach (var match in row)
            {
                var id = _descriptorMaps[match.TrainIdx];
                if (match.Distance > limit) continue;
                spatial?.Add(id, _descriptorPoints[match.TrainIdx], source,
                    (350 - match.Distance) * rarity);
                if (!seen.Add(id)) continue;
                votes[id] = votes.GetValueOrDefault(id) + (350 - match.Distance) / 350;
            }
        }
    }

    public void Dispose()
    {
        foreach (var locator in _locators.Values)
            if (locator.IsValueCreated) locator.Value.Dispose();
        foreach (var entry in _recentCandidates.Values)
            if (entry.Locator.IsValueCreated) entry.Locator.Value.Dispose();
        _searchIndex?.Dispose();
        _descriptors.Dispose();
    }
}
