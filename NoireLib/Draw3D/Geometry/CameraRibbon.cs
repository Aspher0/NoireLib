using NoireLib.Draw3D.Enums;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Geometry;

// A polyline as a strip facing the eye, constant in width through every corner.
internal static class CameraRibbon
{
    private const int MaxRoundSegments = 32;

    // Below this the corner is straight and both edges meet in one vertex pair.
    private const float StraightEpsilon = 1e-4f;

    // Upper bound on the vertices Write appends.
    public static int VertexBound(int pointCount, bool closed, LineJoin join, LineCap cap, int roundSegments)
    {
        var arc = Math.Clamp(roundSegments, 1, MaxRoundSegments);
        var perStation = join == LineJoin.Round ? 3 + arc : 4;
        var stations = closed ? pointCount + 1 : pointCount;
        var caps = !closed && cap == LineCap.Round ? 2 * (arc + 2) : 0;
        return stations * perStation + caps;
    }

    public static void Write(List<Vertex3D> verts, List<ushort> indices, ReadOnlySpan<Vector3> points, float width, Vector3 eye,
        bool closed, LineJoin join = LineJoin.Miter, LineCap cap = LineCap.Butt, float miterLimit = 4f, int roundSegments = 8,
        ReadOnlySpan<Vector4> colors = default)
    {
        var count = points.Length;
        if (count < 2)
            return;

        var hw = width * 0.5f;
        var arc = Math.Clamp(roundSegments, 1, MaxRoundSegments);
        var stations = closed ? count + 1 : count;
        var prevL = -1;
        var prevR = -1;
        var firstL = -1;
        var firstR = -1;

        // u is the distance along the path in world units, which dashes are measured in.
        var u = 0f;
        for (var i = 0; i < stations; i++)
        {
            if (i > 0)
                u += Vector3.Distance(points[(i - 1) % count], points[i % count]);

            // One color per point, white without them.
            var tint = colors.Length == count ? colors[i % count] : Vector4.One;

            // A closed path ends on a copy of its first pair, carrying the far end of the texture.
            if (closed && i == count)
            {
                var l = Add(verts, verts[firstL].Position, verts[firstL].Normal, u, 0f, tint);
                var r = Add(verts, verts[firstR].Position, verts[firstR].Normal, u, 1f, tint);
                Quad(indices, prevL, prevR, l, r);
                break;
            }

            var p = points[i];
            var hasIn = closed || i > 0;
            var hasOut = closed || i < count - 1;
            var toPrev = hasIn ? p - points[(i - 1 + count) % count] : Vector3.Zero;
            var toNext = hasOut ? points[(i + 1) % count] - p : Vector3.Zero;
            var lenIn = toPrev.Length();
            var lenOut = toNext.Length();
            var dIn = lenIn > 1e-5f ? toPrev / lenIn : Vector3.Zero;
            var dOut = lenOut > 1e-5f ? toNext / lenOut : Vector3.Zero;
            if (dIn == Vector3.Zero)
                dIn = dOut;
            if (dOut == Vector3.Zero)
                dOut = dIn;
            if (dIn == Vector3.Zero)
                dIn = dOut = Vector3.UnitZ;

            var toEye = eye - p;
            var s0 = Side(dIn, toEye);
            var s1 = Side(dOut, toEye);
            var normal = Vector3.Cross(s0, dIn);
            normal = normal.LengthSquared() < 1e-10f ? Vector3.UnitY : Vector3.Normalize(normal);

            int inL, inR, outL, outR;
            if (!hasIn || !hasOut)
            {
                var side = hasOut ? s1 : s0;
                var outward = hasOut ? -dOut : dIn;
                var end = cap == LineCap.Square ? p + outward * hw : p;
                inL = outL = Add(verts, end - side * hw, normal, u, 0f, tint);
                inR = outR = Add(verts, end + side * hw, normal, u, 1f, tint);

                if (cap == LineCap.Round)
                    Fan(verts, indices, p, -side, outward, hw, MathF.PI, arc, normal, u, tint);
            }
            else
            {
                var sum = s0 + s1;
                var sumLen = sum.Length();
                if (sumLen < StraightEpsilon)
                {
                    // The path doubles back on itself: each segment keeps its own square end.
                    inL = Add(verts, p - s0 * hw, normal, u, 0f, tint);
                    inR = Add(verts, p + s0 * hw, normal, u, 1f, tint);
                    outL = Add(verts, p - s1 * hw, normal, u, 0f, tint);
                    outR = Add(verts, p + s1 * hw, normal, u, 1f, tint);
                }
                else
                {
                    var m = sum / sumLen;
                    var cosHalf = Vector3.Dot(m, s0);
                    var ratio = cosHalf > 1e-4f ? 1f / cosHalf : float.MaxValue;
                    var turn = Vector3.Dot(Vector3.Cross(dIn, dOut), toEye);

                    if (ratio - 1f < StraightEpsilon || turn == 0f || (join == LineJoin.Miter && ratio <= miterLimit))
                    {
                        inL = outL = Add(verts, p - m * (hw * ratio), normal, u, 0f, tint);
                        inR = outR = Add(verts, p + m * (hw * ratio), normal, u, 1f, tint);
                    }
                    else
                    {
                        // The inner edges meet in one point. It never reaches past the shorter neighbour segment.
                        var sign = turn > 0f ? 1f : -1f;
                        var innerLen = MathF.Min(hw * ratio, MathF.Max(hw, MathF.Min(lenIn, lenOut)));
                        var inner = Add(verts, p - m * (sign * innerLen), normal, u, sign > 0f ? 0f : 1f, tint);
                        var outerV = sign > 0f ? 1f : 0f;
                        var outerIn = Add(verts, p + s0 * (sign * hw), normal, u, outerV, tint);

                        var last = outerIn;
                        if (join == LineJoin.Round)
                        {
                            var a = s0 * sign;
                            var b = s1 * sign;
                            var angle = MathF.Acos(Math.Clamp(Vector3.Dot(a, b), -1f, 1f));
                            var perp = b - a * Vector3.Dot(a, b);
                            perp = perp.LengthSquared() < 1e-10f ? Vector3.Zero : Vector3.Normalize(perp);
                            var steps = Math.Clamp((int)MathF.Ceiling(angle / MathF.PI * arc), 1, arc);
                            for (var k = 1; k < steps; k++)
                            {
                                var (sin, cos) = MathF.SinCos(angle * k / steps);
                                var next = Add(verts, p + (a * cos + perp * sin) * hw, normal, u, outerV, tint);
                                Triangle(indices, inner, last, next);
                                last = next;
                            }
                        }

                        var outerOut = Add(verts, p + s1 * (sign * hw), normal, u, outerV, tint);
                        Triangle(indices, inner, last, outerOut);

                        inL = sign > 0f ? inner : outerIn;
                        inR = sign > 0f ? outerIn : inner;
                        outL = sign > 0f ? inner : outerOut;
                        outR = sign > 0f ? outerOut : inner;
                    }
                }
            }

            if (i == 0)
            {
                firstL = inL;
                firstR = inR;
            }
            else
            {
                Quad(indices, prevL, prevR, inL, inR);
            }

            prevL = outL;
            prevR = outR;
        }
    }

    private static Vector3 Side(Vector3 direction, Vector3 toEye)
    {
        var side = Vector3.Cross(direction, toEye);
        return side.LengthSquared() < 1e-10f ? Vector3.UnitY : Vector3.Normalize(side);
    }

    // A fan around center, sweeping from `from` toward `toward`.
    private static void Fan(List<Vertex3D> verts, List<ushort> indices, Vector3 center, Vector3 from, Vector3 toward, float radius, float angle, int steps, Vector3 normal, float u, Vector4 tint)
    {
        var hub = Add(verts, center, normal, u, 0.5f, tint);
        var last = Add(verts, center + from * radius, normal, u, 0f, tint);
        for (var k = 1; k <= steps; k++)
        {
            var (sin, cos) = MathF.SinCos(angle * k / steps);
            var next = Add(verts, center + (from * cos + toward * sin) * radius, normal, u, (float)k / steps, tint);
            Triangle(indices, hub, last, next);
            last = next;
        }
    }

    private static int Add(List<Vertex3D> verts, Vector3 position, Vector3 normal, float u, float v, Vector4 tint)
    {
        verts.Add(new Vertex3D(position, normal, new Vector2(u, v), tint));
        return verts.Count - 1;
    }

    private static void Quad(List<ushort> indices, int l0, int r0, int l1, int r1)
    {
        indices.Add((ushort)l0);
        indices.Add((ushort)r0);
        indices.Add((ushort)r1);
        indices.Add((ushort)l0);
        indices.Add((ushort)r1);
        indices.Add((ushort)l1);
    }

    private static void Triangle(List<ushort> indices, int a, int b, int c)
    {
        indices.Add((ushort)a);
        indices.Add((ushort)b);
        indices.Add((ushort)c);
    }
}
