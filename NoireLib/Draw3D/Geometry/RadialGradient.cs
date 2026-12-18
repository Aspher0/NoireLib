using System;
using System.Numerics;

namespace NoireLib.Draw3D.Geometry;

/// <summary>Blends two colors by distance from a point, holding the outer one past the radius.</summary>
/// <param name="Center">Where <paramref name="Inner"/> is reached.</param>
/// <param name="Radius">Distance at which <paramref name="Outer"/> is reached.</param>
/// <param name="Inner">Color at the centre.</param>
/// <param name="Outer">Color at and past the radius.</param>
public readonly record struct RadialGradient(Vector3 Center, float Radius, Vector4 Inner, Vector4 Outer) : IGradient
{
    /// <inheritdoc/>
    public Vector4 ColorAt(Vector3 position)
        => Radius <= 1e-6f ? Outer : Vector4.Lerp(Inner, Outer, Math.Clamp(Vector3.Distance(position, Center) / Radius, 0f, 1f));
}
