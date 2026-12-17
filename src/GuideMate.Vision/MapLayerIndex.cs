using GuideMate.Core;

namespace GuideMate.Vision;

/// <summary>只提出需要由本帧验证的楼层，不给历史位置或楼层加分。</summary>
internal sealed class MapLayerIndex
{
    private const string LayerPrefix = "Teyvat/LayeredMap_";
    // 22 × 19 个 2048 像素块的提瓦特底图，原点在第 16 列、第 12 行的右下角。
    private static readonly MapLayerPlacement Surface = new("Teyvat", 0, 16 * 1024, 12 * 1024, 2);
    private readonly Dictionary<string, MapAsset> _maps;
    private readonly MapAsset[] _layers;
    private readonly Dictionary<string, MapAsset[]> _groups;
    public bool HasUnplacedLayers { get; }

    public MapLayerIndex(Dictionary<string, MapAsset> maps)
    {
        _maps = maps;
        _layers = maps.Values.Where(m => m.Id.StartsWith(LayerPrefix, StringComparison.Ordinal)).ToArray();
        HasUnplacedLayers = _layers.Any(layer => layer.Placement == null);
        _groups = _layers.GroupBy(Group, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
    }

    private static string Group(MapAsset map)
    {
        if (map.Placement is { GroupId.Length: > 0 } p) return p.GroupId;
        // 原有缓存没有世界坐标。传统编号末两位是层序号，新式编号为「组号_楼层」。
        // 仅用于找同组图，不能从编号猜测实际高度、平面坐标或楼层顺序。
        var suffix = map.Id[LayerPrefix.Length..];
        var first = suffix.Split('_', 2)[0];
        if (first.Length == 7 && first.All(char.IsAsciiDigit)) return first[..5];
        return first.Length < suffix.Length && first.All(char.IsAsciiDigit) ? first : suffix;
    }

    public IEnumerable<string> Siblings(string id)
    {
        if (!id.StartsWith(LayerPrefix, StringComparison.Ordinal) || !_maps.TryGetValue(id, out var map)) yield break;
        foreach (var other in _groups[Group(map)])
            if (other.Id != id) yield return other.Id;
    }

    // 把本帧解出的完整几何变换投到另一张底图，不能直接拿裁边不同的底图像素互比。
    // 投影只用于查找反证。它不具备独立地标，不能充当定位结果或下一帧历史。
    public static MapLocation Project(MapLocation location, MapLayerPlacement from, MapLayerPlacement to)
    {
        var scale = to.PixelsPerUnit / from.PixelsPerUnit;
        var origin = to.ToPixel(from.ToWorld(new(location.Tx, location.Ty)));
        return location with { MapId = null, A = location.A * scale, B = location.B * scale,
            Tx = origin.X, Ty = origin.Y };
    }

    public IEnumerable<(MapAsset Layer, MapLocation Pose)> ProjectFromSurface(MapLocation location)
    {
        var id = BuiltInMapAssets.SurfaceMap.Id;
        if (!_maps.TryGetValue(id, out var surface) || !IsSurface(surface)) yield break;
        foreach (var other in Near(location with { MapId = id }, currentFix: true).Take(6))
        {
            var layer = _maps[other];
            if (layer.Placement is not { } to || layer.TerrainContrastPath == null) continue;
            var pose = Project(location, Surface, to);
            var p = pose.Position;
            if (p.X >= 0 && p.X < layer.Width && p.Y >= 0 && p.Y < layer.Height)
                yield return (layer, pose);
        }
    }

    public IEnumerable<(MapAsset Layer, MapLocation Pose)> ProjectSiblings(string id, MapLocation location)
    {
        if (_maps[id].Placement is not { } from) yield break;
        foreach (var other in Siblings(id))
        {
            var layer = _maps[other];
            if (layer.Placement is not { } to || to.Floor == from.Floor || layer.TerrainContrastPath == null) continue;
            var p = to.ToPixel(from.ToWorld(location.Position));
            if (p.X < 0 || p.X >= layer.Width || p.Y < 0 || p.Y >= layer.Height) continue;
            yield return (layer, Project(location, from, to) with { MapId = other });
        }
    }

    private static bool IsSurface(MapAsset map) => map.Id == BuiltInMapAssets.SurfaceMap.Id
        && map.Width == BuiltInMapAssets.SurfaceMap.Width && map.Height == BuiltInMapAssets.SurfaceMap.Height;

    public IEnumerable<string> Near(MapLocation? location, bool currentFix = false)
    {
        if (location?.MapId is not { } id || !_maps.TryGetValue(id, out var map)) yield break;
        if (id is "SeaOfBygoneEras" or "AncientSacredMountain" ||
            id.StartsWith("SeaOfBygoneEras/", StringComparison.Ordinal) ||
            id.StartsWith("AncientSacredMountain/", StringComparison.Ordinal))
        {
            // 这些独立场景的楼层使用相同大小的画布，与提瓦特坐标无关。
            var scene = id.Split('/')[0];
            foreach (var other in _maps.Keys)
                if (other != id && (other == scene || other.StartsWith(scene + "/", StringComparison.Ordinal)))
                    yield return other;
            yield break;
        }

        var surface = id == BuiltInMapAssets.SurfaceMap.Id;
        if (!surface && !id.StartsWith(LayerPrefix, StringComparison.Ordinal)) yield break;
        var from = IsSurface(map) ? Surface : map.Placement;
        if (from == null)
        {
            foreach (var sibling in Siblings(id)) yield return sibling;
            yield break;
        }
        var world = from.ToWorld(location.Position);
        var group = surface ? null : Group(map);
        var nearby = new List<(string Id, bool SameGroup, double Distance, long FloorGap)>();
        foreach (var layer in _layers)
        {
            if (layer.Id == id) continue;
            var p = layer.Placement;
            var same = group != null && Group(layer) == group;
            if (p == null || p.PixelsPerUnit is <= 0 or > 16)
            {
                if (same) nearby.Add((layer.Id, true, double.MaxValue, 0));
                continue;
            }
            var pixel = p.ToPixel(world);
            var dx = (pixel.X - Math.Clamp(pixel.X, 0, layer.Width)) / p.PixelsPerUnit;
            var dy = (pixel.Y - Math.Clamp(pixel.Y, 0, layer.Height)) / p.PixelsPerUnit;
            var distance = dx * dx + dy * dy;
            // 历史锚点要容纳短时移动和楼梯；按本帧已解出的世界坐标复查时，只查实际覆盖处。
            var margin = currentFix ? 12 : same ? 160 : 80;
            if (distance <= margin * margin)
                nearby.Add((layer.Id, same, distance, Math.Abs((long)p.Floor - from.Floor)));
        }
        foreach (var item in nearby.OrderByDescending(n => n.SameGroup).ThenBy(n => n.Distance)
                     .ThenBy(n => n.FloorGap).ThenBy(n => n.Id, StringComparer.Ordinal))
            yield return item.Id;
    }
}
