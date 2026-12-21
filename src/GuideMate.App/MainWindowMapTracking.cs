using GuideMate.Vision;
using Cv = OpenCvSharp;
using Drawing = System.Drawing;

namespace GuideMate.App;

public sealed partial class MainWindow
{
    private const int GuideMapFreshnessMs = 1000;
    private const int GameMapFreshnessMs = 500;
    private const int MapFullSearchDelayMs = 900;
    private const int GuideCropDelayMs = 800;
    private const int MapConfirmationCropTimeoutMs = 1800;
    private sealed class MapLane
    {
        public readonly MinimapTracker Tracker = new();
        public readonly MapTrackConfirmation Confirmation = new();
        public readonly MapHeadingConfirmation Heading = new();
        public readonly MapEvidenceWindow Evidence = new();
        public bool Busy;
        public bool FixedPlayerCenter, LiveCapture;
        public MinimapObservation? PendingRegion;
        public (MinimapOverlap Terrain, long Stamp, long Ready)? WorkerOverlap;
        public OverlapFrame? Overlap;
        public (OnlineFrameCapture Frame, ArrowRegion? Region, long Completed)? NextGuide;
        public (GameMapCapture.PixelFrame Frame, ArrowRegion? Region, long Completed)? NextGame;
        public int Revision, LastSourceReset, WorkerRevision = -1;
        public MapLocation? WorkerLocation, PendingMapLocation;
        public bool WorkerHasCurrentMap, WorkerCanVerifyPendingMap, WorkerCanRetryTerrain, WorkerRetriedSwitch;
        public long? LastMapSearch, WorkerLocalRetryUntil, WorkerLocationTime;
        public (long Fix, long Search)? WorkerConflictRetry;
        public string? LastConfirmedMapId;
        public ArrowRegion? CaptureRegion;
        public MapLocation? Position;
        public long Stamp, FailureSince;
        public long? GuideCropStarted;
        public long? LastSampleStarted;
        public double VideoTime;
        public Drawing.Rectangle MarkerBounds;
        public Cv.Size SourceSize;
        public string? LastFrameId;
        public bool LastFrameLocated;
        public bool SearchingRegion;
        public long LastExpansion;
        public double MotionSpeed;
        public int GuideInterval = 160;
    }

    private sealed record MapFrameResult(MinimapObservation? Observation, Cv.Size Size, double Confidence, bool WidenSearch,
        bool Temporal, string MatchState, MapTrackingDiagnostics Diagnostics)
    {
        public bool SceneConfirmed { get; init; }
        public bool ScenePending { get; init; }
        public Cv.Rect? UnmappedRegion { get; init; }
        public MinimapOverlap? Overlap { get; init; }
        public IReadOnlyList<string>? MapCandidates { get; init; }
    }

    private readonly record struct MapSampleTiming(long Started, long Captured, long? CaptureStarted = null,
        long? WorkerQueued = null, long? WorkerStarted = null, long? VisionStarted = null, long? WorkerFinished = null);

    private long _drawnGuideStamp, _drawnGameStamp;

    private static void ResetMapLane(MapLane lane)
    {
        ResetMapSearch(lane);
        lane.LastSourceReset = lane.Revision;
        lane.LastConfirmedMapId = null;
        lane.SourceSize = default;
        lane.LastSampleStarted = null;
    }

    private static void ResetMapSearch(MapLane lane)
    {
        lane.Revision++; lane.CaptureRegion = null; lane.Position = null;
        lane.GuideCropStarted = null;
        lane.Overlap = null;
        lane.NextGuide = null;
        lane.NextGame?.Frame.Dispose();
        lane.NextGame = null;
        lane.Stamp = 0; lane.FailureSince = 0; lane.Confirmation.Reset();
        lane.Heading.Reset();
        lane.LastFrameId = null; lane.LastFrameLocated = false; lane.SearchingRegion = false; lane.MotionSpeed = 0; lane.GuideInterval = 160;
    }

    private void DisposeStoppedMap()
    {
        // 只在两路后台调用均退出后释放共享索引和各自的原生图像资源。
        if (_mapRunning || _mapBusy || _guideMap.Busy || _gameMap.Busy) return;
        _mapLocator?.Dispose(); _mapLocator = null;
        _mapAtlasSet?.Dispose(); _mapAtlasSet = null;
        _mapCacheInUse?.Dispose(); _mapCacheInUse = null;
        if (_mapCacheCleanupPending)
        {
            _mapCacheCleanupPending = false;
            _ = BuiltInMapAssets.PruneOldCachesAsync(_dataPath, default);
        }
        _guideMap.Tracker.Reset(); _gameMap.Tracker.Reset();
        _guideMap.Evidence.Clear(); _gameMap.Evidence.Clear();
        _guideMap.WorkerOverlap = _gameMap.WorkerOverlap = null;
    }

    private bool MapContextReady()
    {
        if (!_mapRunning) return false;
        var handle = GameMapCapture.ForegroundGame();
        if (_closing || !IsVisible || WindowState == WindowState.Minimized || _videoSeeking || handle == 0)
        {
            ResetMapLane(_guideMap); ResetMapLane(_gameMap); _mapSampleTime = 0;
            HideMapMarker(_closing ? "closing" : !IsVisible ? "app_hidden" : WindowState == WindowState.Minimized ? "app_minimized"
                : _videoSeeking ? "video_seeking" : "game_not_foreground"); return false;
        }
        if (_mapMediaKey != _mediaKey || _mapVideoGeneration != _onlineGeneration)
        {
            ResetMapLane(_guideMap); _mapSampleTime = 0; HideMapMarker("media_changed");
            _mapMediaKey = _mediaKey; _mapVideoGeneration = _onlineGeneration;
        }
        var bounds = GameMapCapture.Bounds(handle);
        if (handle != _mapGameHandle || bounds != _mapBounds)
        {
            ResetMapLane(_gameMap); HideMapMarker("game_window_changed");
            _mapGameHandle = handle; _mapBounds = bounds;
        }
        return true;
    }

    private static string? MapPositionUnavailableReason(MapLane guide, MapLane game, long timestamp, double videoPosition, double rate)
    {
        if (guide.Position == null) return "guide_position_unavailable";
        if (game.Position == null) return "game_position_unavailable";
        if (guide.Position.MapId != game.Position.MapId) return "map_layer_mismatch";
        if (timestamp - guide.Stamp > GuideMapFreshnessMs) return "guide_expired";
        if (timestamp - game.Stamp > GameMapFreshnessMs) return "game_expired";
        return Math.Abs(videoPosition - guide.VideoTime) > Math.Max(1, rate * .8) ? "video_time_mismatch" : null;
    }

    private void RenderMapPosition()
    {
        if (!MapContextReady()) return;
        var now = Environment.TickCount64;
        if (RenderMapOverlap(now)) return;
        if (MapPositionUnavailableReason(_guideMap, _gameMap, now, _position, _settings.Rate) is { } reason)
        {
            HideMapMarker(reason);
            if (_mapAtlasSet != null)
            {
                var guideName = _guideMap.Position is { } guideFix && now - _guideMap.Stamp <= GuideMapFreshnessMs
                    && reason != "video_time_mismatch" ? MapDisplayName(guideFix.MapId) : "重新定位中";
                var gameName = _gameMap.Position is { } gameFix && now - _gameMap.Stamp <= GameMapFreshnessMs
                    ? MapDisplayName(gameFix.MapId) : "重新定位中";
                _mapStatus.Text = $"攻略 · {guideName}　玩家 · {gameName}"
                    + (reason == "map_layer_mismatch" ? "\n攻略和玩家位于不同地图或楼层。" : "");
            }
            return;
        }
        var guide = _guideMap.Position!; var game = _gameMap.Position!;
        if (_mapMarker?.IsVisible == true && _drawnGuideStamp == _guideMap.Stamp && _drawnGameStamp == _gameMap.Stamp) return;
        _mapMarker?.SetHeading(guide.PlayerHeading, game);
        _mapMarker?.Update(_gameMap.MarkerBounds, game, guide.Position);
        if (_mapDebug != null && _mapMarker?.IsVisible == true && _drawnGameStamp != _gameMap.Stamp)
            TraceMap("overlay_updated", new { gameCaptureToUpdateMs = Environment.TickCount64 - _gameMap.Stamp,
                gameMap = game.MapId, guideMap = guide.MapId });
        TraceMapDisplay(guide.PlayerHeading == null ? "dot" : "arrow");
        _drawnGuideStamp = _guideMap.Stamp; _drawnGameStamp = _gameMap.Stamp;
        _mapStatus.Text = $"{MapDisplayName(guide.MapId)}\n攻略 ({guide.Position.X:0}, {guide.Position.Y:0}) · 玩家 ({game.Position.X:0}, {game.Position.Y:0})";
    }

    private static MapFrameResult LocateMapFrame(MapLane lane, int revision,
        Cv.Mat image, MapLocator locator, bool automatic, bool cropped, bool gameHud, long timestamp)
    {
        PrepareMapFrame(lane, revision);
        return TrackMapFrame(lane, image, locator, automatic, cropped, gameHud, timestamp, allowGlobalSearch: true);
    }

    private static MapFrameResult TrackMapFrame(MapLane lane, Cv.Mat image, MapLocator locator, bool automatic, bool cropped,
        bool gameHud, long timestamp, bool allowGlobalSearch)
    {
        // 手动游戏选区也可在锁定后复用玩家像素。整窗、自动扩区和攻略仍需找到箭头。
        var fixedManualCenter = lane.FixedPlayerCenter && !automatic && !gameHud;
        var observation = cropped ? lane.Tracker.LocateCropped(image, locator, timestamp, lane.FixedPlayerCenter, allowGlobalSearch)
            : lane.Tracker.Locate(image, locator, automatic, gameHud, timestamp, fixedManualCenter, allowGlobalSearch);
        return new(observation, image.Size(), lane.Tracker.TrackingConfidence, lane.Tracker.NeedsWiderSearch,
            lane.Tracker.UsedTemporalMatch, lane.Tracker.MatchState, lane.Tracker.Diagnostics);
    }

    private static void PrepareMapFrame(MapLane lane, int revision)
    {
        // 该路一次只允许一个后台任务；UI 只修改 Revision，不直接重置正在使用的 Tracker。
        if (lane.WorkerRevision == revision) return;
        // 同一来源扩区或退回整帧时丢弃图像坐标，邻域底图仍可验证新画面。
        if (lane.WorkerRevision < lane.LastSourceReset)
        {
            lane.Tracker.Reset();
            lane.WorkerLocation = null;
            lane.WorkerLocationTime = null;
            lane.WorkerConflictRetry = null;
            lane.WorkerHasCurrentMap = false;
            lane.LastMapSearch = null;
        }
        else lane.Tracker.ResetRegion();
        lane.PendingMapLocation = null;
        lane.PendingRegion = null;
        lane.Evidence.Clear();
        lane.WorkerCanVerifyPendingMap = false;
        lane.WorkerCanRetryTerrain = false;
        lane.WorkerOverlap = null;
        lane.WorkerRetriedSwitch = false;
        lane.WorkerLocalRetryUntil = null;
        lane.WorkerRevision = revision;
    }

    private bool ExpandMapSearch(MapLane lane, ArrowRegion? region, bool automatic, bool requested, long timestamp)
    {
        if (!automatic || !requested || region == null || lane.SearchingRegion) return false;
        // 切镜头或缩放后，新箭心可能在原来的选区之外。多图模式重新测量整帧，
        // 只重置运行时裁切，保留尚未过期的楼层提示以及手动校准。
        if (_mapAtlasSet != null)
        {
            ResetMapSearch(lane);
            if (!lane.FixedPlayerCenter) lane.GuideInterval = 80;
            TraceMap(lane.FixedPlayerCenter ? "game_crop_lost" : "guide_crop_lost");
            return true;
        }
        if (timestamp - lane.LastExpansion < 2500) return false;
        var x = Math.Max(0, region.X - region.Width * .35); var y = Math.Max(0, region.Y - region.Height * .35);
        var right = Math.Min(1, region.X + region.Width * 1.35); var bottom = Math.Min(1, region.Y + region.Height * 1.35);
        lane.Revision++; lane.CaptureRegion = new(x, y, right - x, bottom - y);
        lane.SearchingRegion = true; lane.LastExpansion = timestamp; lane.FailureSince = timestamp; lane.LastFrameId = null;
        if (_mapDebug != null) TraceMap("search_expanded", new { lane = ReferenceEquals(lane, _guideMap) ? "guide" : "game", region = lane.CaptureRegion });
        return true;
    }

    private static bool DeferGuideCrop(MapLane lane, Cv.Size frame, Cv.Rect region, long timestamp)
    {
        // 传送或菜单结束后，攻略常短暂露出原尺寸 HUD，再将其放大。
        // 仅暂缓缩小采集范围，已确认位置照常显示。重复复核不能把计时推迟。
        if (lane.FixedPlayerCenter || region.Width > frame.Height * .28) return false;
        lane.GuideCropStarted ??= timestamp;
        return timestamp - lane.GuideCropStarted.Value is >= 0 and < GuideCropDelayMs;
    }

    private static bool ResetMapSearchIfStalled(MapLane lane, long timestamp, bool scenePending, bool automaticCrop)
    {
        // 多次互不相容的候选不能无限续期旧裁切。整帧和手动选区继续等待正常确认。
        if (scenePending && !automaticCrop)
        {
            lane.FailureSince = 0;
            return false;
        }

        if (lane.FailureSince == 0) lane.FailureSince = timestamp;
        var timeout = scenePending ? MapConfirmationCropTimeoutMs : MapFullSearchDelayMs;
        if (timestamp - lane.FailureSince < timeout) return false;
        // 淡入时首次楼层冲突可能恰好撞上旧裁切超时。只沿用本帧获准的下一拍搜索，
        // 不让已清空的裁切和候选参与新一轮确认。普通失败和再次冲突仍等完整间隔。
        if (automaticCrop && !scenePending && lane.WorkerRevision == lane.Revision && lane.WorkerCanRetryTerrain
            && lane.WorkerConflictRetry is { } retry && retry.Fix == lane.WorkerLocationTime && retry.Search == timestamp)
            lane.LastMapSearch = timestamp - (MapSearchIntervalMs - GameMapIntervalMs);
        ResetMapSearch(lane);
        return true;
    }

    private MapLocation? AcceptMapFrame(MapLane lane, MinimapObservation? observation, Cv.Size size,
        ArrowRegion? capturedRegion, bool automatic, long timestamp, bool guide, bool widenSearch = false,
        bool sceneConfirmed = false, bool scenePending = false)
    {
        lane.Overlap = null;
        if (observation == null)
        {
            // 游戏无新位置时不冻结屏幕圆点；攻略短暂丢帧允许游戏继续投影最近的世界坐标。
            if (!guide || _mapAtlasSet != null || timestamp - lane.Stamp > 400) lane.Position = null;
            if (_mapAtlasSet != null)
            {
                lane.Confirmation.Reset(); lane.Heading.Reset();
                lane.LastFrameId = null; lane.LastFrameLocated = false;
            }
            if (!scenePending && ExpandMapSearch(lane, capturedRegion, automatic, widenSearch, timestamp)) return null;
            if (ResetMapSearchIfStalled(lane, timestamp, scenePending, automatic && capturedRegion != null))
            {
                HideMapMarker(guide ? "guide_full_search" : "game_full_search");
                _mapStatus.Text = guide ? "攻略地图丢失，重新搜索完整画面…" : "游戏地图丢失，重新搜索完整窗口…";
            }
            return null;
        }
        lane.FailureSince = 0;
        if (sceneConfirmed)
        {
            lane.Confirmation.Reset(); lane.Heading.Reset();
            if (lane.LastConfirmedMapId != observation.Location.MapId)
                TraceMap("map_scene_changed", new { lane = guide ? "guide" : "game", previous = lane.LastConfirmedMapId, current = observation.Location.MapId });
            lane.LastConfirmedMapId = observation.Location.MapId;
        }
        var position = lane.Confirmation.Accept(observation.Location);
        if (sceneConfirmed) position = observation.Location;
        if (position != null) position = position with { PlayerHeading = lane.Heading.Accept(position.PlayerHeading, position.HeadingConfidence, timestamp) };
        lane.Position = position;
        if (_mapDebug != null) TraceMap("confirmation", new { lane = guide ? "guide" : "game", accepted = position != null,
            rawHeading = observation.Location.PlayerHeading, headingConfidence = observation.Location.HeadingConfidence,
            acceptedHeading = position?.PlayerHeading });
        if (position == null) { HideMapMarker(guide ? "guide_confirmation_pending" : "game_confirmation_pending"); return null; }
        lane.Stamp = timestamp;
        if (automatic && (capturedRegion == null || lane.SearchingRegion))
        {
            var r = observation.Region;
            if (guide && _mapAtlasSet != null && capturedRegion == null && DeferGuideCrop(lane, size, r, timestamp))
                return position;
            var basis = capturedRegion ?? new ArrowRegion(0, 0, 1, 1);
            lane.CaptureRegion = new(basis.X + (double)r.X / size.Width * basis.Width, basis.Y + (double)r.Y / size.Height * basis.Height,
                (double)r.Width / size.Width * basis.Width, (double)r.Height / size.Height * basis.Height);
            lane.SearchingRegion = false;
            if (_mapDebug != null) TraceMap("region_locked", new { lane = guide ? "guide" : "game", region = lane.CaptureRegion });
        }
        else ExpandMapSearch(lane, capturedRegion, automatic, widenSearch, timestamp);
        return position;
    }

    private static void ScheduleGuide(MapLane lane, MapLocation? next, double confidence, bool paused, long timestamp)
    {
        if (next != null && lane.Position is { } previous && next.MapId == previous.MapId && lane.Stamp > 0)
        {
            var p = next.ToMinimap(previous.Position);
            var anchor = next.PlayerPixel ?? new MapPoint(next.Width / 2d, next.Height / 2d);
            var speed = Math.Sqrt(Math.Pow(p.X - anchor.X, 2) + Math.Pow(p.Y - anchor.Y, 2))
                * 240 / next.Width / Math.Max(.08, (timestamp - lane.Stamp) / 1000d);
            lane.MotionSpeed = .5 * lane.MotionSpeed + .5 * speed;
        }
        var turning = next?.PlayerHeading is { } angle && next.MapId == lane.Position?.MapId && lane.Position?.PlayerHeading is { } oldAngle
            && Math.Abs((angle - oldAngle + 540) % 360 - 180) > 15;
        lane.GuideInterval = next == null || confidence < .7 || turning ? 80 : paused ? 400
            : lane.MotionSpeed > 12 ? 80 : lane.MotionSpeed > 2 ? 160 : 300;
    }

    private static long? RecordMapSampleStart(MapLane lane, long started)
    {
        var gap = started - lane.LastSampleStarted;
        lane.LastSampleStarted = started;
        return gap;
    }

    private static bool IsCurrentGuideMapSource(string expectedMediaKey, string currentMediaKey, int expectedGeneration,
        int currentGeneration, bool seeking, string? capturedMediaKey) =>
        !seeking && expectedMediaKey == currentMediaKey && expectedGeneration == currentGeneration
        && (capturedMediaKey == null || capturedMediaKey == expectedMediaKey);

    // 识别线程只处理一帧。慢搜索期间 UI 保留本来源最新的一帧，停止时先等原生查询退出。
    private async Task<T> AwaitMapWorkAsync<T>(Task<T> work, MapLane lane, int revision, bool prefetch, Func<Task> capture)
    {
        if (!prefetch) return await work;
        try
        {
            while (!work.IsCompleted && _mapRunning && revision == lane.Revision)
            {
                if (await Task.WhenAny(work, Task.Delay(100)) == work || !MapContextReady() || revision != lane.Revision) break;
                await capture();
            }
        }
        catch
        {
            // 取待处理帧失败也要等识别退出，才能归还这一侧的原生索引。
            await work;
            throw;
        }
        return await work;
    }

    // 识别线程完成到 UI 接收之间也可能过期，此时原图只能提供下一帧的搜索位置。
    private static MapFrameResult CheckMapDeliveryAge(MapLane lane, MapFrameResult result, long age, int freshness)
    {
        if (!lane.LiveCapture || age <= freshness) return result;
        if (result.Overlap != null)
        {
            if (lane.WorkerOverlap is { } sample && ReferenceEquals(sample.Terrain, result.Overlap))
                lane.WorkerOverlap = (sample.Terrain, sample.Stamp, sample.Stamp + age);
            return result with { Overlap = null };
        }
        if (result.Observation is not { } obs) return result;
        lane.WorkerHasCurrentMap = false;
        lane.WorkerLocationTime = null;
        lane.WorkerLocalRetryUntil = null;
        lane.PendingMapLocation = obs.Location;
        lane.PendingRegion = obs;
        lane.WorkerCanVerifyPendingMap = true;
        return result with { Observation = null, SceneConfirmed = false, ScenePending = true,
            MatchState = "map_delivery_expired", WidenSearch = false };
    }

    // 绝对候选和相对地形共用从截图开始的时限，含识别返回后等待界面接收的时间。
    // 节流帧复用的裁切不算新锚点。超过时限时让两路采样入口丢弃旧任务并重新取图。
    private static bool HasPendingMapSample(MapLane lane, MapFrameResult result, long stamp, long delivered) =>
        delivered - stamp is >= 0 and < MapConfirmationCropTimeoutMs
        && (result.ScenePending || result.Overlap != null || lane.WorkerOverlap is { } anchor && anchor.Stamp == stamp);

    private async Task SampleGuideMapAsync(long started)
    {
        var lane = _guideMap;
        if (lane.Busy || _mapBusy || (_mapLocator == null && _mapAtlasSet == null) || !MapContextReady()) return;
        lane.Busy = true;
        var sampleGap = RecordMapSampleStart(lane, started);
        var locator = _mapLocator; var maps = _mapAtlasSet; var generation = _mapGeneration; var revision = lane.Revision;
        var key = _mediaKey; var videoGeneration = _onlineGeneration;
        var automatic = _settings.AutoDetectMinimaps;
        var region = automatic ? lane.CaptureRegion : _settings.MapTracking?.GuideRegion;
        var expanded = lane.SearchingRegion;
        var cropped = automatic && region != null && !expanded;
        try
        {
            lane.LiveCapture = maps != null;
            var prefetch = lane.LiveCapture && lane.Position == null && lane.PendingRegion == null;
            var pending = lane.NextGuide;
            lane.NextGuide = null;
            var frame = pending is { } next && next.Region == region && Environment.TickCount64 - next.Frame.CaptureStarted <= 250
                ? next.Frame : await CaptureOnlineFrameSourceAsync(region, mapDetail: true, previousFrameId: lane.LastFrameId);
            var captured = pending is { } saved && ReferenceEquals(saved.Frame, frame) ? saved.Completed : Environment.TickCount64;
            if (!_mapRunning || generation != _mapGeneration || revision != lane.Revision) { TraceMap("guide_capture_discarded"); return; }
            if (!IsCurrentGuideMapSource(key, _mediaKey, videoGeneration, _onlineGeneration, _videoSeeking, frame?.MediaKey))
            {
                ResetMapLane(lane); HideMapMarker("guide_source_changed"); return;
            }
            if (frame == null)
            {
                lane.WorkerOverlap = null;
                TraceMapSample("guide", sampleGap, new(started, captured), null, "unavailable", cropped, expanded);
                lane.GuideInterval = 160;
                AcceptMapFrame(lane, null, default, region, automatic, captured, true);
                RenderMapPosition(); return;
            }

            var imageTime = frame.CaptureStarted;
            var sourceSize = new Cv.Size(frame.Width, frame.Height);
            var jumped = _mapSampleTime != 0 && Math.Abs(frame.Time - _mapVideoTime) > Math.Max(1, (imageTime - _mapSampleTime) / 1000d * _settings.Rate + .5);
            _mapVideoTime = frame.Time; _mapSampleTime = imageTime;
            if (jumped || lane.SourceSize != default && lane.SourceSize != sourceSize)
            {
                lane.SourceSize = sourceSize; ResetMapLane(lane); HideMapMarker(jumped ? "video_jump" : "video_size_changed"); return;
            }
            lane.SourceSize = sourceSize;
            if (frame.Method == "unchanged")
            {
                TraceMapSample("guide", sampleGap, new(started, captured, imageTime), null, "unchanged", cropped, expanded);
                if (!lane.LastFrameLocated) AcceptMapFrame(lane, null, default, region, automatic, imageTime, true);
                else if (lane.Position != null && Math.Abs(frame.Time - lane.VideoTime) < .15) lane.Stamp = imageTime;
                else lane.LastFrameId = null;
                lane.GuideInterval = frame.Paused ? 400 : Math.Min(160, lane.GuideInterval);
                RenderMapPosition(); return;
            }
            var workerQueued = Environment.TickCount64;
            var paired = PairedTerrain(lane, workerQueued);
            var work = Task.Run(() =>
            {
                var workerStarted = Environment.TickCount64;
                using var image = frame.CanvasData is { } canvas
                    ? DecodeMapCanvas(canvas)
                    : DecodeOnlinePreview(frame, region, mapDetail: true, out _);
                var visionStarted = Environment.TickCount64;
                var result = maps == null
                    ? LocateMapFrame(lane, revision, image, locator!, automatic, cropped, false, imageTime)
                    : LocateMapScene(lane, revision, image, maps, automatic, cropped, false, imageTime, paired);
                return (Result: result, Timing: new MapSampleTiming(started, captured, imageTime, workerQueued,
                    workerStarted, visionStarted, Environment.TickCount64));
            });
            var sample = await AwaitMapWorkAsync(work, lane, revision, prefetch, async () =>
            {
                var latest = await CaptureOnlineFrameSourceAsync(region, mapDetail: true);
                if (_mapRunning && revision == lane.Revision && latest != null
                    && IsCurrentGuideMapSource(key, _mediaKey, videoGeneration, _onlineGeneration, _videoSeeking, latest.MediaKey))
                    lane.NextGuide = (latest, region, Environment.TickCount64);
            });
            var delivered = Environment.TickCount64;
            if (!_mapRunning || generation != _mapGeneration || revision != lane.Revision) { TraceMap("guide_result_discarded"); return; }
            var result = CheckMapDeliveryAge(lane, sample.Result, delivered - imageTime, GuideMapFreshnessMs);
            var pendingSample = HasPendingMapSample(lane, result, imageTime, delivered);
            if (!IsCurrentGuideMapSource(key, _mediaKey, videoGeneration, _onlineGeneration, _videoSeeking, frame.MediaKey)
                || delivered - imageTime > 1200 && !pendingSample)
            {
                ResetMapLane(lane); HideMapMarker(delivered - imageTime > 1200 ? "guide_result_too_old" : "guide_source_changed"); return;
            }
            ScheduleGuide(lane, result.Observation?.Location, result.Confidence, frame.Paused, imageTime);
            var applied = AcceptMapFrame(lane, result.Observation, result.Size, region, automatic, imageTime, true, result.WidenSearch,
                result.SceneConfirmed, pendingSample) != null;
            if (applied)
            {
                lane.VideoTime = frame.Time;
                if (revision == lane.Revision) { lane.LastFrameId = frame.FrameId; lane.LastFrameLocated = true; }
            }
            else if (maps == null && result.Observation == null && revision == lane.Revision)
            { lane.LastFrameId = frame.FrameId; lane.LastFrameLocated = false; }
            TraceMapSample("guide", sampleGap, sample.Timing, result, frame.Method, cropped, expanded, applied, delivered);
            if (result.Overlap != null && revision == lane.Revision)
                await UpdateMapOverlapAsync(lane, result.Overlap, imageTime, frame.Time, default);
            RenderMapPosition();
        }
        catch (Exception ex)
        {
            if (_mapDebug != null) TraceMap("guide_error", new { type = ex.GetType().Name, code = ex.HResult });
            if (generation == _mapGeneration && revision == lane.Revision)
            { ResetMapLane(lane); HideMapMarker("guide_error"); _mapStatus.Text = "攻略地图识别失败：" + ex.Message; }
        }
        finally { lane.Busy = false; DisposeStoppedMap(); }
    }

    private async Task SampleGameMapAsync(long started)
    {
        var lane = _gameMap;
        if (lane.Busy || _mapBusy || (_mapLocator == null && _mapAtlasSet == null) || !MapContextReady()) return;
        lane.Busy = true;
        lane.FixedPlayerCenter = true;
        var sampleGap = RecordMapSampleStart(lane, started);
        var locator = _mapLocator; var maps = _mapAtlasSet; var generation = _mapGeneration; var revision = lane.Revision;
        var automatic = _settings.AutoDetectMinimaps;
        var region = automatic ? lane.CaptureRegion : _settings.MapTracking?.GameRegion;
        var expanded = lane.SearchingRegion;
        var cropped = automatic && region != null && !expanded;
        var handle = _mapGameHandle; var fullBounds = _mapBounds;
        try
        {
            var workerQueued = Environment.TickCount64;
            var paired = PairedTerrain(lane, workerQueued);
            lane.LiveCapture = maps != null;
            var prefetch = lane.LiveCapture && lane.Position == null && lane.PendingRegion == null;
            var pending = lane.NextGame;
            lane.NextGame = null;
            var work = Task.Run(() =>
            {
                var workerStarted = Environment.TickCount64;
                using var saved = pending?.Frame;
                var useSaved = pending is { } next && next.Region == region && next.Frame.Handle == handle
                    && workerStarted - next.Frame.CaptureStarted <= 200;
                using var capturedFrame = useSaved ? null : GameMapCapture.CapturePixels(handle, fullBounds, region);
                var frame = useSaved ? saved : capturedFrame;
                var captured = useSaved ? pending!.Value.Completed : Environment.TickCount64;
                if (frame == null)
                    return (Result: (MapFrameResult?)null, Bounds: Drawing.Rectangle.Empty, Timing: new MapSampleTiming(
                        started, captured, WorkerQueued: workerQueued, WorkerStarted: workerStarted, WorkerFinished: captured));
                var result = maps == null
                    ? LocateMapFrame(lane, revision, frame.Image, locator!, automatic, cropped, region == null, frame.CaptureStarted)
                    : LocateMapScene(lane, revision, frame.Image, maps, automatic, cropped, region == null, frame.CaptureStarted, paired);
                return (Result: (MapFrameResult?)result, frame.Bounds, Timing: new MapSampleTiming(started, captured,
                    frame.CaptureStarted, workerQueued, workerStarted, captured, Environment.TickCount64));
            });
            var sample = await AwaitMapWorkAsync(work, lane, revision, prefetch, async () =>
            {
                var latest = await Task.Run(() => GameMapCapture.CapturePixels(handle, fullBounds, region));
                if (latest == null) return;
                if (!_mapRunning || revision != lane.Revision || !GameMapCapture.IsCurrentWindow(handle, fullBounds))
                { latest.Dispose(); return; }
                lane.NextGame?.Frame.Dispose();
                lane.NextGame = (latest, region, Environment.TickCount64);
            });
            var delivered = Environment.TickCount64;
            if (!_mapRunning || generation != _mapGeneration || revision != lane.Revision) { TraceMap("game_result_discarded"); return; }
            if (sample.Result == null)
            {
                // 离开游戏或窗口几何变化后，由上下文重置接管。
                if (!MapContextReady() || revision != lane.Revision) return;
                lane.WorkerOverlap = null;
                TraceMapSample("game", sampleGap, sample.Timing, null, "unavailable", cropped, expanded, delivered: delivered);
                AcceptMapFrame(lane, null, default, region, automatic, sample.Timing.Captured, false);
                _relativeFix = null;
                HideMapMarker("game_capture_unavailable"); return;
            }
            var imageTime = sample.Timing.CaptureStarted!.Value;
            var result = CheckMapDeliveryAge(lane, sample.Result, delivered - imageTime, GameMapFreshnessMs);
            var pendingSample = HasPendingMapSample(lane, result, imageTime, delivered);
            if (!GameMapCapture.IsCurrentWindow(handle, fullBounds) || delivered - imageTime > 1200 && !pendingSample)
            {
                ResetMapLane(lane); HideMapMarker(delivered - imageTime > 1200 ? "game_result_too_old" : "game_capture_context_changed"); return;
            }
            var applied = AcceptMapFrame(lane, result.Observation, result.Size, region, automatic, imageTime, false, result.WidenSearch,
                result.SceneConfirmed, pendingSample) != null;
            if (applied)
            {
                var r = result.Observation!.Region;
                lane.MarkerBounds = new(sample.Bounds.X + r.X, sample.Bounds.Y + r.Y, r.Width, r.Height);
            }
            TraceMapSample("game", sampleGap, sample.Timing, result, "pixels", cropped, expanded, applied, delivered);
            if (result.Overlap != null && revision == lane.Revision)
                await UpdateMapOverlapAsync(lane, result.Overlap, imageTime, 0, sample.Bounds);
            RenderMapPosition();
        }
        catch (Exception ex)
        {
            if (_mapDebug != null) TraceMap("game_error", new { type = ex.GetType().Name, code = ex.HResult });
            if (generation == _mapGeneration && revision == lane.Revision)
            { ResetMapLane(lane); HideMapMarker("game_error"); _mapStatus.Text = "游戏地图识别失败：" + ex.Message; }
        }
        finally { lane.Busy = false; DisposeStoppedMap(); }
    }
}
