using System.Collections.Concurrent;
using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace GuideMate.Vision;

public sealed record MapSearchResult(MinimapObservation? Observation, string? MapId, IReadOnlyList<string> Candidates,
    bool Ambiguous, MapMatchDiagnostics Diagnostics)
{
    public string? FailureStage { get; init; }
    public bool UsedEnlargement { get; init; }
}

/// <summary>低成本描述子索引筛出候选地图，再由各底图独立验证几何位置。</summary>
public sealed class MapAtlasSet : IDisposable
{
    private const int CandidateLimit = 6;
    private const int QuerySampleLimit = 128;
    private const int LayerSampleLimit = 1024;
    private const int SceneSampleLimit = 4096;
    private readonly string _directory;
    private readonly Dictionary<string, MapAsset> _resources;
    private readonly ConcurrentDictionary<string, Lazy<MapLocator>> _locators = new(StringComparer.Ordinal);
    private readonly Mat _descriptors = new();
    private readonly List<string> _descriptorMaps = [];
    private readonly DescriptorMatcher? _searchIndex;
    private readonly object _searchGate = new();

    public MapAtlasSet(string cacheDirectory, IReadOnlyList<MapAsset> resources)
    {
        _directory = cacheDirectory;
        _resources = resources.ToDictionary(map => map.Id, StringComparer.Ordinal);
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

    public MapLocator GetLocator(string mapId) => _locators.GetOrAdd(mapId,
        id => new Lazy<MapLocator>(() => new MapLocator(_directory, _resources[id]))).Value;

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
                map = map with { SearchDescriptorsPath = searchPath };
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

    public MapSearchResult Search(Mat frame, bool automaticRegion, bool gameHud, string? activeMapId, Func<bool>? shouldStop = null)
    {
        var started = Stopwatch.GetTimestamp();
        var lockWaitMs = 0d;
        var checkedMaps = new HashSet<string>(StringComparer.Ordinal);
        var temporary = new Dictionary<string, MapLocator>(StringComparer.Ordinal);
        var surface = BuiltInMapAssets.SurfaceMap.Id;
        var sawArrow = false;
        var sawRegion = false;
        var sawVotes = false;
        var enlarged = false;
        MapSearchResult Result(string? failureStage, MinimapObservation? observation = null, string? id = null, bool ambiguous = false)
            => new(observation, id, [.. checkedMaps], ambiguous,
                new(Stopwatch.GetElapsedTime(started).TotalMilliseconds - lockWaitMs, lockWaitMs))
            {
                FailureStage = failureStage,
                UsedEnlargement = enlarged
            };

        MapSearchResult? SearchCandidate(MinimapCandidate candidate, int scale)
        {
            if (shouldStop?.Invoke() == true) return Result("expired");
            sawRegion = true;
            using var crop = new Mat(frame, candidate.Region);
            using var query = new MapLocator.Query(crop, candidate.Player, scale);
            var votes = new Dictionary<string, double>(StringComparer.Ordinal);
            Vote(query.Raw, votes, ref lockWaitMs);
            if (shouldStop?.Invoke() == true) return Result("expired");
            if (query.PrepareMasked()) Vote(query.Masked, votes, ref lockWaitMs);
            sawVotes |= votes.Count > 0;
            var selected = votes.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal)
                .Take(CandidateLimit).Select(x => x.Key).ToList();
            if (_resources.ContainsKey(surface)) selected.Insert(0, surface);
            if (activeMapId != null && _resources.ContainsKey(activeMapId)) selected.Insert(0, activeMapId);

            // 临时候选只在本次搜索存在。已锁定地图及地表索引由会话复用。
            var hits = new List<(string Id, MapLocator.GeometricMatch Match)>();
            foreach (var id in selected.Distinct(StringComparer.Ordinal))
            {
                if (shouldStop?.Invoke() == true) return Result("expired");
                checkedMaps.Add(id);
                MapLocator locator;
                if (id == surface || id == activeMapId) locator = GetLocator(id);
                else if (_locators.TryGetValue(id, out var existing)) locator = existing.Value;
                else if (!temporary.TryGetValue(id, out locator!))
                    temporary.Add(id, locator = new MapLocator(_directory, _resources[id]));
                var match = locator.Locate(query, out var timing);
                lockWaitMs += timing.LockWaitMs;
                if (match is { } hit) hits.Add((id, hit));
            }
            if (shouldStop?.Invoke() == true) return Result("expired");
            if (hits.Count == 0) return null;
            var ranked = hits.OrderByDescending(x => x.Match.Inliers).ToArray();
            var best = ranked[0];
            if (ranked.Length == 1 || IsClearWinner(best.Match.Inliers, ranked[1].Match.Inliers))
                return Result(null, new(candidate.Region, best.Match.Location), best.Id);
            // 同一玩家的备选裁切尺寸只用于找回小地图，不能覆盖已发现的场景冲突。
            return Result("ambiguous", ambiguous: true);
        }

        if (frame.Empty() || Math.Min(frame.Width, frame.Height) < 64) return Result("region");
        if (shouldStop?.Invoke() == true) return Result("expired");
        try
        {
            MinimapCandidate? small = null;
            foreach (var candidate in SearchRegions(frame, automaticRegion, gameHud, () => sawArrow = true))
            {
                if (small == null && MapLocator.CanEnlarge(candidate.Region.Size)) small = candidate;
                if (Math.Min(candidate.Region.Width, candidate.Region.Height) < 96) continue;
                if (SearchCandidate(candidate, 1) is { } result) return result;
            }

            if (shouldStop?.Invoke() == true) return Result("expired");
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
            }
            return Result(!sawRegion ? sawArrow ? "region" : "arrow" : sawVotes ? "terrain" : "candidates");
        }
        finally
        {
            foreach (var locator in temporary.Values) locator.Dispose();
        }
    }

    private static bool IsClearWinner(int winner, int runnerUp) => winner - runnerUp >= 6 && winner >= runnerUp * 1.3;

    private static IEnumerable<MinimapCandidate> SearchRegions(Mat frame, bool automaticRegion, bool gameHud, Action playerFound)
    {
        if (automaticRegion)
        {
            foreach (var candidate in MinimapDetector.Candidates(frame, gameHud, playerFound).Take(4)) yield return candidate;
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

    private void Vote(Mat features, Dictionary<string, double> votes, ref double lockWaitMs)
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
        foreach (var row in neighbors)
        {
            if (row.Length == 0) continue;
            var limit = Math.Min(350, row[0].Distance * 1.18 + 28);
            seen.Clear();
            foreach (var match in row)
            {
                var id = _descriptorMaps[match.TrainIdx];
                if (match.Distance > limit || !seen.Add(id)) continue;
                votes[id] = votes.GetValueOrDefault(id) + (350 - match.Distance) / 350;
            }
        }
    }

    public void Dispose()
    {
        foreach (var locator in _locators.Values)
            if (locator.IsValueCreated) locator.Value.Dispose();
        _searchIndex?.Dispose();
        _descriptors.Dispose();
    }
}
