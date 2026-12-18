using FluentAssertions;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using System;
using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// A path keeps its width through every corner. The eye sits far up +Y over a path in the XZ plane, so the strip
/// lies flat and its width can be measured in that plane.
/// </summary>
public class Draw3DCameraRibbonTests
{
    private const float Width = 0.4f;
    private static readonly Vector3 Eye = new(0f, 100000f, 0f);

    private static (List<Vertex3D> Verts, List<ushort> Indices) Write(Vector3[] points, bool closed = false,
        LineJoin join = LineJoin.Miter, LineCap cap = LineCap.Butt, float miterLimit = 4f, int roundSegments = 8)
    {
        var verts = new List<Vertex3D>();
        var indices = new List<ushort>();
        CameraRibbon.Write(verts, indices, points, Width, Eye, closed, join, cap, miterLimit, roundSegments);
        verts.Count.Should().BeLessThanOrEqualTo(CameraRibbon.VertexBound(points.Length, closed, join, cap, roundSegments));
        indices.Should().OnlyContain(i => i < verts.Count);
        (indices.Count % 3).Should().Be(0);
        return (verts, indices);
    }

    private static float DistanceToLine(Vector3 p, Vector3 a, Vector3 b)
    {
        var d = Vector3.Normalize(b - a);
        var v = p - a;
        return (v - d * Vector3.Dot(v, d)).Length();
    }

    private static float Area(List<Vertex3D> verts, List<ushort> indices)
    {
        var area = 0f;
        for (var i = 0; i < indices.Count; i += 3)
        {
            var a = verts[indices[i]].Position;
            var b = verts[indices[i + 1]].Position;
            var c = verts[indices[i + 2]].Position;
            area += Vector3.Cross(b - a, c - a).Length() * 0.5f;
        }

        return area;
    }

    [Fact]
    public void StraightSegment_IsTwoPairsAHalfWidthOut()
    {
        var (verts, indices) = Write([new Vector3(0f, 0f, 0f), new Vector3(3f, 0f, 0f)]);

        verts.Should().HaveCount(4);
        indices.Should().HaveCount(6);
        foreach (var v in verts)
            MathF.Abs(v.Position.Z).Should().BeApproximately(Width * 0.5f, 1e-4f);
    }

    [Fact]
    public void RightAngleMiter_KeepsBothSegmentsAtFullWidth()
    {
        var a = new Vector3(0f, 0f, 0f);
        var b = new Vector3(3f, 0f, 0f);
        var c = new Vector3(3f, 0f, 3f);
        var (verts, _) = Write([a, b, c]);

        verts.Should().HaveCount(6);
        for (var i = 2; i <= 3; i++)
        {
            DistanceToLine(verts[i].Position, a, b).Should().BeApproximately(Width * 0.5f, 1e-3f);
            DistanceToLine(verts[i].Position, b, c).Should().BeApproximately(Width * 0.5f, 1e-3f);
        }
    }

    [Fact]
    public void SharpCorner_PastTheLimit_IsBeveled()
    {
        // A 20 degree corner: the miter would reach 5.76 half widths out.
        var (sin, cos) = MathF.SinCos(20f * MathF.PI / 180f);
        var points = new[] { new Vector3(5f, 0f, 0f), Vector3.Zero, new Vector3(5f * cos, 0f, 5f * sin) };

        var (mitered, _) = Write(points, miterLimit: 10f);
        var (beveled, _) = Write(points, miterLimit: 4f);

        mitered.Should().HaveCount(6);
        beveled.Should().HaveCount(7);
        foreach (var v in beveled)
            Vector3.Distance(v.Position, Vector3.Zero).Should().BeLessThan(5f + Width);

        var reach = 0f;
        for (var i = 2; i <= 4; i++)
            reach = MathF.Max(reach, beveled[i].Position.Length());
        reach.Should().BeLessThan(Width * 0.5f * 5.8f);
    }

    [Fact]
    public void RoundJoin_PutsEveryOuterVertexOnTheArc()
    {
        var points = new[] { new Vector3(-3f, 0f, 0f), Vector3.Zero, new Vector3(0f, 0f, 3f) };

        var (verts, _) = Write(points, join: LineJoin.Round);

        verts.Count.Should().BeGreaterThan(7);
        // Everything between the first and last pair, the inner point aside, is a half width from the corner.
        for (var i = 3; i < verts.Count - 2; i++)
            verts[i].Position.Length().Should().BeApproximately(Width * 0.5f, 1e-3f);
    }

    [Fact]
    public void Caps_AddTheirExactArea()
    {
        var points = new[] { new Vector3(0f, 0f, 0f), new Vector3(3f, 0f, 0f) };

        var butt = Area(Write(points).Verts, Write(points).Indices);
        var (sv, si) = Write(points, cap: LineCap.Square);
        var (rv, ri) = Write(points, cap: LineCap.Round, roundSegments: 32);

        butt.Should().BeApproximately(3f * Width, 1e-3f);
        Area(sv, si).Should().BeApproximately((3f + Width) * Width, 1e-3f);
        Area(rv, ri).Should().BeApproximately(3f * Width + MathF.PI * Width * Width * 0.25f, 2e-3f);
    }

    [Fact]
    public void ClosedSquare_MitersAllFourCorners()
    {
        var points = new[] { new Vector3(0f, 0f, 0f), new Vector3(4f, 0f, 0f), new Vector3(4f, 0f, 4f), new Vector3(0f, 0f, 4f) };

        var (verts, indices) = Write(points, closed: true);

        verts.Should().HaveCount(10);
        indices.Should().HaveCount(24);
        // Outer 4.4 squared minus inner 3.6 squared.
        Area(verts, indices).Should().BeApproximately(4.4f * 4.4f - 3.6f * 3.6f, 1e-2f);
    }

    [Fact]
    public void RepeatedPoints_AndReversals_StayFinite()
    {
        var points = new[] { Vector3.Zero, Vector3.Zero, new Vector3(2f, 0f, 0f), new Vector3(2f, 0f, 0f), Vector3.Zero };

        foreach (var join in Enum.GetValues<LineJoin>())
        {
            var (verts, _) = Write(points, join: join, cap: LineCap.Round);
            foreach (var v in verts)
            {
                float.IsFinite(v.Position.X + v.Position.Y + v.Position.Z).Should().BeTrue();
                v.Position.Length().Should().BeLessThan(2f + Width * 3f);
            }
        }
    }
}
