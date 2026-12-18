using System;
using System.Numerics;

namespace NoireLib.Draw3D.Geometry;

/// <summary>
/// A color for every point in space. Implement it on a struct: every consumer takes it as a generic
/// <c>where T : struct, IGradient</c>, so evaluating it neither boxes nor allocates.
/// </summary>
public interface IGradient
{
    /// <summary>The color at a position, in straight alpha.</summary>
    /// <param name="position">The position, in the space of what is being colored.</param>
    /// <returns>The color.</returns>
    Vector4 ColorAt(Vector3 position);
}
