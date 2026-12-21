using System.Diagnostics;
using GuideMate.Core;
using OpenCvSharp;

namespace GuideMate.Vision;

/// <summary>每帧独立诊断快照；参考年龄为本帧开始时的绝对定位参考年龄。</summary>
public sealed record MapTrackingDiagnostics(double TemporalMatchMs, double LocalMatchMs, double GlobalMatchMs,
    double LocalLockWaitMs, double GlobalLockWaitMs, long? ReferenceAgeMs)
{
    public string? LocalFailureState { get; init; }
    public string? AbsoluteFailureStage { get; init; }
    public bool UsedEnlargement { get; init; }
    public bool UsedContrastRetry { get; init; }
    public bool VerifiedMotion { get; init; }
}

/// <summary>复用已定位区域，以地形块相对绝对定位帧的位移更新坐标，避免逐帧全图搜索和累计漂移。</summary>
public sealed class MinimapTracker : IDisposable
{
    private MinimapObservation? _reference;
    private Mat? _gray;
    private Mat? _icons;
    private IReadOnlyList<Point> _referencePatches = [];
    private MaskedTerrainMotion? _maskedMotion, _colorMotion;
    private Mat? _referenceChroma;
    private (MapPoint Shift, long Timestamp)? _lastShift;
    private ArrowDetection? _currentArrow;
    private Rect? _arrowRegion;
    private Size _frameSize;
    private MapLocator? _local;
    private MapLocation? _localOrigin;
    private long _referenceTime, _lastAttempt = -1000, _lastLocalAttempt = -1000;
    private const int ReferenceLifetimeMs = 2500;
    private const int GuidedShiftLifetimeMs = 200;
    private const int PatchSide = 32;
    private const int DefaultSearchRadius = 32;
    private long? _lastObservedPlayerAt;
    public bool UsedTemporalMatch { get; private set; }
    public bool LayerAppearanceChanged { get; private set; }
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
            var region = new Rect(0, 0, frame.Width, frame.Height);
            if (previous.Region != region) _lastShift = null;
            if (frame.Width != p.Width || frame.Height != p.Height) ClearColorReference();
            _reference = new(region, p with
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
        LayerAppearanceChanged = false;
        MatchState = "searching";
        _currentArrow = null;
        _arrowRegion = null;
        MapMatchDiagnostics local = default, global = default;
        var temporalMs = 0d;
        var referenceAge = _reference == null ? (long?)null : timestamp - _referenceTime;
        var result = LocateCore(frame, locator, automatic, gameHud, timestamp, fixedPlayerCenter, allowGlobalSearch,
            ref local, ref global, ref temporalMs);
        Diagnostics = new(temporalMs, local.MatchMs, global.MatchMs, local.LockWaitMs, global.LockWaitMs, referenceAge)
        {
            LocalFailureState = result == null && referenceAge != null ? MatchState : null,
            AbsoluteFailureStage = global.FailureStage ?? local.FailureStage,
            UsedEnlargement = global.UsedEnlargement || local.UsedEnlargement,
            VerifiedMotion = local.VerifiedMotion
        };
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
        LayerAppearanceChanged = false;
        TrackingConfidence = observation.Location.Confidence;
        return WithHeading(frame, Remember(frame, locator, observation, timestamp), timestamp);
    }

    private MinimapObservation WithHeading(Mat frame, MinimapObservation observation, long timestamp)
    {
        using var crop = new Mat(frame, observation.Region);
        var location = observation.Location;
        var arrow = _arrowRegion == observation.Region ? _currentArrow
            : MapLocator.DetectArrow(crop, location.PlayerPixel ?? new(location.Width / 2d, location.Height / 2d), true);
        if (arrow?.PixelCenter != null) _lastObservedPlayerAt = timestamp;
        location = MinimapDetector.RefinePlayerPixel(crop, location);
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
            // 已锁定时也不能在大地图的相同地形上延续定位。裁切输入不含左侧控件。
            if (automatic && MinimapDetector.IsFullMap(frame))
            {
                Reset();
                MatchState = "full_map";
                return null;
            }
            using var crop = new Mat(frame, previous.Region);
            var anchor = previous.Location.PlayerPixel ?? new MapPoint(crop.Width / 2d, crop.Height / 2d);
            _arrowRegion = previous.Region;
            _currentArrow = MapLocator.DetectArrow(crop, anchor, true);
            MatchState = _currentArrow == null ? "player_arrow_missing" : "terrain_motion_unconfirmed";
            // 仅游戏已锁定 HUD 可沿用确认过的中心；位置仍须由当前帧地形重新求得。
            // 攻略可能裁切或切镜头，继续要求玩家箭头。
            var referenceFresh = HasFreshReference(timestamp);
            // 地形仍可频繁重锚；沿用游戏玩家像素的期限只从最后一次真正看见箭头算起。
            var mayReuseAnchor = fixedPlayerCenter && _lastObservedPlayerAt is { } seen
                && timestamp - seen <= ReferenceLifetimeMs;
            // 攻略放大 HUD 后，蓝色楼层标记可能粘在箭头上。只从本帧可见轮廓补箭心，
            // 不把位置可信度当作方向可信度，仍须独立通过地形验证。
            var player = _currentArrow?.PixelCenter;
            if (player == null && referenceFresh && crop.Channels() == 3)
            {
                var body = MinimapDetector.FindCroppedPlayer(crop, anchor);
                if (body is { } center && !MinimapDetector.IsMapSymbol(crop, center)) player = center;
            }
            var visiblePlayer = player != null;
            if (player == null && mayReuseAnchor) player = anchor;
            if (player is { } currentAnchor)
            {
                var temporalStarted = Stopwatch.GetTimestamp();
                using var gray = TrackingImage(crop);
                using var icons = TrackingIcons(crop);
                if (referenceFresh && Translation(gray, icons, timestamp,
                    !allowGlobalSearch && fixedPlayerCenter && visiblePlayer ? crop : null) is { } motion)
                {
                    _lastShift = (motion.Shift, timestamp);
                    var delta = motion.Shift; _motionConfidence = motion.Confidence;
                    if (!allowGlobalSearch) LayerAppearanceChanged = HasLayerChange(gray, icons, delta);
                    var dx = delta.X * crop.Width / gray.Width; var dy = delta.Y * crop.Height / gray.Height;
                    var p = previous.Location;
                    tracked = previous with { Location = p with { Tx = p.Tx - p.A * dx + p.B * dy, Ty = p.Ty - p.B * dx - p.A * dy, PlayerPixel = currentAnchor } };
                }
                temporalMs = Stopwatch.GetElapsedTime(temporalStarted).TotalMilliseconds;
                var verifyInterval = TrackingConfidence >= .8 ? 1500 : 500;
                if (tracked == null || timestamp - _referenceTime >= verifyInterval)
                {
                    // 邻域与全图各自节流。已有本帧有效位移时不等待共享的全图索引。
                    var useLocal = _local != null && timestamp - _lastLocalAttempt >= (tracked == null ? 80 : 300);
                    var useGlobal = allowGlobalSearch && tracked == null && timestamp - _lastAttempt >= 300;
                    if (useLocal) _lastLocalAttempt = timestamp;
                    // 位移只缩小本帧地标核对的范围。参考过期、箭心被遮住或通道明暗变化时
                    // 不能用这条路径重建参考，交由原有的邻域与跨层搜索处理。
                    var hint = !allowGlobalSearch && visiblePlayer && !LayerAppearanceChanged && MapLocator.CanEnlarge(crop.Size())
                        ? tracked?.Location : null;
                    var fix = MapLocator.LocateCropped(crop, useLocal ? _local : null, useGlobal ? locator : null,
                        out local, out global, playerPixel: currentAnchor, retrySmall: tracked == null, trackedPose: hint);
                    if (useGlobal && (fix == null || global != default)) _lastAttempt = timestamp;
                    if (fix != null)
                    {
                        // 缩放动画下无法用平移跟踪。若本帧邻域已解出位姿，先消除缩放和位移，
                        // 只有对齐后确实改变或可见地形不足时才重新做跨图检索。
                        if (!allowGlobalSearch && tracked == null)
                            LayerAppearanceChanged = !referenceFresh ||
                                HasLayerChange(gray, icons, default, previous.Location, fix);
                        return Remember(frame, locator, new(previous.Region, fix), timestamp);
                    }
                    if (tracked == null)
                    {
                        MatchState = useGlobal ? "atlas_not_matched" : useLocal ? "local_not_matched" : "local_search_throttled";
                        // 看得见玩家，地形却连邻域也匹配不上。此时只标记值得尽早全图搜索，
                        // 不能据此沿用坐标，也不能把黑屏、被遮挡的箭头当成传送。
                        if (!allowGlobalSearch && visiblePlayer && referenceFresh && useLocal)
                            LayerAppearanceChanged = HasLayerChange(gray, icons, default);
                    }
                }
            }
            if (tracked != null) { UsedTemporalMatch = true; MatchState = "terrain_tracked"; return tracked; }
            // 短暂遮挡保留绝对参考；下一帧需重新验证位移。
            _lastShift = null;
            if (timestamp - _referenceTime < ReferenceLifetimeMs) return null;
            ClearReference();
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
            var fix = MapLocator.LocateCropped(frame, _local, locator, out local, out global,
                requirePlayerArrow: true, retrySmall: true);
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
        ClearReference();
        using var crop = new Mat(frame, found.Region);
        _gray = TrackingImage(crop); _icons = TrackingIcons(crop);
        _referencePatches = SelectPatches(_gray, _icons);
        _maskedMotion = new MaskedTerrainMotion(_gray, _icons);
        // 只保留原尺寸的色差图。需要复核时再放大并创建梯度索引。
        if (MapLocator.CanEnlarge(crop.Size()) && crop.Channels() == 3)
            _referenceChroma = MapLocator.Query.Chroma(crop);
        _reference = found; _referenceTime = timestamp;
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
        using var mask = MapIconMask.Create(crop, maskEdgeLabels: MapLocator.CanEnlarge(crop.Size()));
        if (MinimapDetector.IsTinyCrop(crop.Size()))
        {
            // 极小 HUD 为满足取点尺寸保留了圆周外的像素。固定标字和游戏画面
            // 不参与地图位移估计，也不能据此判定玩家换层。
            using var outside = new Mat(crop.Size(), MatType.CV_8UC1, Scalar.White);
            Cv2.Circle(outside, new(crop.Width / 2, crop.Height / 2), (int)(crop.Width * .39), Scalar.Black, -1);
            mask.SetTo(Scalar.White, outside);
        }
        var scaled = new Mat();
        Cv2.Resize(mask, scaled, new(256, 256), interpolation: InterpolationFlags.Nearest); return scaled;
    }

    private static Mat TrackingImage(Mat crop)
    {
        using var gray = new Mat(); Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        var result = new Mat(); Cv2.Resize(gray, result, new(256, 256)); return result;
    }

    // 切层可能仅有几段通道同时亮起、变暗。即使共享的墙体仍可跟踪，也要检查
    // 已对齐的整个环带。分块统计能排除单个标记，仅用于触发本帧独立复核。
    private bool HasLayerChange(Mat gray, Mat icons, MapPoint delta, MapLocation? from = null, MapLocation? to = null)
    {
        var old = _gray!.AsRows<byte>();
        var current = gray.AsRows<byte>();
        var previousMask = _icons!.AsRows<byte>();
        var mask = icons.AsRows<byte>();
        var dx = (int)Math.Round(delta.X);
        var dy = (int)Math.Round(delta.Y);
        Span<byte> changes = stackalloc byte[64];
        changes.Clear();
        // 小图压缩后，几条通道可能同时变亮或变暗，却没有足够多的高对比度像素。
        // 每块最多 8×8 个采样点，累加有符号票数让轻微错位引起的正负差异抵消。
        var tiny = _reference != null && MinimapDetector.IsTinyCrop(_reference.Region.Size);
        Span<sbyte> tone = stackalloc sbyte[64];
        tone.Clear();
        var shift = 0;
        var changed = 0;
        var blocks = 0;
        var samples = 0;
        // 同坐标的上下层在中心可能完全重合。向外检查到半径的 7/8，
        // 覆盖靠近边缘的上下行通道，仍排除最外圈的边框和标字。
        const int extent = 112;
        for (var y = 128 - extent; y <= 128 + extent; y += 4)
        for (var x = 128 - extent; x <= 128 + extent; x += 4)
        {
            var u = x + dx;
            var v = y + dy;
            if (from != null && to != null)
            {
                var p = from.ToAtlas(new((x + .5) * from.Width / 256 - .5, (y + .5) * from.Height / 256 - .5));
                var q = to.ToMinimap(p);
                u = (int)Math.Floor((q.X + .5) * 256 / to.Width);
                v = (int)Math.Floor((q.Y + .5) * 256 / to.Height);
                if ((uint)u >= 256 || (uint)v >= 256) continue;
            }
            static int Radius2(int a, int b) => (a - 128) * (a - 128) + (b - 128) * (b - 128);
            if (Radius2(x, y) is < 1024 or > extent * extent || Radius2(u, v) is < 1024 or > extent * extent
                || previousMask[y][x] != 0 || mask[v][u] != 0) continue;
            samples++;
            var difference = current[v][u] - old[y][x];
            var cell = y / 32 * 8 + x / 32;
            if (tiny && Math.Abs(difference) > 20)
            {
                var direction = Math.Sign(difference);
                tone[cell] += (sbyte)direction;
                shift += direction;
            }
            if (Math.Abs(difference) <= 28) continue;
            changed++;
            if (++changes[cell] == 16) blocks++;
        }
        if (samples < 256 || changed > samples * .35 || blocks >= 4 && changed > samples * .08) return true;
        if (!tiny || Math.Abs(shift) <= samples * .10) return false;
        var polarity = Math.Sign(shift);
        var distinct = 0;
        foreach (var count in tone)
            if (count * polarity >= 16 && ++distinct >= 4) return true;
        return false;
    }

    // 多块地形必须一致平移；中心箭头、圆周边框以及少数固定图标不参与投票。
    private static List<Point> SelectPatches(Mat reference, Mat referenceIcons)
    {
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
        var selected = new List<Point>();
        foreach (var patch in patches.OrderByDescending(p => p.Texture))
        {
            if (selected.Any(p => Math.Abs(p.X - patch.X) < PatchSide && Math.Abs(p.Y - patch.Y) < PatchSide)) continue;
            selected.Add(new(patch.X, patch.Y));
            if (selected.Count == 12) break;
        }
        return selected;
    }

    private (MapPoint Shift, double Confidence)? Translation(Mat current, Mat currentIcons, long timestamp, Mat? crop)
    {
        var match = MatchPatches(current, currentIcons, default, DefaultSearchRadius, out var narrowShift);
        if (match == null && _lastShift is { } last && timestamp > last.Timestamp
            && timestamp - last.Timestamp <= GuidedShiftLifetimeMs
            && Math.Max(Math.Abs(last.Shift.X), Math.Abs(last.Shift.Y)) >= 20)
        {
            // 只移动搜索窗口。每个候选位置仍由同一张绝对参考图独立验证。
            var center = new Point((int)Math.Round(last.Shift.X), (int)Math.Round(last.Shift.Y));
            match = MatchPatches(current, currentIcons, center, 24, out _);
        }
        if (match != null) return match;
        var fallback = _maskedMotion!.Find(current, currentIcons, narrowShift, out var grayCandidate);
        // 只在已确认的小窗中复核。水面和半透明建筑可能没有清晰的明暗边界。
        // 色差图从绝对参考帧独立搜索，须通过同样的唯一峰、梯度与覆盖面要求。
        if (fallback != null || grayCandidate == null || crop == null || _referenceChroma == null
            || crop.Channels() != 3) return fallback;
        if (_colorMotion == null)
        {
            ScaleChroma(_referenceChroma, _gray!);
            _colorMotion = new MaskedTerrainMotion(_referenceChroma, _icons!);
        }
        using var chroma = MapLocator.Query.Chroma(crop);
        ScaleChroma(chroma, current);
        if (_colorMotion.Find(chroma, currentIcons, narrowShift, out _) is not { } color
            || Math.Abs(color.Shift.X - grayCandidate.Value.X) > 2
            || Math.Abs(color.Shift.Y - grayCandidate.Value.Y) > 2
            || HasLayerChange(current, currentIcons, color.Shift)) return null;
        return color;

        static void ScaleChroma(Mat channel, Mat gray)
        {
            // 极小图保留色带本身，避免压缩产生的亮度方块覆盖水面的细线。
            // 其余选区还可以用较弱的亮度边界区分同色建筑。
            var tiny = MinimapDetector.IsTinyCrop(channel.Size());
            Cv2.Resize(channel, channel, gray.Size(), interpolation: InterpolationFlags.Cubic);
            if (!tiny) Cv2.AddWeighted(channel, 1, gray, .5, 0, channel);
        }
    }

    private (MapPoint Shift, double Confidence)? MatchPatches(Mat current, Mat currentIcons, Point center, int radius,
        out MapPoint? narrowShift)
    {
        narrowShift = null;
        Span<(double X, double Y, int Px, int Py, double Score)> matches = stackalloc (double, double, int, int, double)[12];
        var matchCount = 0;
        using var scores = new Mat();
        foreach (var patchCenter in _referencePatches)
        {
            var px = patchCenter.X; var py = patchCenter.Y;
            var patchLeft = px - PatchSide / 2; var patchTop = py - PatchSide / 2;
            var searchLeft = Math.Max(0, patchLeft + Math.Max(-64, center.X - radius));
            var searchTop = Math.Max(0, patchTop + Math.Max(-64, center.Y - radius));
            var searchRight = Math.Min(current.Width, patchLeft + Math.Min(64, center.X + radius) + PatchSide);
            var searchBottom = Math.Min(current.Height, patchTop + Math.Min(64, center.Y + radius) + PatchSide);
            if (searchRight - searchLeft <= PatchSide + 1 || searchBottom - searchTop <= PatchSide + 1) continue;
            using var patch = new Mat(_gray!, new Rect(patchLeft, patchTop, PatchSide, PatchSide));
            using var search = new Mat(current, new Rect(searchLeft, searchTop, searchRight - searchLeft, searchBottom - searchTop));
            Cv2.MatchTemplate(search, patch, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var peak, out _, out var point);
            if (peak < .82 || point.X == 0 || point.Y == 0 || point.X == scores.Width - 1 || point.Y == scores.Height - 1) continue;
            using var currentExcluded = new Mat(currentIcons, new Rect(searchLeft + point.X, searchTop + point.Y, PatchSide, PatchSide));
            if (Cv2.CountNonZero(currentExcluded) > 32 * 32 * .08) continue;
            double Refine(float left, float mid, float right)
            {
                var d = left - 2 * mid + right;
                return Math.Abs(d) < 1e-6 ? 0 : Math.Clamp(.5 * (left - right) / d, -.5, .5);
            }
            var dx = searchLeft - patchLeft + point.X + Refine(scores.At<float>(point.Y, point.X - 1), scores.At<float>(point.Y, point.X), scores.At<float>(point.Y, point.X + 1));
            var dy = searchTop - patchTop + point.Y + Refine(scores.At<float>(point.Y - 1, point.X), scores.At<float>(point.Y, point.X), scores.At<float>(point.Y + 1, point.X));
            matches[matchCount++] = (dx, dy, px, py, peak);
        }

        var best = 0;
        var bestCount = 0;
        for (var i = 0; i < matchCount; i++)
        {
            var count = 0;
            for (var j = 0; j < matchCount; j++)
                if (Math.Abs(matches[i].X - matches[j].X) < 1.5 && Math.Abs(matches[i].Y - matches[j].Y) < 1.5)
                    count++;
            if (count <= bestCount) continue;
            best = i;
            bestCount = count;
        }
        if (bestCount < 3) return null;

        var minX = int.MaxValue; var maxX = int.MinValue;
        var minY = int.MaxValue; var maxY = int.MinValue;
        double shiftX = 0, shiftY = 0, similarity = 0;
        foreach (var match in matches[..matchCount])
        {
            if (Math.Abs(matches[best].X - match.X) >= 1.5 || Math.Abs(matches[best].Y - match.Y) >= 1.5) continue;
            minX = Math.Min(minX, match.Px); maxX = Math.Max(maxX, match.Px);
            minY = Math.Min(minY, match.Py); maxY = Math.Max(maxY, match.Py);
            shiftX += match.X; shiftY += match.Y; similarity += match.Score;
        }
        var shift = new MapPoint(shiftX / bestCount, shiftY / bestCount);
        if (bestCount < 4 || maxX - minX < 80 || maxY - minY < 80)
        {
            narrowShift = shift;
            return null;
        }
        return (shift, Math.Min(1, bestCount / 6d) * (similarity / bestCount));
    }

    public void Reset()
    {
        ResetRegion();
        _local?.Dispose(); _local = null; _localOrigin = null;
    }

    /// <summary>同一来源改变搜索选区时清空像素参考，保留绝对地图的邻域描述子。</summary>
    public void ResetRegion()
    {
        _frameSize = default; _lastObservedPlayerAt = null;
        ClearReference();
        _lastAttempt = _lastLocalAttempt = -1000;
        _failedFrames = 0; TrackingConfidence = 0;
        Diagnostics = new(0, 0, 0, 0, 0, null);
    }
    private void ClearReference()
    {
        _reference = null; _lastShift = null; _referencePatches = []; _maskedMotion = null;
        ClearColorReference();
        _gray?.Dispose(); _gray = null;
        _icons?.Dispose(); _icons = null;
    }

    private void ClearColorReference()
    {
        _colorMotion = null;
        _referenceChroma?.Dispose(); _referenceChroma = null;
    }

    public void Dispose() => Reset();
}
