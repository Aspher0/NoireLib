using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace NoireLib.Helpers;

/// <summary>Stores an immutable range of indexed triangle-list geometry in model space.</summary>
public sealed class IndexedSurfaceMesh
{
    private readonly Vector3[] vertices;
    private readonly ushort[] indices;

    /// <summary>Original ordinal of the first triangle in the range.</summary>
    public int FirstTriangle { get; }
    /// <summary>Number of indexed triangles, including degenerates.</summary>
    public int TriangleCount => indices.Length / 3;
    /// <summary>Lower model-space corner enclosing referenced vertices.</summary>
    public Vector3 Minimum { get; }
    /// <summary>Upper model-space corner enclosing referenced vertices.</summary>
    public Vector3 Maximum { get; }

    private IndexedSurfaceMesh(Vector3[] vertices, ushort[] indices, int firstTriangle, Vector3 min, Vector3 max)
    {
        this.vertices = vertices;
        this.indices = indices;
        FirstTriangle = firstTriangle;
        Minimum = min;
        Maximum = max;
    }

    /// <summary>Copies validated vertices and a complete contiguous range of original triangle-list indices.</summary>
    /// <param name="vertices">Model-space positions from one coherent snapshot.</param>
    /// <param name="indices">Indices in their original vertex order.</param>
    /// <param name="mesh">Immutable validated range.</param>
    /// <param name="firstTriangle">Original ordinal of the first index triple.</param>
    /// <returns>Whether the nonempty indexed range was valid.</returns>
    public static bool TryCreate(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<ushort> indices,
        [NotNullWhen(true)] out IndexedSurfaceMesh? mesh, int firstTriangle = 0)
    {
        mesh = null;
        if (vertices.IsEmpty || indices.IsEmpty || indices.Length % 3 != 0 ||
            firstTriangle < 0 || firstTriangle > int.MaxValue - (indices.Length / 3 - 1))
            return false;

        var positions = vertices.ToArray();
        var corners = indices.ToArray();
        foreach (var index in corners)
            if (index >= positions.Length)
                return false;

        foreach (var p in positions)
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                return false;

        var min = positions[corners[0]];
        var max = min;
        foreach (var index in corners)
        {
            min = Vector3.Min(min, positions[index]);
            max = Vector3.Max(max, positions[index]);
        }

        mesh = new(positions, corners, firstTriangle, min, max);
        return true;
    }

    /// <summary>Looks up the original model-space corners of a triangle in this range.</summary>
    /// <param name="triangleOrdinal">Original triangle ordinal.</param>
    /// <param name="a">First indexed corner.</param>
    /// <param name="b">Second indexed corner.</param>
    /// <param name="c">Third indexed corner.</param>
    /// <returns>Whether the ordinal belongs to this range.</returns>
    public bool TryGetTriangle(int triangleOrdinal, out Vector3 a, out Vector3 b, out Vector3 c)
    {
        if (triangleOrdinal < FirstTriangle || triangleOrdinal - FirstTriangle >= TriangleCount)
        {
            a = b = c = default;
            return false;
        }

        GetTriangle(triangleOrdinal - FirstTriangle, out a, out b, out c);
        return true;
    }

    internal void GetTriangle(int triangle, out Vector3 a, out Vector3 b, out Vector3 c)
    {
        var i = triangle * 3;
        a = vertices[indices[i]];
        b = vertices[indices[i + 1]];
        c = vertices[indices[i + 2]];
    }
}
