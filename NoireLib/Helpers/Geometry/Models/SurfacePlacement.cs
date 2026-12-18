using System;
using System.Numerics;

namespace NoireLib.Helpers;

/// <summary>Places one validated static mesh range in world space with an invertible affine transform.</summary>
public readonly struct SurfacePlacement
{
    private readonly SurfaceVector x;
    private readonly SurfaceVector y;
    private readonly SurfaceVector z;
    private readonly SurfaceVector translation;

    /// <summary>Validated mesh range, or null for a default placement.</summary>
    public IndexedSurfaceMesh? Mesh { get; }

    /// <summary>Row-vector transform from model coordinates to world coordinates.</summary>
    public Matrix4x4 ModelToWorld { get; }

    private SurfacePlacement(IndexedSurfaceMesh mesh, in Matrix4x4 toWorld, SurfaceVector x, SurfaceVector y, SurfaceVector z, SurfaceVector translation)
    {
        Mesh = mesh;
        ModelToWorld = toWorld;
        this.x = x;
        this.y = y;
        this.z = z;
        this.translation = translation;
    }

    /// <summary>Validates an affine mesh placement and caches its inverse for queries.</summary>
    /// <param name="mesh">Immutable indexed mesh range.</param>
    /// <param name="toWorld">Finite model-to-world transform.</param>
    /// <param name="placement">Validated placement.</param>
    /// <returns>Whether the mesh and transform form a usable placement.</returns>
    public static bool TryCreate(IndexedSurfaceMesh? mesh, in Matrix4x4 toWorld, out SurfacePlacement placement)
    {
        placement = default;
        if (mesh == null || toWorld.M14 != 0 || toWorld.M24 != 0 || toWorld.M34 != 0 || toWorld.M44 != 1)
            return false;

        SurfaceVector a = new(toWorld.M11, toWorld.M12, toWorld.M13);
        SurfaceVector b = new(toWorld.M21, toWorld.M22, toWorld.M23);
        SurfaceVector c = new(toWorld.M31, toWorld.M32, toWorld.M33);
        SurfaceVector translation = toWorld.Translation;
        if (!a.IsFinite || !b.IsFinite || !c.IsFinite || !translation.IsFinite)
            return false;

        var x = SurfaceVector.Cross(b, c);
        double det = SurfaceVector.Dot(a, x);
        // Reject nearly dependent axes without imposing a minimum object scale.
        if (Math.Abs(det) <= 64 * 2.220446049250313e-16 * a.Length * b.Length * c.Length)
            return false;

        placement = new(mesh, toWorld, x / det, SurfaceVector.Cross(c, a) / det, SurfaceVector.Cross(a, b) / det, translation);
        return true;
    }

    internal SurfaceVector LocalPoint(SurfaceVector p) => LocalDirection(p - translation);

    internal SurfaceVector LocalDirection(SurfaceVector v)
        => new(SurfaceVector.Dot(v, x), SurfaceVector.Dot(v, y), SurfaceVector.Dot(v, z));
}
