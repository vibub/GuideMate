namespace GuideMate.Core;

public sealed record MapAsset(string Id, string Name, int Width, int Height, string KeypointsPath,
    string DescriptorsPath, string? SearchDescriptorsPath = null)
{
    public string? SearchPointsPath { get; init; }
}

public sealed record MapAssetSource(string Id, string Name, int Width, int Height, string? KeypointsPath,
    string? DescriptorsPath, string? ImagePath, bool Optional = false);
