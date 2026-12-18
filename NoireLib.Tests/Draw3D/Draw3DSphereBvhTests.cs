using FluentAssertions;
using NoireLib.Draw3D.Geometry;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// The pick broad phase must return exactly the spheres a linear scan returns: a sphere it drops is an object that
/// can no longer be hovered.
/// </summary>
public class Draw3DSphereBvhTests
{
    private static (Vector3[] Centers, float[] Radii) Scatter(int count, int seed)
    {
        var rng = new Random(seed);
        var centers = new Vector3[count];
        var radii = new float[count];
        for (var i = 0; i < count; i++)
        {
            centers[i] = new Vector3((float)(rng.NextDouble() * 200 - 100), (float)(rng.NextDouble() * 20), (float)(rng.NextDouble() * 200 - 100));
            radii[i] = (float)(rng.NextDouble() * 4 + 0.05);
        }

        return (centers, radii);
    }

    [Fact]
    public void Query_MatchesLinearScanOverRandomRays()
    {
        var (centers, radii) = Scatter(5000, 20260930);
        var bvh = SphereBvh.Build(centers, radii, centers.Length);
        var rng = new Random(7);
        var results = new List<SphereHit>();
        var totalHits = 0;

        for (var r = 0; r < 500; r++)
        {
            var origin = new Vector3((float)(rng.NextDouble() * 240 - 120), (float)(rng.NextDouble() * 40), (float)(rng.NextDouble() * 240 - 120));
            var dir = Vector3.Normalize(new Vector3((float)(rng.NextDouble() * 2 - 1), (float)(rng.NextDouble() * 1 - 0.5), (float)(rng.NextDouble() * 2 - 1)));

            var expected = new List<int>();
            for (var i = 0; i < centers.Length; i++)
            {
                if (Geometry3DHelper.RaySphere(origin, dir, centers[i], radii[i], out _))
                    expected.Add(i);
            }

            results.Clear();
            bvh.Query(origin, dir, float.PositiveInfinity, results);

            results.Select(h => h.Index).OrderBy(i => i).Should().Equal(expected);
            totalHits += expected.Count;
        }

        totalHits.Should().BeGreaterThan(500, "the rays should cross a fair number of spheres");
    }

    [Fact]
    public void Query_HonoursTheCountAndTheReach()
    {
        var centers = new[] { new Vector3(0f, 0f, 10f), new Vector3(0f, 0f, 50f), new Vector3(0f, 0f, 20f) };
        var radii = new[] { 1f, 1f, 1f };
        var bvh = SphereBvh.Build(centers, radii, 2); // the third is past the count
        var results = new List<SphereHit>();

        bvh.Query(Vector3.Zero, Vector3.UnitZ, 30f, results);

        results.Should().ContainSingle().Which.Index.Should().Be(0);
        results[0].Entry.Should().BeApproximately(9f, 1e-4f);
    }

    [Fact]
    public void Entry_IsZeroFromInsideTheSphere()
    {
        SphereBvh.TryEnter(Vector3.Zero, Vector3.UnitX, Vector3.Zero, 5f, out var entry, out var t).Should().BeTrue();

        entry.Should().Be(0f);
        t.Should().BeApproximately(5f, 1e-4f);
    }

    [Fact]
    public void Build_SkipsNonFiniteSpheres_AndSurvivesIdenticalCenters()
    {
        var centers = Enumerable.Repeat(new Vector3(1f, 2f, 3f), 300).Append(new Vector3(float.NaN, 0f, 0f)).ToArray();
        var radii = Enumerable.Repeat(0.5f, 301).ToArray();
        var bvh = SphereBvh.Build(centers, radii, centers.Length);
        var results = new List<SphereHit>();

        bvh.Query(new Vector3(1f, 2f, -10f), Vector3.UnitZ, float.PositiveInfinity, results);

        results.Should().HaveCount(300);
    }

    [Fact]
    public void Build_OfNothing_FindsNothing()
    {
        var bvh = SphereBvh.Build(Array.Empty<Vector3>(), Array.Empty<float>(), 0);
        var results = new List<SphereHit>();

        bvh.Query(Vector3.Zero, Vector3.UnitZ, float.PositiveInfinity, results);

        results.Should().BeEmpty();
    }
}
