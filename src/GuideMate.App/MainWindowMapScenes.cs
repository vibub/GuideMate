using GuideMate.Vision;
using Cv = OpenCvSharp;

namespace GuideMate.App;

public sealed partial class MainWindow
{
    private const int MapLocalRetryWindowMs = 200;
    private const int MapSearchIntervalMs = 300;
    private const int MapVerifyPendingIntervalMs = 100;
    private const int MapLocationHintLifetimeMs = 2500;
    private const int OverlapRecheckMs = 900;

    private static MapFrameResult LocateMapScene(MapLane lane, int revision, Cv.Mat image, MapAtlasSet maps,
        bool automatic, bool cropped, bool gameHud, long timestamp, MinimapOverlap? paired)
        => LocateMapSceneAt(lane, revision, image, maps, automatic, cropped, gameHud, timestamp, paired,
            () => Environment.TickCount64 - timestamp);

    // 绝对搜索、相对复查和锚点到期共用同一图龄，固定时钟回放可精确覆盖超时边界。
    private static MapFrameResult LocateMapSceneAt(MapLane lane, int revision, Cv.Mat image, MapAtlasSet maps,
        bool automatic, bool cropped, bool gameHud, long timestamp, MinimapOverlap? paired, Func<long> frameAgeMs)
    {
        var freshness = lane.FixedPlayerCenter ? GameMapFreshnessMs : GuideMapFreshnessMs;
        // 两路已对齐时，用本次全图搜索的原始地形作为短时锚点，不逐帧累积位移。
        // 慢搜索结束后留出正常的 300 毫秒间隔来采集新图。过期帧只能提供锚点，
        // 不算一次显示确认，且任何复查都不能刷新原始锚点的时限。
        if (lane.LiveCapture && lane.WorkerRevision == revision && lane.Revision == revision
            && lane.WorkerOverlap is { } anchor && timestamp - anchor.Stamp is > 0 and < MapConfirmationCropTimeoutMs
            && (paired != null ? timestamp - anchor.Ready < OverlapRecheckMs
                : anchor.Ready - anchor.Stamp >= MapLocalRetryWindowMs && timestamp - anchor.Ready < MapSearchIntervalMs)
            && frameAgeMs() <= freshness)
        {
            var current = MinimapOverlap.Read(image, anchor.Terrain.Region, automatic && !cropped);
            if (current != null && SupportsOverlap(anchor.Terrain, current, paired, lane.FixedPlayerCenter))
            {
                return new(null, image.Size(), 0, false, false, "map_overlap_tracked", new(0, 0, 0, 0, 0, null))
                    { Overlap = current };
            }
            // 传送、黑屏或关闭小地图都不能沿用裁切。保留正常的搜索间隔和跨层确认。
            lane.WorkerOverlap = null;
        }
        var result = LocateMapSceneCore(lane, revision, image, maps, automatic, cropped, gameHud, timestamp, frameAgeMs);
        // 只在绝对定位没有底图证据时尝试相对投影。节流帧可借用上次失败的裁切，
        // 仍需在当前图片重新识别箭身和地形。切层待确认、地图冲突都不能绕过。
        var reference = result.MatchState == "map_search_throttled" && !result.ScenePending ? lane.WorkerOverlap : null;
        var r = reference?.Terrain.Region ?? result.UnmappedRegion;
        lane.WorkerOverlap = null;
        if (!lane.LiveCapture || r == null || lane.Revision != revision
            || frameAgeMs() >= MapConfirmationCropTimeoutMs)
            return result;
        var overlap = MinimapOverlap.Read(image, r.Value, automatic && !cropped);
        if (overlap == null || reference is { } prior && prior.Terrain.ProjectTo(overlap) == null) return result;
        var ready = timestamp + Math.Max(0, frameAgeMs());
        if (ready - (reference?.Stamp ?? timestamp) >= MapConfirmationCropTimeoutMs) return result;
        lane.WorkerOverlap = reference ?? (overlap, timestamp, ready);
        return ready - timestamp > freshness ? result : result with { Overlap = overlap };
    }

    private static MapFrameResult LocateMapSceneCore(MapLane lane, int revision, Cv.Mat image, MapAtlasSet maps,
        bool automatic, bool cropped, bool gameHud, long timestamp, Func<long> frameAgeMs)
    {
        PrepareMapFrame(lane, revision);
        var freshness = lane.FixedPlayerCenter ? GameMapFreshnessMs : GuideMapFreshnessMs;
        // 两路只记各自确认过的位置。失锁、载入或切层后，旧坐标只能增加待查楼层。
        var recent = lane.WorkerLocationTime is { } lastFix && timestamp - lastFix is >= 0 and <= MapLocationHintLifetimeMs
            ? lane.WorkerLocation : null;
        var activeMap = recent?.MapId;
        var sinceSearch = lane.LastMapSearch is { } last ? timestamp - last : MapSearchIntervalMs;
        var checkTransition = false;
        MapFrameResult? tracking = null;
        MinimapObservation? recheck = null;
        var retryUntil = lane.WorkerLocalRetryUntil;
        lane.WorkerLocalRetryUntil = null;
        if (activeMap != null && lane.WorkerHasCurrentMap
            && (retryUntil == null || timestamp <= retryUntil && lane.Tracker.HasFreshReference(timestamp)))
        {
            using var currentMap = maps.AcquireLocator(activeMap);
            tracking = TrackMapFrame(lane, image, currentMap.Value, automatic, cropped, gameHud, timestamp, allowGlobalSearch: false);
            if (tracking.Observation is { } found)
            {
                var tracked = found.Location with { MapId = activeMap };
                if (MapTrackConfirmation.AreCompatible(lane.WorkerLocation, tracked))
                {
                    // 上下层共享轮廓时，短暂黑屏或明暗骤变后旧图也可能给出相同坐标。
                    // 先按这张新截图比较其他楼层。只有同层同位置可以沿用已确认状态。
                    var changed = lane.Tracker.LayerAppearanceChanged;
                    if ((changed || retryUntil != null) && maps.HasCompetingLayer(tracked, changed))
                        recheck = found with { Location = tracked };
                    else
                    {
                        lane.WorkerLocation = tracked;
                        lane.WorkerLocationTime = timestamp;
                        return tracking with
                        {
                            Observation = found with { Location = tracked },
                            SceneConfirmed = retryUntil != null,
                            MatchState = retryUntil != null ? "map_local_recovered" : tracking.MatchState
                        };
                    }
                }
            }
            else if (retryUntil == null && lane.Tracker.HasFreshReference(timestamp))
            {
                // 地形突变前可能刚复核过旧层。只允许已锁定状态触发一次提前搜索，
                // 短暂遮挡或旧地表缓存无法确认附近是否有其他层时，先留一次局部重试。
                var age = frameAgeMs();
                // 攻略刚恢复时常先显示游戏原图，再把小地图放到另一处。完整画面
                // 已经在手时直接找新圆心，原位置失去箭头不能用来确认本帧。
                var guideMoved = automatic && !cropped && !lane.FixedPlayerCenter
                    && tracking.Diagnostics.LocalFailureState == "player_arrow_missing";
                checkTransition = age <= freshness && sinceSearch >= MapVerifyPendingIntervalMs
                    && (guideMoved || lane.Tracker.LayerAppearanceChanged && maps.HasCompetingLayer(recent!));
                if (!checkTransition && age < MapLocalRetryWindowMs)
                {
                    lane.WorkerLocalRetryUntil = timestamp + MapLocalRetryWindowMs;
                    return tracking with { MatchState = "map_local_retry_pending", WidenSearch = false };
                }
            }
        }

        // 全图恢复要重新比较场景，避免相同平面坐标上的另一层命中旧索引。
        lane.WorkerHasCurrentMap = false;
        var diagnostics = tracking?.Diagnostics ?? new MapTrackingDiagnostics(0, 0, 0, 0, 0, null);
        // 过窄的旧裁切可能只剩两张地图共有的建筑。若邻域给出了不相容的位置，
        // 也可能是小地图已缩放。换一张完整截图重新测圆，保留近期楼层供补查。
        // 本帧未搜索底图，不推迟下一次搜索；已有候选和原位切层仍在当前选区复核。
        if (automatic && cropped && lane.FixedPlayerCenter && recheck == null && lane.PendingMapLocation == null
            && (Math.Min(image.Width, image.Height) < 112 || tracking?.Observation != null))
        {
            // 极小的旧框已决定丢弃。刚复核过旧框时，下一张整窗图不必再等满
            // 300 毫秒。只在已确认过的游戏选区失锁时提前，不用旧位置参与确认。
            if (lane.LiveCapture && recent != null && Math.Min(image.Width, image.Height) < 112
                && sinceSearch is >= 0 and < MapSearchIntervalMs - GameMapIntervalMs && frameAgeMs() <= freshness)
                lane.LastMapSearch = timestamp - (MapSearchIntervalMs - GameMapIntervalMs);
            return new(null, image.Size(), 0, true, false, "map_recheck_region", diagnostics);
        }
        var widen = tracking?.WidenSearch == true;
        bool Expired() => System.Threading.Volatile.Read(ref lane.Revision) != revision
            || frameAgeMs() >= (lane.LiveCapture ? MapConfirmationCropTimeoutMs : 1200);
        if (sinceSearch is < 0 or >= MapConfirmationCropTimeoutMs)
        {
            // 待确认的裁切比已确认的历史更早到期。历史仍可补查楼层，不能凑齐两帧。
            lane.PendingMapLocation = null;
            lane.PendingRegion = null;
            sinceSearch = MapSearchIntervalMs;
        }
        var quickVerification = recheck == null && sinceSearch < MapSearchIntervalMs;
        // 已锁定的游戏选区连续两张图都无法匹配邻域时，第二张可直接参加跨层搜索。
        // 仅有历史、未做过本帧邻域比较或已经过期时，不因此提前搜索。
        var recentCrop = lane.LiveCapture && lane.FixedPlayerCenter && cropped && recent != null;
        var lostLocal = recentCrop && retryUntil != null && tracking?.Diagnostics.LocalFailureState == "local_not_matched"
            && frameAgeMs() <= freshness;
        var canRetry = checkTransition || lostLocal || lane.WorkerCanVerifyPendingMap || lane.WorkerCanRetryTerrain;
        // 游戏已有候选或刚丢失已锁定的选区时，可用下一次独立采集复核。其他重试仍等 100 毫秒。
        var nextGameFrame = lane.LiveCapture && lane.FixedPlayerCenter
            && (lane.WorkerCanVerifyPendingMap && lane.PendingRegion != null || recentCrop && lane.WorkerCanRetryTerrain);
        var verifyInterval = nextGameFrame ? GameMapIntervalMs : MapVerifyPendingIntervalMs;
        if (Expired() || quickVerification && (!canRetry || sinceSearch < verifyInterval))
            return new(null, image.Size(), 0, widen, false, "map_search_throttled", diagnostics)
                { ScenePending = lane.PendingMapLocation != null };

        var terrainRetry = quickVerification && lane.WorkerCanRetryTerrain;
        var previousSearch = lane.LastMapSearch;
        lane.LastMapSearch = timestamp;
        if (!quickVerification) lane.WorkerRetriedSwitch = false;
        lane.WorkerCanVerifyPendingMap = false;
        lane.WorkerCanRetryTerrain = false;
        var hint = recheck ?? lane.PendingRegion;
        lane.PendingRegion = null;
        var search = hint == null ? null : maps.VerifyCurrentFrame(image, hint, automatic && !cropped, Expired);
        if (search?.Observation == null && search?.Ambiguous != true && !Expired())
            search = maps.Search(image, automatic && !cropped, gameHud, activeMap, Expired, recentPosition: recent);
        if (search == null)
            return new(null, image.Size(), 0, widen, false, "map_search_expired", diagnostics);
        if (search.Observation == null && !Expired())
            search = lane.Evidence.Recover(image, search, maps, timestamp, Expired) ?? search;
        else lane.Evidence.Clear();
        diagnostics = diagnostics with
        {
            GlobalMatchMs = diagnostics.GlobalMatchMs + search.Diagnostics.MatchMs,
            GlobalLockWaitMs = diagnostics.GlobalLockWaitMs + search.Diagnostics.LockWaitMs,
            AbsoluteFailureStage = search.FailureStage,
            UsedEnlargement = diagnostics.UsedEnlargement || search.UsedEnlargement,
            UsedContrastRetry = search.UsedContrastRetry
        };
        if (search.Observation is not { } absolute)
        {
            // 提前重试可能仍在淡出。普通失败不推迟原定的全局搜索，仍留出重试间隔。
            if (terrainRetry && !search.Ambiguous && !Expired())
                lane.LastMapSearch = timestamp - Math.Min(sinceSearch, MapSearchIntervalMs - MapVerifyPendingIntervalMs);
            // 地图淡入时新旧层可能同时出现。已锁定的游戏选区内，只有落点有竞争层、
            // 原图尚新才允许提前复查一次。不保留冲突解，下一张仍需独立搜索。
            var age = frameAgeMs();
            var layerTransition = recentCrop && hint == null && age <= freshness
                && search.FailureStage is ("ambiguous" or "terrain") && maps.HasCompetingLayer(recent!);
            // 首次冲突也可能出现在地形重试时。每次确认位置后只给一次冲突复查，
            // 不因处理耗时恰好落在 300 毫秒的哪一侧而多等一轮。
            var retryConflict = layerTransition && search.Ambiguous && (!quickVerification || terrainRetry)
                && lane.WorkerConflictRetry?.Fix != lane.WorkerLocationTime;
            if (retryConflict && lane.WorkerLocationTime is { } fix) lane.WorkerConflictRetry = (fix, timestamp);
            var retryTerrain = !quickVerification && !search.Ambiguous
                && (checkTransition || layerTransition ? age <= freshness : age < MapLocalRetryWindowMs)
                && (search.FailureStage is "terrain" or "candidates" || recent != null && cropped);
            // 已锁定的游戏选区刚找到跨层或远距离落点，下一张可能被传送特效遮住。
            // 地形复核失败会丢弃待确认点，只借用一次切换重试机会，让后续两张新图重新定位。
            var retryLanding = quickVerification && automatic && cropped && lane.LiveCapture && lane.FixedPlayerCenter
                && !lane.WorkerRetriedSwitch && hint != null && lane.WorkerLocation != null
                && !MapTrackConfirmation.AreCompatible(lane.WorkerLocation, hint.Location)
                && !search.Ambiguous && search.FailureStage == "terrain" && age <= freshness;
            lane.WorkerRetriedSwitch |= retryLanding;
            lane.WorkerCanRetryTerrain = retryConflict || retryTerrain || retryLanding;
            // 旧选区仍找不到箭头时，这次未查底图，下一张完整画面可沿用原搜索时刻。
            // 攻略在短暂遮挡后先重试，游戏在地形失锁后可直接重新测圆。
            if (automatic && cropped && search.FailureStage == "arrow"
                && (lane.FixedPlayerCenter || recent != null && hint == null && (retryUntil != null || tracking == null)))
            {
                widen = true;
                lane.LastMapSearch = previousSearch;
            }
            // 传送后窗口尺寸不变，圆心仍可能偏移几像素。连续两次邻域失败，且在旧框里
            // 放大后也找不到地形时，下一拍改用整窗测圆。即使搜索很慢也只丢弃裁切，
            // 不把这张图算作确认。重新测圆后没有旧框，不能反复触发这条捷径。
            if (automatic && lostLocal && hint == null && !search.Ambiguous
                && search.FailureStage == "terrain" && search.UsedEnlargement)
            {
                widen = true;
                lane.LastMapSearch = timestamp - (MapSearchIntervalMs - GameMapIntervalMs);
            }
            lane.PendingMapLocation = null;
            return new(null, image.Size(), 0, widen, false, search.Ambiguous ? "map_search_ambiguous" : "map_not_matched", diagnostics)
            {
                MapCandidates = search.Candidates,
                UnmappedRegion = recent == null && hint == null && !search.Ambiguous
                    && search.FailureStage == "terrain" && !Expired()
                    ? search.EvidenceRegion?.Region : null
            };
        }

        var identified = absolute.Location with { MapId = search.MapId };
        var tooOldToDisplay = lane.LiveCapture && frameAgeMs() > freshness;
        var confirmation = recheck == null ? lane.PendingMapLocation : recent;
        if (tooOldToDisplay || !MapTrackConfirmation.AreCompatible(confirmation, identified))
        {
            // 跨层或远距离跳变一经发现，下一帧就以新候选为中心复核，不能让旧楼层抢占历史补查。
            if (!MapTrackConfirmation.AreCompatible(recent, identified)) lane.WorkerLocationTime = null;
            lane.PendingMapLocation = identified;
            lane.PendingRegion = absolute with { Location = identified };
            // 首次复核恰逢传送时，再给新地点一次提前复核。反复跳变或帧过旧则恢复全图间隔。
            var switched = quickVerification && !tooOldToDisplay && hint != null && !lane.WorkerRetriedSwitch
                && !MapTrackConfirmation.AreCompatible(hint.Location, identified);
            lane.WorkerCanVerifyPendingMap = !quickVerification || hint == null || switched;
            lane.WorkerRetriedSwitch |= switched;
            return new(null, image.Size(), 0, false, false, "map_confirmation_pending", diagnostics)
                { MapCandidates = search.Candidates, ScenePending = true };
        }

        lane.PendingMapLocation = null;
        using var confirmedMap = maps.AcquireLocator(search.MapId!);
        var confirmed = lane.Tracker.AcceptAbsolute(image, confirmedMap.Value, absolute with { Location = identified }, timestamp);
        lane.WorkerLocation = identified;
        lane.WorkerLocationTime = timestamp;
        lane.WorkerHasCurrentMap = true;
        return new(confirmed, image.Size(), identified.Confidence, false, false, "map_confirmed", diagnostics)
            { MapCandidates = search.Candidates, SceneConfirmed = true };
    }
}
