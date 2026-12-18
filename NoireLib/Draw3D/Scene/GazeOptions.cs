namespace NoireLib.Draw3D.Scene;

/// <summary>When an object counts as looked at: by how much of its silhouette is left visible on screen.</summary>
public sealed record GazeOptions
{
    /// <summary>
    /// The share of the object's silhouette that has to be visible, from 0 to 1. At 0 a single visible pixel is
    /// enough. An object with no visible pixel is never looked at.
    /// </summary>
    public float VisibleFraction { get; init; }

    /// <summary>What the share is measured against, and what counts as hiding the object.</summary>
    public GazeMeasure Measure { get; init; } = GazeMeasure.WholeObject;

    /// <summary>The furthest the object may be from the camera, in world units.</summary>
    public float MaxDistance { get; init; } = float.PositiveInfinity;

    /// <summary>How many frames pass between two measures, 1 measuring every frame (default 3). Each measure draws the object up to four times.</summary>
    public int Interval { get; init; } = 3;
}
