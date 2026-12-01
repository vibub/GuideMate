using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

/// <summary>每帧独立诊断快照；参考年龄为本帧开始时的绝对定位参考年龄。</summary>
public sealed record MapTrackingDiagnostics(double TemporalMatchMs, double LocalMatchMs, double GlobalMatchMs,
    double LocalLockWaitMs, double GlobalLockWaitMs, long? ReferenceAgeMs);

/// <summary>复用已定位区域，以地形块相对绝对定位帧的位移更新坐标，避免逐帧全图搜索和累计漂移。</summary>
public sealed class MinimapTracker : IDisposable
{
    private MinimapObservation? _reference;
    private Mat? _gray;
    private Mat? _icons;
    private ArrowDetection? _currentArrow;
    private Rect? _arrowRegion;
    private Size _frameSize;
    private MapLocator? _local;
    private MapLocation? _localOrigin;
    private long _referenceTime, _lastAttempt = -1000, _lastLocalAttempt = -1000;
    private const int ReferenceLifetimeMs = 2500;
    private long? _lastObservedPlayerAt;
    public bool UsedTemporalMatch { get; private set; }
    public double TrackingConfidence { get; private set; }
    public string MatchState { get; private set; } = "idle";
    private double _motionConfidence;
    private int _failedFrames;
    public bool NeedsWiderSearch => _failedFrames >= 3;
    public MapTrackingDiagnostics Diagnostics { get; private set; } = new(0, 0, 0, 0, 0, null);

    public bool HasFreshReference(long timestamp) => _reference != null && timestamp - _referenceTime <= ReferenceLifetimeMs;

    /// <summary>采集从整帧切换为已锁定选区时，保留绝对参考并换算裁切后的像素尺度。</summary>
    public MinimapObservation? LocateCropped(Mat frame, MapLocator locator, long timestamp, bool fixedPlayerCenter = false,
        bool allowGlobalSearch = true)
    {
        if (_reference is { } previous)
        {
            var p = previous.Location;
            var sx = (double)frame.Width / p.Width; var sy = (double)frame.Height / p.Height;
            if (Math.Abs(sx / sy - 1) > .02) { Reset(); MatchState = "crop_aspect_changed"; return null; }
            var anchor = p.PlayerPixel ?? new MapPoint(p.Width / 2d, p.Height / 2d);
            _reference = new(new(0, 0, frame.Width, frame.Height), p with
            {
                A = p.A / sx, B = p.B / sx, Width = frame.Width, Height = frame.Height,
                PlayerPixel = new(anchor.X * sx, anchor.Y * sy)
            });
            _frameSize = frame.Size();
        }
        return Locate(frame, locator, false, false, timestamp, fixedPlayerCenter, allowGlobalSearch);
    }

    public MinimapObservation? Locate(Mat frame, MapLocator locator, bool automatic, bool gameHud, long timestamp,
        bool fixedPlayerCenter = false, bool allowGlobalSearch = true)
    {
        UsedTemporalMatch = false;
        MatchState = "searching";
        _currentArrow = null;
        _arrowRegion = null;
        MapMatchDiagnostics local = default, global = default;
        var temporalMs = 0d;
        var referenceAge = _reference == null ? (long?)null : timestamp - _referenceTime;
        var result = LocateCore(frame, locator, automatic, gameHud, timestamp, fixedPlayerCenter, allowGlobalSearch,
            ref local, ref global, ref temporalMs);
        Diagnostics = new(temporalMs, local.MatchMs, global.MatchMs, local.LockWaitMs, global.LockWaitMs, referenceAge);
        if (result != null) result = WithHeading(frame, result, timestamp);
        TrackingConfidence = result == null ? 0 : UsedTemporalMatch ? _motionConfidence : result.Location.Confidence;
        // 有效的四块地形也可能低于 .7；置信度只影响调度，不能把成功定位当作扩区失败。
        _failedFrames = result == null ? _failedFrames + 1 : 0;
        return result;
    }

    /// <summary>以跨地图搜索已确认的绝对位置初始化后续邻域与地形跟踪。</summary>
    public MinimapObservation AcceptAbsolute(Mat frame, MapLocator locator, MinimapObservation observation, long timestamp)
    {
        Reset();
        _frameSize = frame.Size();
        _lastAttempt = timestamp;
        _lastObservedPlayerAt = timestamp;
        _arrowRegion = null; _currentArrow = null;
        UsedTemporalMatch = false;
        TrackingConfidence = observation.Location.Confidence;
        return WithHeading(frame, Remember(frame, locator, observation, timestamp), timestamp);
    }

    private MinimapObservation WithHeading(Mat frame, MinimapObservation observation, long timestamp)
    {
        using var crop = new Mat(frame, observation.Region);
        var location = observation.Location;
        var arrow = _arrowRegion == observation.Region ? _currentArrow
            : ArrowDetector.DetectNear(crop, location.PlayerPixel ?? new(location.Width / 2d, location.Height / 2d));
        if (arrow?.PixelCenter != null) _lastObservedPlayerAt = timestamp;
        return observation with { Location = location with
        {
            PlayerHeading = arrow == null ? null : VisualDirectionTrack.Normalize(arrow.Angle + Math.Atan2(location.B, location.A) * 180 / Math.PI),
            HeadingConfidence = arrow?.Score ?? 0
        } };
    }

    private MinimapObservation? LocateCore(Mat frame, MapLocator locator, bool automatic, bool gameHud, long timestamp,
        bool fixedPlayerCenter, bool allowGlobalSearch, ref MapMatchDiagnostics local, ref MapMatchDiagnostics global, ref double temporalMs)
    {
        if (_frameSize != default && frame.Size() != _frameSize) Reset();
        _frameSize = frame.Size();
        MinimapObservation? tracked = null;
        if (_reference is { } previous)
        {
            using var crop = new Mat(frame, previous.Region);
            var anchor = previous.Location.PlayerPixel ?? new MapPoint(crop.Width / 2d, crop.Height / 2d);
            _arrowRegion = previous.Region;
            _currentArrow = ArrowDetector.DetectNear(crop, anchor);
            MatchState = _currentArrow == null ? "player_arrow_missing" : "terrain_motion_unconfirmed";
            // 仅游戏已锁定 HUD 可沿用确认过的中心；位置仍须由当前帧地形重新求得。
            // 攻略可能裁切或切镜头，继续要求玩家箭头。
            var referenceFresh = HasFreshReference(timestamp);
            // 地形仍可频繁重锚；沿用游戏玩家像素的期限只从最后一次真正看见箭头算起。
            var mayReuseAnchor = fixedPlayerCenter && _lastObservedPlayerAt is { } seen
                && timestamp - seen <= ReferenceLifetimeMs;
            var player = _currentArrow?.PixelCenter ?? (mayReuseAnchor ? anchor : (MapPoint?)null);
            if (player is { } currentAnchor)
            {
                var temporalStarted = Stopwatch.GetTimestamp();
                using var gray = TrackingImage(crop);
                using var icons = TrackingIcons(crop);
                if (referenceFresh && Translation(_gray!, gray, _icons!, icons) is { } motion)
                {
                    var delta = motion.Shift; _motionConfidence = motion.Confidence;
                    var dx = delta.X * crop.Width / gray.Width; var dy = delta.Y * crop.Height / gray.Height;
                    var p = previous.Location;
                    tracked = previous with { Location = p with { Tx = p.Tx - p.A * dx + p.B * dy, Ty = p.Ty - p.B * dx - p.A * dy, PlayerPixel = currentAnchor } };
                }
                temporalMs = Stopwatch.GetElapsedTime(temporalStarted).TotalMilliseconds;
                var verifyInterval = TrackingConfidence >= .8 ? 1500 : 500;
                if (tracked == null || timestamp - _referenceTime >= verifyInterval)
                {
                    MapLocation? fix = null;
                    // 跟踪失败时及时用独立邻域索引恢复；不能被全图搜索的 300 ms 节流挡住。
                    if (_local != null && timestamp - _lastLocalAttempt >= (tracked == null ? 80 : 300))
                    {
                        _lastLocalAttempt = timestamp;
                        fix = _local.Locate(crop, out local, playerPixel: currentAnchor);
                        if (fix == null && tracked == null) MatchState = "local_not_matched";
                    }
                    else if (tracked == null) MatchState = "local_search_throttled";
                    // 已有本帧有效位移时及时返回；全图索引的等待不能拖住新位置。
                    // 绝对参考超过 2.5 秒后不再生成 tracked，仍须重新绝对定位。
                    if (allowGlobalSearch && fix == null && tracked == null && timestamp - _lastAttempt >= 300)
                    {
                        _lastAttempt = timestamp;
                        fix = locator.Locate(crop, out global, playerPixel: currentAnchor);
                        if (fix == null && tracked == null) MatchState = "atlas_not_matched";
                    }
                    if (fix != null) return Remember(frame, locator, new(previous.Region, fix), timestamp);
                }
            }
            if (tracked != null) { UsedTemporalMatch = true; MatchState = "terrain_tracked"; return tracked; }
            // 短暂遮挡不删除绝对参考；不输出旧位置，下一帧仍可尝试邻域定位和地形恢复。
            if (timestamp - _referenceTime < ReferenceLifetimeMs) return null;
            _reference = null; _gray?.Dispose(); _gray = null; _icons?.Dispose(); _icons = null;
        }
        // 多地图跟踪失锁时由调用者统一复核场景，避免旧底图单独给出跳变位置。
        if (!allowGlobalSearch) return null;
        if (timestamp - _lastAttempt < 300) { MatchState = "search_throttled"; return null; }
        _lastAttempt = timestamp;
        _currentArrow = null;
        _arrowRegion = null;
        MinimapObservation? found;
        // 新选区和过期后的重捕必须有本帧箭头。邻域只有底图描述子，不携带旧选区或旧位置。
        if (automatic) found = MinimapDetector.Locate(frame, locator, _local, out global, out local, gameHud);
        else
        {
            var fix = _local?.Locate(frame, out local, requirePlayerArrow: true)
                ?? locator.Locate(frame, out global, requirePlayerArrow: true);
            found = fix == null ? null : new(new(0, 0, frame.Width, frame.Height), fix);
        }
        if (found == null) { MatchState = "atlas_not_matched"; return null; }
        // 自动候选和手动选区的首次绝对匹配都已验证本帧箭头，保留它们确认的中心。
        _lastObservedPlayerAt = timestamp;
        return Remember(frame, locator, found, timestamp);
    }

    private MinimapObservation Remember(Mat frame, MapLocator locator, MinimapObservation found, long timestamp)
    {
        MatchState = "atlas_matched";
        _gray?.Dispose(); _icons?.Dispose();
        using var crop = new Mat(frame, found.Region);
        _gray = TrackingImage(crop); _icons = TrackingIcons(crop); _reference = found; _referenceTime = timestamp;
        var localPoint = _localOrigin?.ToMinimap(found.Location.Position);
        var origin = _localOrigin?.PlayerPixel ?? new MapPoint(found.Location.Width / 2d, found.Location.Height / 2d);
        if (_localOrigin == null || localPoint is { } p && (Math.Abs(p.X - origin.X) > _localOrigin.Width * .5 || Math.Abs(p.Y - origin.Y) > _localOrigin.Height * .5))
        {
            _local?.Dispose(); _local = locator.CreateLocal(found.Location); _localOrigin = found.Location;
        }
        return found;
    }

    private static Mat TrackingIcons(Mat crop)
    {
        using var mask = MapIconMask.Create(crop); var scaled = new Mat();
        Cv2.Resize(mask, scaled, new(256, 256), interpolation: InterpolationFlags.Nearest); return scaled;
    }

    private static Mat TrackingImage(Mat crop)
    {
        using var gray = new Mat(); Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        var result = new Mat(); Cv2.Resize(gray, result, new(256, 256)); return result;
    }

    // 多块地形必须一致平移；中心箭头、圆周边框以及少数固定图标不参与投票。
    private static (MapPoint Shift, double Confidence)? Translation(Mat reference, Mat current, Mat referenceIcons, Mat currentIcons)
    {
        var matches = new List<(double X, double Y, int Px, int Py, double Score)>();
        var patches = new List<(int X, int Y, double Texture)>();
        // 海面中的有效纹理不一定落在固定八个点上，先在环带挑选最有纹理的地形块。
        for (var y = 48; y <= 208; y += 16)
        for (var x = 48; x <= 208; x += 16)
        {
            var distance = Math.Sqrt(Math.Pow(x - 128, 2) + Math.Pow(y - 128, 2));
            if (distance < 48 || distance > 104) continue;
            using var patch = new Mat(reference, new Rect(x - 16, y - 16, 32, 32));
            using var excluded = new Mat(referenceIcons, new Rect(x - 16, y - 16, 32, 32));
            if (Cv2.CountNonZero(excluded) > 32 * 32 * .08) continue;
            Cv2.MeanStdDev(patch, out _, out var deviation);
            if (deviation.Val0 >= 9) patches.Add((x, y, deviation.Val0));
        }
        // 细网格寻找标点之间的纹理空隙，避免重叠块重复投票。
        var selected = new List<(int X, int Y, double Texture)>();
        foreach (var patch in patches.OrderByDescending(p => p.Texture))
        {
            if (selected.Any(p => Math.Abs(p.X - patch.X) < 32 && Math.Abs(p.Y - patch.Y) < 32)) continue;
            selected.Add(patch);
            if (selected.Count == 12) break;
        }
        foreach (var (px, py, _) in selected)
        {
            using var patch = new Mat(reference, new Rect(px - 16, py - 16, 32, 32));
            using var search = new Mat(current, new Rect(px - 48, py - 48, 96, 96));
            using var scores = new Mat(); Cv2.MatchTemplate(search, patch, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var peak, out _, out var point);
            if (peak < .82 || point.X == 0 || point.Y == 0 || point.X == 64 || point.Y == 64) continue;
            using var currentExcluded = new Mat(currentIcons, new Rect(px - 48 + point.X, py - 48 + point.Y, 32, 32));
            if (Cv2.CountNonZero(currentExcluded) > 32 * 32 * .08) continue;
            double Refine(float left, float mid, float right)
            {
                var d = left - 2 * mid + right;
                return Math.Abs(d) < 1e-6 ? 0 : Math.Clamp(.5 * (left - right) / d, -.5, .5);
            }
            var dx = point.X - 32 + Refine(scores.At<float>(point.Y, point.X - 1), scores.At<float>(point.Y, point.X), scores.At<float>(point.Y, point.X + 1));
            var dy = point.Y - 32 + Refine(scores.At<float>(point.Y - 1, point.X), scores.At<float>(point.Y, point.X), scores.At<float>(point.Y + 1, point.X));
            matches.Add((dx, dy, px, py, peak));
        }
        var best = matches.Select(m => matches.Where(n => Math.Abs(m.X - n.X) < 1.5 && Math.Abs(m.Y - n.Y) < 1.5).ToArray())
            .OrderByDescending(group => group.Length).FirstOrDefault();
        if (best == null || best.Length < 4 || best.Max(m => m.Px) - best.Min(m => m.Px) < 80 || best.Max(m => m.Py) - best.Min(m => m.Py) < 80)
            return MaskedTerrainMotion.Find(reference, current, referenceIcons, currentIcons);
        return (new(best.Average(m => m.X), best.Average(m => m.Y)), Math.Min(1, best.Length / 6d) * best.Average(m => m.Score));
    }

    public void Reset()
    {
        ResetRegion();
        _local?.Dispose(); _local = null; _localOrigin = null;
    }

    /// <summary>同一来源改变搜索选区时清空像素参考，保留绝对地图的邻域描述子。</summary>
    public void ResetRegion()
    {
        _frameSize = default; _reference = null; _lastObservedPlayerAt = null;
        _gray?.Dispose(); _gray = null;
        _icons?.Dispose(); _icons = null; _lastAttempt = _lastLocalAttempt = -1000;
        _failedFrames = 0; TrackingConfidence = 0;
        Diagnostics = new(0, 0, 0, 0, 0, null);
    }
    public void Dispose() => Reset();
}
