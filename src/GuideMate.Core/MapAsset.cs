namespace GuideMate.Core;

/// <summary>同一场景内的图层配准。底图左上角为世界坐标，像素向右、向下递增。</summary>
public sealed record MapLayerPlacement(string GroupId, int Floor, double Left, double Top, double PixelsPerUnit)
{
    internal bool IsValid => !string.IsNullOrWhiteSpace(GroupId) && double.IsFinite(Left) && double.IsFinite(Top)
        && PixelsPerUnit is > 0 and <= 16;

    public MapPoint ToWorld(MapPoint pixel) => new(Left - pixel.X / PixelsPerUnit, Top - pixel.Y / PixelsPerUnit);
    public MapPoint ToPixel(MapPoint world) => new((Left - world.X) * PixelsPerUnit, (Top - world.Y) * PixelsPerUnit);
}

public sealed record MapAsset(string Id, string Name, int Width, int Height, string KeypointsPath,
    string DescriptorsPath, string? SearchDescriptorsPath = null)
{
    public string? SearchPointsPath { get; init; }
    public string? TerrainContrastPath { get; init; }
    public MapLayerPlacement? Placement { get; init; }
    public int AdditionalTerrains { get; init; }
}

public sealed record MapAssetSource(string Id, string Name, int Width, int Height, string? KeypointsPath,
    string? DescriptorsPath, string? ImagePath, bool Optional = false)
{
    public MapLayerPlacement? Placement { get; init; }
    public IReadOnlyList<string> AlternateImages { get; init; } = [];
}
