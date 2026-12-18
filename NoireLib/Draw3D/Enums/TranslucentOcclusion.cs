namespace NoireLib.Draw3D.Enums;

/// <summary>Whether surfaces the game draws after its opaque pass, water above all, hide Draw3D content behind them.</summary>
public enum TranslucentOcclusion
{
    /// <summary>Only opaque world geometry occludes: content under water stays visible from above, and so does content behind an effect the game draws after its opaque pass.</summary>
    SeeThrough = 0,

    /// <summary>Water and every other depth-writing surface drawn after the opaque pass occlude like solid geometry.</summary>
    Occlude = 1,

    /// <summary>
    /// Water shows content under it; every other surface drawn after the opaque pass, props and effects included, hides
    /// content behind it. Water is told apart by the game's stencil mark. The default.
    /// </summary>
    SeeThroughWater = 2,
}
