using System;
using System.Numerics;

namespace NoireLib.Draw3D.Geometry;

/// <summary>Blends two colors along the line from one point to another, holding each past its end.</summary>
/// <param name="From">Where <paramref name="Start"/> is reached.</param>
/// <param name="To">Where <paramref name="End"/> is reached.</param>
/// <param name="Start">Color at and before <paramref name="From"/>.</param>
/// <param name="End">Color at and past <paramref name="To"/>.</param>
public readonly record struct LinearGradient(Vector3 From, Vector3 To, Vector4 Start, Vector4 End) : IGradient
{
    /// <inheritdoc/>
    public Vector4 ColorAt(Vector3 position)
    {
        var axis = To - From;
        var lengthSquared = axis.LengthSquared();
        if (lengthSquared < 1e-12f)
            return Start;

        return Vector4.Lerp(Start, End, Math.Clamp(Vector3.Dot(position - From, axis) / lengthSquared, 0f, 1f));
    }
}
