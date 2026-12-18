namespace NoireLib.Helpers;

internal readonly record struct SceneDepthExtent(int ActiveWidth, int ActiveHeight, int AllocatedWidth, int AllocatedHeight,
    int BackWidth, int BackHeight, int ClientWidth, int ClientHeight);
