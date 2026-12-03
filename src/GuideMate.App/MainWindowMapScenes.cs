using GuideMate.Vision;
using Cv = OpenCvSharp;

namespace GuideMate.App;

public sealed partial class MainWindow
{
    private const int MapLocalRetryWindowMs = 200;
    private const int MapSearchIntervalMs = 300;
    private const int MapVerifyPendingIntervalMs = 100;

    private static MapFrameResult LocateMapScene(MapLane lane, int revision, Cv.Mat image, MapAtlasSet maps,
        bool automatic, bool cropped, bool gameHud, long timestamp)
        => LocateMapSceneCore(lane, revision, image, maps, automatic, cropped, gameHud, timestamp,
            () => Environment.TickCount64 - timestamp);

    private static MapFrameResult LocateMapSceneCore(MapLane lane, int revision, Cv.Mat image, MapAtlasSet maps,
        bool automatic, bool cropped, bool gameHud, long timestamp, Func<long> frameAgeMs)
    {
        PrepareMapFrame(lane, revision);
        var activeMap = lane.WorkerLocation?.MapId;
        MapFrameResult? tracking = null;
        var retryUntil = lane.WorkerLocalRetryUntil;
        lane.WorkerLocalRetryUntil = null;
        if (activeMap != null && lane.WorkerHasCurrentMap
            && (retryUntil == null || timestamp <= retryUntil && lane.Tracker.HasFreshReference(timestamp)))
        {
            tracking = TrackMapFrame(lane, image, maps.GetLocator(activeMap), automatic, cropped, gameHud, timestamp, allowGlobalSearch: false);
            if (tracking.Observation is { } found)
            {
                var tracked = found.Location with { MapId = activeMap };
                if (MapTrackConfirmation.AreCompatible(lane.WorkerLocation, tracked))
                {
                    lane.WorkerLocation = tracked;
                    return tracking with
                    {
                        Observation = found with { Location = tracked },
                        SceneConfirmed = retryUntil != null,
                        MatchState = retryUntil != null ? "map_local_recovered" : tracking.MatchState
                    };
                }
            }
            else if (retryUntil == null && lane.Tracker.HasFreshReference(timestamp)
                && frameAgeMs() < MapLocalRetryWindowMs)
            {
                // 本帧仍隐藏。下一帧可用现有参考验证新位置，失败后立即转入跨地图搜索。
                lane.WorkerLocalRetryUntil = timestamp + MapLocalRetryWindowMs;
                return tracking with { MatchState = "map_local_retry_pending", WidenSearch = false };
            }
        }

        // 全图恢复要重新比较场景，避免相同平面坐标上的另一层命中旧索引。
        lane.WorkerHasCurrentMap = false;
        var diagnostics = tracking?.Diagnostics ?? new MapTrackingDiagnostics(0, 0, 0, 0, 0, null);
        var widen = tracking?.WidenSearch == true;
        bool Expired() => System.Threading.Volatile.Read(ref lane.Revision) != revision
            || frameAgeMs() > (lane.LiveCapture ? 1800 : 1200);
        var sinceSearch = lane.LastMapSearch is { } last ? timestamp - last : MapSearchIntervalMs;
        var quickVerification = sinceSearch < MapSearchIntervalMs;
        if (Expired() || quickVerification && (!lane.WorkerCanVerifyPendingMap || sinceSearch < MapVerifyPendingIntervalMs))
            return new(null, image.Size(), 0, widen, false, "map_search_throttled", diagnostics)
                { ScenePending = lane.PendingMapLocation != null };

        lane.LastMapSearch = timestamp;
        lane.WorkerCanVerifyPendingMap = false;
        var hint = lane.PendingRegion;
        lane.PendingRegion = null;
        var search = hint == null ? null : maps.VerifyCurrentFrame(image, hint, automatic && !cropped, Expired);
        if (search?.Observation == null && search?.Ambiguous != true && !Expired())
            search = maps.Search(image, automatic && !cropped, gameHud, activeMap, Expired);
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
            lane.PendingMapLocation = null;
            return new(null, image.Size(), 0, widen, false, search.Ambiguous ? "map_search_ambiguous" : "map_not_matched", diagnostics)
                { MapCandidates = search.Candidates };
        }

        var identified = absolute.Location with { MapId = search.MapId };
        var tooOldToDisplay = lane.LiveCapture && frameAgeMs() >
            (lane.FixedPlayerCenter ? GameMapFreshnessMs : GuideMapFreshnessMs);
        if (tooOldToDisplay || !MapTrackConfirmation.AreCompatible(lane.PendingMapLocation, identified))
        {
            lane.PendingMapLocation = identified;
            lane.PendingRegion = absolute with { Location = identified };
            // 新帧须比较竞争楼层。候选反复变化时恢复通常的全图间隔。
            lane.WorkerCanVerifyPendingMap = !quickVerification;
            return new(null, image.Size(), 0, false, false, "map_confirmation_pending", diagnostics)
                { MapCandidates = search.Candidates, ScenePending = true };
        }

        lane.PendingMapLocation = null;
        var confirmed = lane.Tracker.AcceptAbsolute(image, maps.GetLocator(search.MapId!), absolute with { Location = identified }, timestamp);
        lane.WorkerLocation = identified;
        lane.WorkerHasCurrentMap = true;
        return new(confirmed, image.Size(), identified.Confidence, false, false, "map_confirmed", diagnostics)
            { MapCandidates = search.Candidates, SceneConfirmed = true };
    }
}
