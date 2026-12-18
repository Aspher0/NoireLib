using System;
using System.Numerics;
using FluentAssertions;
using Xunit;
using NoireLib.Helpers;

namespace NoireLib.Tests;

/// <summary>Checks original triangle identities, affine distances and bounded static-mesh traversal.</summary>
public class StaticMeshSurfaceHelperTests
{
    private static Vector3[] Tri(float x) =>
        [new(x, 0, 0), new(x, 2, 0), new(x, 0, 2)];

    private static IndexedSurfaceMesh Mesh(Vector3[] v, ushort[] idx, int offset = 0)
    {
        IndexedSurfaceMesh.TryCreate(v, idx, out var mesh, offset).Should().BeTrue();
        return mesh!;
    }

    private static SurfacePlacement Put(IndexedSurfaceMesh mesh, Matrix4x4 transform)
    {
        SurfacePlacement.TryCreate(mesh, transform, out var p).Should().BeTrue();
        return p;
    }

    [Fact]
    public void Cast_CoplanarBraceAndReversedWinding_PreservesBothIdentitiesAndWeights()
    {
        var p = Put(Mesh(Tri(-.4296875f), [0, 1, 2, 2, 1, 0], 198), Matrix4x4.Identity);
        var hits = new SurfaceTriangleHit[4];
        var r = StaticMeshSurfaceHelper.Cast(new(-1, .50f, .25f), new(4, 0, 0), [p], hits);
        r.Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.Complete, 2, 2));
        hits[0].TriangleOrdinal.Should().Be(198);
        hits[1].TriangleOrdinal.Should().Be(199);
        hits[0].Barycentric.Should().Be(new Vector3(.625f, .25f, .125f));
        hits[1].Barycentric.Should().Be(new Vector3(.125f, .25f, .625f));
        hits[0].Distance.Should().Be(.5703125);
        hits[0].WorldPoint.Should().Be(new Vector3(-.4296875f, .5f, .25f));
        hits[0].LocalPoint.Should().Be(hits[0].WorldPoint);
    }

    [Fact]
    public void Cast_SharedEdge_ReportsBothAdjacentTriangles()
    {
        Vector3[] v = [new(0, 0, 0), new(0, 1, 0), new(0, 0, 1), new(0, 1, 1)];
        var p = Put(Mesh(v, [0, 1, 2, 1, 3, 2], 40), Matrix4x4.Identity);
        var dst = new SurfaceTriangleHit[2];
        var r = StaticMeshSurfaceHelper.Cast(new(-1, .5f, .5f), Vector3.UnitX, [p], dst);
        r.TotalHits.Should().Be(2);
        dst[0].TriangleOrdinal.Should().Be(40);
        dst[1].TriangleOrdinal.Should().Be(41);
        dst[0].Barycentric.X.Should().Be(0);
        dst[1].Barycentric.Y.Should().Be(0);
    }

    [Fact]
    public void Cast_RotatedMirroredNonuniformScale_UsesWorldDistanceAndOriginalWeights()
    {
        var local = new Vector3(1, .50f, .25f);
        var m = new Matrix4x4(0, 0, -3, 0, 0, 2, 0, 0, -0.5f, 0, 0, 0, 11, 18, 24, 1);
        var dir = Vector3.TransformNormal(Vector3.UnitX, m);
        var origin = Vector3.Transform(local - 2 * Vector3.UnitX, m);
        var p = Put(Mesh(Tri(1), [0, 1, 2], 17), m);
        var dst = new SurfaceTriangleHit[1];
        var r = StaticMeshSurfaceHelper.Cast(origin, dir, [p], dst, near: 6, far: 6);
        r.TotalHits.Should().Be(1);
        dst[0].Distance.Should().Be(6);
        dst[0].Barycentric.Should().Be(new Vector3(.625f, .25f, .125f));
        dst[0].LocalPoint.Should().Be(local);
        dst[0].WorldPoint.Should().Be(Vector3.Transform(local, m));
        StaticMeshSurfaceHelper.Cast(origin, dir, [p], dst, far: 5.9).TotalHits.Should().Be(0);
    }

    [Fact]
    public void Cast_FrontBackRecessAndUnsortedInstances_RetainsOrderedNearestAndRunnerUp()
    {
        var m = Mesh(Tri(0), [0, 1, 2]);
        var p0 = Put(m, Matrix4x4.CreateTranslation(-.41845703125f, 0, 0));
        var p1 = Put(m, Matrix4x4.CreateTranslation(-.4296875f, 0, 0));
        var p2 = Put(m, Matrix4x4.CreateTranslation(.9f, 0, 0));
        var d = new SurfaceTriangleHit[2];
        var r = StaticMeshSurfaceHelper.Cast(new(-1, .5f, .252f), Vector3.UnitX, [p2, p0, p1, p1], d);
        r.Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.Complete, 4, 2));
        r.IsTruncated.Should().BeTrue();
        d[0].PlacementIndex.Should().Be(2);
        d[1].PlacementIndex.Should().Be(3);
        d[0].Distance.Should().Be(d[1].Distance);
        r = StaticMeshSurfaceHelper.Cast(new(-1, .5f, .252f), Vector3.UnitX, [p2, p0, p1], d);
        d[1].Distance.Should().BeApproximately(d[0].Distance + .01123046875, 1e-12);
    }

    [Fact]
    public void TryCreate_MalformedMeshOrPose_RejectsWithNoUsableValue()
    {
        IndexedSurfaceMesh.TryCreate(Tri(0), [0, 1], out _).Should().BeFalse();
        IndexedSurfaceMesh.TryCreate(Tri(0), [0, 1, 3], out _).Should().BeFalse();
        IndexedSurfaceMesh.TryCreate([new(float.NaN, 0, 0), Vector3.Zero, Vector3.One], [0, 1, 2], out _).Should().BeFalse();
        IndexedSurfaceMesh.TryCreate(Tri(0), [0, 1, 2], out _, -1).Should().BeFalse();
        IndexedSurfaceMesh.TryCreate(Tri(0), [0, 1, 2, 0, 1, 2], out _, int.MaxValue).Should().BeFalse();
        var mesh = Mesh(Tri(0), [0, 1, 2]);
        SurfacePlacement.TryCreate(mesh, Matrix4x4.CreateScale(0, 1, 2), out _).Should().BeFalse();
        var nonaffine = Matrix4x4.Identity;
        nonaffine.M34 = .3f;
        SurfacePlacement.TryCreate(mesh, nonaffine, out _).Should().BeFalse();
        var bad = Matrix4x4.Identity;
        bad.M31 = float.NaN;
        SurfacePlacement.TryCreate(mesh, bad, out _).Should().BeFalse();
    }

    [Fact]
    public void Cast_MutatedInputAndDegenerateTriangle_UsesImmutableSnapshotAndSkipsDegenerate()
    {
        var v = Tri(0);
        ushort[] ix = [0, 0, 0, 0, 1, 2];
        var p = Put(Mesh(v, ix, 310), Matrix4x4.Identity);
        v[0] = new(float.NaN);
        ix[3] = 90;
        var dst = new SurfaceTriangleHit[4];
        var r = StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.UnitX, [p], dst);
        r.TotalHits.Should().Be(1);
        dst[0].TriangleOrdinal.Should().Be(311);
    }

    [Fact]
    public void Cast_ExhaustedBudgetOrInvalidPlacement_DiscardsPartialOutput()
    {
        var p = Put(Mesh(Tri(0), [0, 1, 2]), Matrix4x4.Identity);
        var dst = new SurfaceTriangleHit[1];
        var r = StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.UnitX, [p, p], dst, triangleBudget: 1);
        r.Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.BudgetExceeded, 0, 0));
        dst[0].Should().Be(default);
        r = StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.UnitX, [p, default], dst);
        r.Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.InvalidInput, 0, 0));
        dst[0].Should().Be(default);
        StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.Zero, [p], dst).Status.Should().Be(SurfaceTraceStatus.InvalidInput);
        StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.UnitX, [p], dst, near: 1, far: .5).Status.Should().Be(SurfaceTraceStatus.InvalidInput);
    }

    [Fact]
    public void Cast_ParallelAxisStartsOnBoxFaceOrTinyTriangles_PreservesBoundaryHit()
    {
        var p = Put(Mesh(Tri(0), [0, 1, 2]), Matrix4x4.Identity);
        var dst = new SurfaceTriangleHit[2];
        StaticMeshSurfaceHelper.Cast(new(-1, 0, 0), Vector3.UnitX, [p], dst).TotalHits.Should().Be(1);
        StaticMeshSurfaceHelper.Cast(new(-1, -.01f, 0), Vector3.UnitX, [p], dst).TotalHits.Should().Be(0);
        Vector3[] v = [Vector3.Zero, new(0, 1e-6f, 0), new(0, 0, 1e-6f)];
        p = Put(Mesh(v, [0, 1, 2]), Matrix4x4.Identity);
        StaticMeshSurfaceHelper.Cast(new(-1, 2e-7f, 3e-7f), Vector3.UnitX, [p], dst).TotalHits.Should().Be(1);
        dst[0].Barycentric.X.Should().BeApproximately(.5f, 1e-6f);
    }

    [Fact]
    public void Cast_MissAndEmptyBuffers_DistinguishesCountFromCoverage()
    {
        var p = Put(Mesh(Tri(0), [0, 1, 2]), Matrix4x4.Identity);
        StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.UnitX, [p], []).Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.Complete, 1, 0));
        StaticMeshSurfaceHelper.Cast(new(-1, 99, 99), Vector3.UnitX, [p], [], triangleBudget: 0).Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.Complete, 0, 0));
        StaticMeshSurfaceHelper.Cast(new(-1, .25f, .25f), Vector3.UnitX, [], []).Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.Complete, 0, 0));
    }

    [Fact]
    public void Cast_ShuffledDepthsOverMultipleBufferSizes_PreservesEveryOrderStatistic()
    {
        var mesh = Mesh(Tri(0), [0, 1, 2], 53);
        var parts = new SurfacePlacement[59];
        for (int i = 0; i < parts.Length; i++)
            parts[i] = Put(mesh, Matrix4x4.CreateTranslation(((i * 19) % 59) / 8f, 0, 0));
        foreach (int k in new[] { 0, 1, 2, 3, 5, 37, 59, 61 })
        {
            var dst = new SurfaceTriangleHit[k];
            var result = StaticMeshSurfaceHelper.Cast(new(-1, .625f, .375f), Vector3.UnitX, parts, dst);
            result.Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.Complete, 59, Math.Min(59, k)));
            for (int rank = 0; rank < result.Written; rank++)
            {
                dst[rank].Distance.Should().Be(1 + rank / 8.0);
                ((dst[rank].PlacementIndex * 19) % 59).Should().Be(rank);
            }
        }
    }

    [Fact]
    public void Cast_ShearedScaledInstancesAndNonunitRays_RecoversOriginalWeightsAndMetricDistance()
    {
        var mesh = Mesh(Tri(0), [0, 1, 2], 9);
        var dst = new SurfaceTriangleHit[1];
        for (int i = 1; i < 160; i++)
        {
            float y = .2f + ((i * 11) % 23) / 32f, z = .15f + ((i * 7) % 29) / 48f;
            var m = new Matrix4x4(1 + i / 73f, .24f, .45f, 0, .13f, 1 + (i % 11) / 17f, -.2f, 0, .06f, .32f, -2.1f, 0, i / 4f, 11.50f, -17f, 1);
            var point = new Vector3(0, y, z);
            var from = point - new Vector3(2, -.18f, .31f);
            var world = Vector3.Transform(point, m);
            var eye = Vector3.Transform(from, m);
            var ray = (world - eye) * 7.3f;
            var r = StaticMeshSurfaceHelper.Cast(eye, ray, [Put(mesh, m)], dst);
            r.TotalHits.Should().Be(1);
            dst[0].Distance.Should().BeApproximately(Vector3.Distance(eye, world), 1e-5);
            Vector3.Distance(dst[0].LocalPoint, point).Should().BeLessThan(8e-6f);
            Vector3.Distance(dst[0].WorldPoint, world).Should().BeLessThan(8e-6f);
            Vector3.Distance(dst[0].Barycentric, new Vector3(1 - (y + z) * .5f, y * .5f, z * .5f)).Should().BeLessThan(8e-6f);
        }
    }

    [Fact]
    public void Cast_ExcessiveOffRayPlacementCount_DoesNotWalkTheEntireScene()
    {
        var p = Put(Mesh(Tri(0), [0, 1, 2]), Matrix4x4.Identity);
        var dst = new SurfaceTriangleHit[1];
        var r = StaticMeshSurfaceHelper.Cast(new(-1, 20, 20), Vector3.UnitX, [p, p, p], dst, placementBudget: 2);
        r.Should().Be(new SurfaceTraceResult(SurfaceTraceStatus.BudgetExceeded, 0, 0));
    }

    [Fact]
    public void Cast_SinglePlacement_ReturnsOriginalTriangleAndRunnerUp()
    {
        var mesh = Mesh(Tri(0), [2, 0, 1, 0, 1, 2], 410);
        var placement = Put(mesh, Matrix4x4.Identity);
        var result = StaticMeshSurfaceHelper.Cast(new(-1, .50f, .25f), Vector3.UnitX, placement, out var first, out var next);

        result.Written.Should().Be(2);
        first.TriangleOrdinal.Should().Be(410);
        next.TriangleOrdinal.Should().Be(411);
        mesh.TryGetTriangle(first.TriangleOrdinal, out var a, out var b, out var c).Should().BeTrue();
        (first.Barycentric.X * a + first.Barycentric.Y * b + first.Barycentric.Z * c).Should().Be(first.LocalPoint);
        mesh.TryGetTriangle(int.MinValue, out _, out _, out _).Should().BeFalse();
        mesh.TryGetTriangle(412, out _, out _, out _).Should().BeFalse();
    }
}
