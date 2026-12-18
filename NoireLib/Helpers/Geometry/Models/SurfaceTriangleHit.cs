using System;
using System.Numerics;

namespace NoireLib.Helpers;

/// <summary>Describes a geometric candidate in the supplied static meshes, not a rendered primitive identity.</summary>
/// <param name="PlacementIndex">Index of the placement in the query.</param>
/// <param name="TriangleOrdinal">Original triangle ordinal in its mesh.</param>
/// <param name="Distance">Distance from the ray origin in world units.</param>
/// <param name="LocalPoint">Model-space intersection.</param>
/// <param name="WorldPoint">World-space intersection.</param>
/// <param name="Barycentric">Weights of the original indexed corners A, B and C.</param>
public readonly record struct SurfaceTriangleHit(
    int PlacementIndex, int TriangleOrdinal, double Distance, Vector3 LocalPoint, Vector3 WorldPoint, Vector3 Barycentric)
    : IComparable<SurfaceTriangleHit>
{
    /// <inheritdoc/>
    public int CompareTo(SurfaceTriangleHit other)
    {
        int cmp = Distance.CompareTo(other.Distance);
        if (cmp != 0)
            return cmp;

        cmp = PlacementIndex.CompareTo(other.PlacementIndex);
        return cmp != 0 ? cmp : TriangleOrdinal.CompareTo(other.TriangleOrdinal);
    }
}
