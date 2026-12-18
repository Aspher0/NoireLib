using System;
using System.Numerics;

namespace NoireLib.Helpers;

/// <summary>Finds ordered two-sided intersections in explicitly supplied static meshes without inferring visibility.</summary>
public static class StaticMeshSurfaceHelper
{
    /// <summary>Returns the nearest two indexed intersections in one placed static mesh.</summary>
    /// <param name="origin">World-space ray origin.</param>
    /// <param name="direction">Nonzero world-space ray direction.</param>
    /// <param name="placement">Validated static mesh placement.</param>
    /// <param name="nearest">Nearest candidate when at least one intersection was written.</param>
    /// <param name="runnerUp">Second candidate when two intersections were written, including a coincident one.</param>
    /// <returns>Geometric search status and counts.</returns>
    public static SurfaceTraceResult Cast(Vector3 origin, Vector3 direction, in SurfacePlacement placement,
        out SurfaceTriangleHit nearest, out SurfaceTriangleHit runnerUp)
    {
        Span<SurfaceTriangleHit> hits = stackalloc SurfaceTriangleHit[2];
        var result = Cast(origin, direction, new ReadOnlySpan<SurfacePlacement>(in placement), hits);
        nearest = result.Written > 0 ? hits[0] : default;
        runnerUp = result.Written > 1 ? hits[1] : default;
        return result;
    }

    /// <summary>Retains the nearest candidates across the supplied placements, including distinct coincident triangles.</summary>
    /// <param name="origin">World-space ray origin.</param>
    /// <param name="direction">Nonzero world-space ray direction.</param>
    /// <param name="placements">Validated static mesh placements.</param>
    /// <param name="hits">Destination in increasing distance, placement index and triangle ordinal order.</param>
    /// <param name="near">Inclusive minimum world distance.</param>
    /// <param name="far">Inclusive maximum world distance.</param>
    /// <param name="triangleBudget">Maximum triangles considered after mesh bounds tests.</param>
    /// <param name="placementBudget">Maximum number of supplied placements.</param>
    /// <returns>Geometric search status and counts; only the written prefix is valid.</returns>
    public static SurfaceTraceResult Cast(Vector3 origin, Vector3 direction, ReadOnlySpan<SurfacePlacement> placements,
        Span<SurfaceTriangleHit> hits, double near = 0, double far = double.PositiveInfinity, int triangleBudget = 250000, int placementBudget = 4096)
    {
        SurfaceVector eye = origin, ray = direction;
        double length = ray.Length;
        if (!eye.IsFinite || !double.IsFinite(length) || length == 0 || !double.IsFinite(near) || near < 0 ||
            !(far >= near) || triangleBudget < 0 || placementBudget < 0)
            return new(SurfaceTraceStatus.InvalidInput, 0, 0);

        if (placements.Length > placementBudget)
            return new(SurfaceTraceStatus.BudgetExceeded, 0, 0);

        ray /= length;
        int total = 0, written = 0;
        for (int i = 0; i < placements.Length; i++)
        {
            ref readonly var placement = ref placements[i];
            var mesh = placement.Mesh;
            if (mesh == null)
                return Abort(hits[..written], SurfaceTraceStatus.InvalidInput);

            var o = placement.LocalPoint(eye);
            var d = placement.LocalDirection(ray);
            if (!IntersectsBox(o, d, mesh.Minimum, mesh.Maximum, near, far))
                continue;
            if (mesh.TriangleCount > triangleBudget)
                return Abort(hits[..written], SurfaceTraceStatus.BudgetExceeded);

            triangleBudget -= mesh.TriangleCount;
            var projection = new TriangleProjection(d);
            for (int j = 0; j < mesh.TriangleCount; j++)
            {
                mesh.GetTriangle(j, out var a, out var b, out var c);
                if (!projection.Intersect(o, a, b, c, near, far, out double t, out var weights))
                    continue;

                var world = (eye + ray * t).ToVector3();
                if (!float.IsFinite(world.X) || !float.IsFinite(world.Y) || !float.IsFinite(world.Z))
                    return Abort(hits[..written], SurfaceTraceStatus.InvalidInput);
                total++;
                if (hits.IsEmpty)
                    continue;

                var local = ((SurfaceVector)a * weights.X + (SurfaceVector)b * weights.Y + (SurfaceVector)c * weights.Z).ToVector3();
                var hit = new SurfaceTriangleHit(i, mesh.FirstTriangle + j, t, local, world, weights.ToVector3());
                Retain(hits, ref written, hit);
            }
        }

        hits[..written].Sort();
        return new(SurfaceTraceStatus.Complete, total, written);
    }

    private static SurfaceTraceResult Abort(Span<SurfaceTriangleHit> hits, SurfaceTraceStatus status)
    {
        hits.Clear();
        return new(status, 0, 0);
    }

    private static bool IntersectsBox(SurfaceVector o, SurfaceVector d, Vector3 min, Vector3 max, double near, double far)
    {
        for (int i = 0; i < 3; i++)
        {
            if (d[i] == 0)
            {
                if (o[i] < min[i] || o[i] > max[i])
                    return false;
                continue;
            }

            var a = (min[i] - o[i]) / d[i];
            var b = (max[i] - o[i]) / d[i];
            near = Math.Max(near, Math.Min(a, b));
            far = Math.Min(far, Math.Max(a, b));
            if (far < near)
                return false;
        }

        return true;
    }

    private static void Retain(Span<SurfaceTriangleHit> hits, ref int written, SurfaceTriangleHit hit)
    {
        int i;
        if (written < hits.Length)
        {
            i = written++;
            while (i > 0)
            {
                int parent = (i - 1) / 2;
                if (hits[parent].CompareTo(hit) >= 0)
                    break;
                hits[i] = hits[parent];
                i = parent;
            }
        }
        else
        {
            if (hit.CompareTo(hits[0]) >= 0)
                return;
            i = 0;
            while (i < written / 2)
            {
                int child = 2 * i + 1;
                if (child + 1 < written && hits[child].CompareTo(hits[child + 1]) < 0)
                    child++;
                if (hits[child].CompareTo(hit) <= 0)
                    break;
                hits[i] = hits[child];
                i = child;
            }
        }

        hits[i] = hit;
    }

    private readonly struct TriangleProjection
    {
        private readonly int kx, ky, kz;
        private readonly double sx, sy, dz;

        internal TriangleProjection(SurfaceVector direction)
        {
            kz = Math.Abs(direction.X) >= Math.Abs(direction.Y) ? 0 : 1;
            if (Math.Abs(direction.Z) > Math.Abs(direction[kz]))
                kz = 2;
            kx = (kz + 1) % 3;
            ky = (kx + 1) % 3;
            dz = direction[kz];
            sx = direction[kx] / dz;
            sy = direction[ky] / dz;
        }

        internal bool Intersect(SurfaceVector origin, SurfaceVector a, SurfaceVector b, SurfaceVector c,
            double near, double far, out double t, out SurfaceVector weights)
        {
            t = 0;
            weights = default;
            a -= origin;
            b -= origin;
            c -= origin;
            double ax = a[kx] - sx * a[kz], ay = a[ky] - sy * a[kz];
            double bx = b[kx] - sx * b[kz], by = b[ky] - sy * b[kz];
            double cx = c[kx] - sx * c[kz], cy = c[ky] - sy * c[kz];

            // Adjacent faces evaluate their shared edge with the same operands in reverse order.
            double wa = bx * cy - by * cx, wb = cx * ay - cy * ax, wc = ax * by - ay * bx;
            if ((wa < 0 || wb < 0 || wc < 0) && (wa > 0 || wb > 0 || wc > 0))
                return false;

            double det = wa + wb + wc;
            if (det == 0 || !double.IsFinite(det))
                return false;

            weights = new SurfaceVector(wa / det, wb / det, wc / det);
            t = (weights.X * a[kz] + weights.Y * b[kz] + weights.Z * c[kz]) / dz;
            return double.IsFinite(t) && t >= near && t <= far;
        }
    }
}
