using GuideMate.Vision;
using Drawing = System.Drawing;

namespace GuideMate.App;

public sealed partial class MainWindow
{
    private sealed record OverlapFrame(MinimapOverlap Terrain, int Revision, long Stamp, double VideoTime,
        Drawing.Rectangle Bounds);
    private sealed record RelativeFix(int GuideRevision, int GameRevision, long GuideTime, long GameTime,
        MapPoint Offset, bool Confirmed);
    private RelativeFix? _relativeFix;

    private static bool CanUseOverlap(MapLane guide, MapLane game, long now, double videoTime, double rate) =>
        guide.Position == null && game.Position == null
        && guide.Overlap is { } a && game.Overlap is { } b && a.Revision == guide.Revision && b.Revision == game.Revision
        && now - a.Stamp is >= 0 and <= GuideMapFreshnessMs && now - b.Stamp is >= 0 and <= GameMapFreshnessMs
        && Math.Abs(videoTime - a.VideoTime) <= Math.Max(1, rate * .8);

    // 在 UI 线程取快照。后台任务只能据此少查一次底图，不能据此确认新画面。
    private MinimapOverlap? PairedTerrain(MapLane lane, long now) =>
        _relativeFix is { } fix && CanUseOverlap(_guideMap, _gameMap, now, _position, _settings.Rate)
        && fix.GuideRevision == _guideMap.Revision && fix.GameRevision == _gameMap.Revision
        && fix.GuideTime == _guideMap.Overlap!.Stamp && fix.GameTime == _gameMap.Overlap!.Stamp
            ? (ReferenceEquals(lane, _gameMap) ? _guideMap : _gameMap).Overlap!.Terrain : null;

    private static bool SimilarOffset(MapPoint first, MapPoint second) =>
        Math.Abs(first.X - second.X) < 16 && Math.Abs(first.Y - second.Y) < 16;

    // 一侧小地图分辨率低，两次压缩后的地标可能不再相同。另一侧必须分别对准
    // 原始锚点和本帧，且两次相对位移接近。不能把上一次的位移累加进新结果。
    private static bool SupportsOverlap(MinimapOverlap anchor, MinimapOverlap current, MinimapOverlap? paired, bool game)
    {
        if (anchor.ProjectTo(current) != null) return true;
        if (paired == null) return false;
        MapPoint? Offset(MinimapOverlap sample)
        {
            var target = game ? sample : paired;
            var point = (game ? paired : sample).ProjectTo(target);
            var center = target.View.Position;
            return point is { } p ? new(p.X - center.X, p.Y - center.Y) : null;
        }
        return Offset(anchor) is { } a && Offset(current) is { } b && SimilarOffset(a, b);
    }

    // 首次对齐必须等两侧各自再来一张。游戏采集快于攻略，不能用一侧的重复帧凑齐确认。
    private static RelativeFix? ConfirmOverlap(RelativeFix? previous, OverlapFrame guide, OverlapFrame game, MapPoint? target)
    {
        if (target == null) return null;
        var center = game.Terrain.View.Position;
        var offset = new MapPoint(target.Value.X - center.X, target.Value.Y - center.Y);
        var compatible = previous != null && guide.Revision == previous.GuideRevision && game.Revision == previous.GameRevision
            && guide.Stamp - previous.GuideTime is >= 0 and <= GuideMapFreshnessMs
            && game.Stamp - previous.GameTime is >= 0 and <= GameMapFreshnessMs
            && SimilarOffset(offset, previous.Offset);
        if (compatible && !previous!.Confirmed && (guide.Stamp == previous.GuideTime || game.Stamp == previous.GameTime))
            return previous;
        return new(guide.Revision, game.Revision, guide.Stamp, game.Stamp, offset, compatible);
    }

    private async Task UpdateMapOverlapAsync(MapLane lane, MinimapOverlap view, long stamp, double videoTime,
        Drawing.Rectangle bounds)
    {
        lane.Overlap = new(view, lane.Revision, stamp, videoTime, bounds);
        if (!CanUseOverlap(_guideMap, _gameMap, Environment.TickCount64, _position, _settings.Rate)) return;
        var guide = _guideMap.Overlap!;
        var game = _gameMap.Overlap!;
        var target = await Task.Run(() => guide.Terrain.ProjectTo(game.Terrain));
        // 计算期间另一侧可能已换图、载入或切换来源。旧任务不能覆盖新结果。
        if (!ReferenceEquals(guide, _guideMap.Overlap) || !ReferenceEquals(game, _gameMap.Overlap)
            || !CanUseOverlap(_guideMap, _gameMap, Environment.TickCount64, _position, _settings.Rate)) return;
        _relativeFix = ConfirmOverlap(_relativeFix, guide, game, target);
        if (_relativeFix?.Confirmed == true) _guideMap.FailureSince = _gameMap.FailureSince = 0;
    }

    private bool RenderMapOverlap(long now)
    {
        if (!CanUseOverlap(_guideMap, _gameMap, now, _position, _settings.Rate))
        {
            _relativeFix = null;
            return false;
        }
        var guide = _guideMap.Overlap!;
        var game = _gameMap.Overlap!;
        if (_relativeFix is not { Confirmed: true } fix || guide.Stamp != fix.GuideTime || game.Stamp != fix.GameTime
            || guide.Revision != fix.GuideRevision || game.Revision != fix.GameRevision) return false;
        if (_mapMarker?.IsVisible == true && _drawnGuideStamp == guide.Stamp && _drawnGameStamp == game.Stamp) return true;
        var view = game.Terrain.View;
        var r = game.Terrain.Region;
        _mapMarker?.SetHeading(null, view);
        _mapMarker?.Update(new(game.Bounds.X + r.X, game.Bounds.Y + r.Y, r.Width, r.Height),
            view, new(view.Position.X + fix.Offset.X, view.Position.Y + fix.Offset.Y));
        _drawnGuideStamp = guide.Stamp;
        _drawnGameStamp = game.Stamp;
        TraceMapDisplay("relative_dot");
        _mapStatus.Text = "两张小地图的地形已对齐，圆点表示攻略相对位置。\n暂未确认地图和楼层。";
        return true;
    }
}
