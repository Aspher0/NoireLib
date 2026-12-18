namespace NoireLib.Helpers;

/// <summary>Reports coverage of the supplied static meshes, including candidates beyond the output buffer.</summary>
/// <param name="Status">Completion status.</param>
/// <param name="TotalHits">Number of geometric intersections, including coincident ones.</param>
/// <param name="Written">Number of nearest intersections stored in order.</param>
public readonly record struct SurfaceTraceResult(SurfaceTraceStatus Status, int TotalHits, int Written)
{
    /// <summary>Whether the output omitted further candidates.</summary>
    public bool IsTruncated => TotalHits > Written;
}
