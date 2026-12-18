using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Geometry;

// World-space spheres, immutable once built. A sphere that moves is handled by the owner, never patched in.
internal sealed class SphereBvh
{
    private const int LeafSpheres = 4;
    private const int MaxDepth = 64;

    // An internal node (Left >= 0) holds its right child in Start.
    private struct Node
    {
        public Vector3 Min;
        public Vector3 Max;
        public int Left;   // -1 for a leaf
        public int Start;
        public int Count;
    }

    private readonly Node[] nodes;
    private readonly int[] order;
    private readonly Vector3[] centers;
    private readonly float[] radii;

    private SphereBvh(Node[] nodes, int[] order, Vector3[] centers, float[] radii)
    {
        this.nodes = nodes;
        this.order = order;
        this.centers = centers;
        this.radii = radii;
    }

    // Spheres with a non-finite center or radius are left out: no ray can hit them.
    public static SphereBvh Build(Vector3[] centers, float[] radii, int count)
    {
        var order = new int[count];
        var kept = 0;
        for (var i = 0; i < count; i++)
        {
            var c = centers[i];
            if (float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z) && float.IsFinite(radii[i]) && radii[i] >= 0f)
                order[kept++] = i;
        }

        var list = new List<Node>(2 * (kept / LeafSpheres + 1));
        if (kept > 0)
            BuildRange(list, order, centers, radii, 0, kept, 0);

        return new SphereBvh(list.ToArray(), order, centers, radii);
    }

    private static int BuildRange(List<Node> nodes, int[] order, Vector3[] centers, float[] radii, int lo, int hi, int depth)
    {
        var self = nodes.Count;
        nodes.Add(default); // filled after the children

        var count = hi - lo;
        if (count <= LeafSpheres || depth >= MaxDepth - 1)
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            for (var i = lo; i < hi; i++)
            {
                var c = centers[order[i]];
                var r = new Vector3(radii[order[i]]);
                min = Vector3.Min(min, c - r);
                max = Vector3.Max(max, c + r);
            }

            nodes[self] = new Node { Min = min, Max = max, Left = -1, Start = lo, Count = count };
            return self;
        }

        Vector3 cmin = new(float.MaxValue), cmax = new(float.MinValue);
        for (var i = lo; i < hi; i++)
        {
            var c = centers[order[i]];
            cmin = Vector3.Min(cmin, c);
            cmax = Vector3.Max(cmax, c);
        }

        // Midpoint of the widest center axis, falling back to a count split when one side is empty.
        var extent = cmax - cmin;
        var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        var split = 0.5f * (Axis(cmin, axis) + Axis(cmax, axis));

        var i0 = lo;
        var j0 = hi - 1;
        while (i0 <= j0)
        {
            while (i0 <= j0 && Axis(centers[order[i0]], axis) < split)
                i0++;
            while (i0 <= j0 && Axis(centers[order[j0]], axis) >= split)
                j0--;
            if (i0 < j0)
                (order[i0], order[j0]) = (order[j0], order[i0]);
        }

        var mid = i0;
        if (mid == lo || mid == hi)
            mid = lo + count / 2;

        var left = BuildRange(nodes, order, centers, radii, lo, mid, depth + 1);
        var right = BuildRange(nodes, order, centers, radii, mid, hi, depth + 1);
        nodes[self] = new Node
        {
            Min = Vector3.Min(nodes[left].Min, nodes[right].Min),
            Max = Vector3.Max(nodes[left].Max, nodes[right].Max),
            Left = left,
            Start = right,
            Count = -1,
        };
        return self;
    }

    private static float Axis(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    // Appends every sphere the ray crosses at or before maxDistance, unordered. direction is normalized.
    public void Query(Vector3 origin, Vector3 direction, float maxDistance, List<SphereHit> results)
    {
        if (nodes.Length == 0)
            return;

        var inv = new Vector3(
            MathF.Abs(direction.X) > 1e-12f ? 1f / direction.X : float.PositiveInfinity,
            MathF.Abs(direction.Y) > 1e-12f ? 1f / direction.Y : float.PositiveInfinity,
            MathF.Abs(direction.Z) > 1e-12f ? 1f / direction.Z : float.PositiveInfinity);

        Span<int> stack = stackalloc int[MaxDepth + 1];
        var sp = 0;
        stack[sp++] = 0;

        while (sp > 0)
        {
            ref readonly var node = ref nodes[stack[--sp]];
            if (!Geometry3DHelper.RayBox(origin, inv, node.Min, node.Max, maxDistance))
                continue;

            if (node.Left < 0)
            {
                for (var k = 0; k < node.Count; k++)
                {
                    var id = order[node.Start + k];
                    if (TryEnter(origin, direction, centers[id], radii[id], out var entry, out var t) && entry <= maxDistance)
                        results.Add(new SphereHit(id, entry, t));
                }

                continue;
            }

            if (sp + 2 <= stack.Length)
            {
                stack[sp++] = node.Left;
                stack[sp++] = node.Start;
            }
        }
    }

    // entry is the nearest the ray can touch anything inside the sphere, 0 from within. t is Geometry3DHelper.RaySphere's root.
    public static bool TryEnter(Vector3 origin, Vector3 direction, Vector3 center, float radius, out float entry, out float t)
    {
        entry = 0f;
        if (!Geometry3DHelper.RaySphere(origin, direction, center, radius, out t))
            return false;

        if (Vector3.DistanceSquared(origin, center) > radius * radius)
            entry = t;
        return true;
    }
}

internal readonly record struct SphereHit(int Index, float Entry, float Distance);
