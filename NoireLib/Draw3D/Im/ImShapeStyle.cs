using System.Collections.Generic;

namespace NoireLib.Draw3D.Im;

/// <summary>How an immediate-mode shape is placed in the world.</summary>
public enum ImShapePlacement
{
    /// <summary>Projected onto the terrain as a ground decal (the default).</summary>
    Grounded = 0,

    /// <summary>A flat mesh at the given position's height (does not follow terrain).</summary>
    Flat = 1,
}

/// <summary>Optional styling for <see cref="ImDraw3D"/> shapes.</summary>
public readonly record struct ImShapeStyle
{
    // Non-zero defaults are applied on read. default(ImShapeStyle) matches new ImShapeStyle().
    private readonly float? outlineWidth;
    private readonly float? fillOpacity;
    private readonly float? decalHeight;
    private readonly int? segments;
    private readonly float? miterLimit;
    private readonly int? roundSegments;

    /// <summary>Ground-projected decal (the default) or flat mesh.</summary>
    public ImShapePlacement Placement { get; init; }

    /// <summary>Flat shapes only: soft-edge width against world geometry in world units (default 0, a hard edge).</summary>
    public float DepthFade { get; init; }

    /// <summary>Decal outline band width as a fraction of the footprint (default 0.08, 0 for none), proportional to the drawn radius.</summary>
    public float OutlineWidth
    {
        get => outlineWidth ?? 0.08f;
        init => outlineWidth = value;
    }

    /// <summary>Decal outline color in straight alpha, where alpha 0 (the default) uses the shape's own color.</summary>
    public System.Numerics.Vector4 OutlineColor { get; init; }

    /// <summary>Decal fill opacity relative to the outline (default 0.6).</summary>
    public float FillOpacity
    {
        get => fillOpacity ?? 0.6f;
        init => fillOpacity = value;
    }

    /// <summary>Whether to blend additively.</summary>
    public bool Additive { get; init; }

    /// <summary>Flat shapes only: whether to ignore world geometry entirely.</summary>
    public bool IgnoreDepth { get; init; }

    /// <summary>Whether water and other surfaces drawn after the game's opaque pass hide this shape, null following <see cref="NoireDraw3D.TranslucentOcclusion"/>.</summary>
    public Enums.TranslucentOcclusion? TranslucentOcclusion { get; init; }

    /// <summary>
    /// Which lights shade the shape. Null follows <see cref="Draw3DLighting.Source"/> for grounded shapes and keeps flat
    /// ones unlit. Additive shapes stay unlit.
    /// </summary>
    public Enums.LightingSource? LightingSource { get; init; }

    /// <summary>Flat shapes only: draws over other Draw3D objects while occluded by the game world. Ignored with <see cref="IgnoreDepth"/>.</summary>
    public bool OnTopOfObjects { get; init; }

    /// <summary>Draw layer ordering decals, higher drawing later.</summary>
    public int Layer { get; init; }

    /// <summary>Decal volume height in world units, spanning above and below the anchor (default 4).</summary>
    public float DecalHeight
    {
        get => decalHeight ?? 4f;
        init => decalHeight = value;
    }

    /// <summary>Grounded decals only: world cylinders the decal skips, up to 64. <see cref="NoireDraw3D.GetActorExclusions"/> builds them.</summary>
    public IReadOnlyList<ExcludeVolume>? ExcludeVolumes { get; init; }

    /// <summary>Segment count for flat curved shapes (default 64).</summary>
    public int Segments
    {
        get => segments ?? 64;
        init => segments = value;
    }

    /// <summary>Flat shapes only: opacity kept where the game world hides the shape, from 0 (hidden, the default) to 1.</summary>
    public float OccludedAlpha { get; init; }

    /// <summary>Flat shapes only: how far behind a game surface the shape still counts as in front of it, in world units.</summary>
    public float OcclusionTolerance { get; init; }

    /// <summary>Flat shapes only: distance from the camera, in world units, at which the hidden part starts to fade out of <see cref="OccludedAlpha"/>. No fade unless <see cref="OccludedFadeEnd"/> is larger.</summary>
    public float OccludedFadeStart { get; init; }

    /// <summary>Flat shapes only: distance from the camera, in world units, at which the hidden part is gone.</summary>
    public float OccludedFadeEnd { get; init; }

    /// <summary>Flat shapes only: depth behind the surface hiding it, in world units, at which the hidden part starts to fade out. No fade unless <see cref="OccludedDepthFadeEnd"/> is larger.</summary>
    public float OccludedDepthFadeStart { get; init; }

    /// <summary>Flat shapes only: depth behind the surface hiding it, in world units, at which the hidden part is gone.</summary>
    public float OccludedDepthFadeEnd { get; init; }

    /// <summary>Flat shapes only: distance from the camera, in world units, at which the shape starts to fade out. No fade unless <see cref="FadeEnd"/> is larger.</summary>
    public float FadeStart { get; init; }

    /// <summary>Flat shapes only: distance from the camera, in world units, at which the shape is fully faded out.</summary>
    public float FadeEnd { get; init; }

    /// <summary>Flat shapes only: which game surfaces may hide the shape, null for all of them.</summary>
    public OcclusionFilter? Occlusion { get; init; }

    /// <summary>Lines and paths only: length of each dash in world units, 0 (the default) for a solid stroke.</summary>
    public float DashLength { get; init; }

    /// <summary>Lines and paths only: length of the gap between dashes in world units, 0 meaning the dash length.</summary>
    public float DashGap { get; init; }

    /// <summary>Lines and paths only: how far the dashes are shifted along the path, in world units.</summary>
    public float DashPhase { get; init; }

    /// <summary>Lines and paths only: how fast the dashes travel along the path, in world units per second.</summary>
    public float DashSpeed { get; init; }

    /// <summary>Lines and paths only: how corners between segments are filled.</summary>
    public Enums.LineJoin Join { get; init; }

    /// <summary>Open lines and paths only: how both ends are finished.</summary>
    public Enums.LineCap Cap { get; init; }

    /// <summary>Longest <see cref="Enums.LineJoin.Miter"/> corner as a multiple of the half width before it is beveled (default 4).</summary>
    public float MiterLimit
    {
        get => miterLimit ?? 4f;
        init => miterLimit = value;
    }

    /// <summary>Segments per half turn of a round join or cap, 1 to 32 (default 8).</summary>
    public int RoundSegments
    {
        get => roundSegments ?? 8;
        init => roundSegments = value;
    }
}
