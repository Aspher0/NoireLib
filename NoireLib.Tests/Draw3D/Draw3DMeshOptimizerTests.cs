using FluentAssertions;
using NoireLib.Draw3D.Geometry;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// The GPU reorder must draw exactly the triangles it was given: the same corners, the same winding, only in
/// another order and under other vertex numbers.
/// </summary>
public class Draw3DMeshOptimizerTests
{
    private static (Vertex3D[] Vertices, uint[] Indices) ShuffledGrid(int n, int seed)
    {
        var verts = new Vertex3D[(n + 1) * (n + 1)];
        for (var z = 0; z <= n; z++)
        {
            for (var x = 0; x <= n; x++)
                verts[(z * (n + 1)) + x] = new Vertex3D(new Vector3(x, MathF.Sin(x * 0.3f) * MathF.Cos(z * 0.2f), z), Vector3.UnitY, new Vector2(x, z), Vector4.One);
        }

        var tris = new List<(uint, uint, uint)>();
        for (var z = 0; z < n; z++)
        {
            for (var x = 0; x < n; x++)
            {
                var i0 = (uint)((z * (n + 1)) + x);
                var i2 = (uint)(((z + 1) * (n + 1)) + x);
                tris.Add((i0, i2, i0 + 1));
                tris.Add((i0 + 1, i2, i2 + 1));
            }
        }

        var rng = new Random(seed);
        var shuffled = tris.OrderBy(_ => rng.Next()).ToArray();
        return (verts, shuffled.SelectMany(t => new[] { t.Item1, t.Item2, t.Item3 }).ToArray());
    }

    // Each triangle as its three corner positions, rotated to start at its smallest corner so winding is kept.
    private static List<string> Triangles(Vertex3D[] vertices, uint[] indices)
    {
        var list = new List<string>();
        for (var t = 0; t < indices.Length; t += 3)
        {
            var p = new[] { vertices[indices[t]].Position, vertices[indices[t + 1]].Position, vertices[indices[t + 2]].Position };
            var keys = p.Select(v => $"{v.X:R},{v.Y:R},{v.Z:R}").ToArray();
            var first = Array.IndexOf(keys, keys.Min(StringComparer.Ordinal));
            list.Add($"{keys[first]}|{keys[(first + 1) % 3]}|{keys[(first + 2) % 3]}");
        }

        list.Sort(StringComparer.Ordinal);
        return list;
    }

    [Fact]
    public void Reorder_DrawsTheSameTriangles_WithFewerVertexRuns()
    {
        var (vertices, indices) = ShuffledGrid(60, 42);
        var before = Triangles(vertices, indices);
        var missesBefore = MeshOptimizer.AverageCacheMissRatio(indices);

        MeshOptimizer.OptimizeVertexCache(indices, vertices.Length);
        var ordered = MeshOptimizer.OptimizeVertexFetch(vertices, indices);

        Triangles(ordered, indices).Should().Equal(before);
        ordered.Should().HaveCount(vertices.Length);
        var missesAfter = MeshOptimizer.AverageCacheMissRatio(indices);
        missesBefore.Should().BeGreaterThan(2.5f, "shuffled triangles share almost nothing with their neighbours");
        missesAfter.Should().BeLessThan(0.85f, "a grid has half a vertex per triangle");
    }

    [Fact]
    public void VertexFetch_NumbersVerticesInFirstUseOrder_AndDropsUnusedOnes()
    {
        var vertices = Enumerable.Range(0, 6).Select(i => new Vertex3D(new Vector3(i, 0f, 0f), Vector3.UnitY, Vector2.Zero, Vector4.One)).ToArray();
        uint[] indices = [4, 2, 5, 2, 4, 0];

        var ordered = MeshOptimizer.OptimizeVertexFetch(vertices, indices);

        indices.Should().Equal(0u, 1u, 2u, 1u, 0u, 3u);
        ordered.Select(v => v.Position.X).Should().Equal(4f, 2f, 5f, 0f);
    }

    [Fact]
    public void Reorder_LeavesTinyDegenerateAndMalformedInputAlone()
    {
        uint[] one = [0, 1, 2];
        MeshOptimizer.OptimizeVertexCache(one, 3);
        one.Should().Equal(0u, 1u, 2u);

        uint[] outOfRange = [0, 1, 2, 2, 1, 9];
        MeshOptimizer.OptimizeVertexCache(outOfRange, 4);
        outOfRange.Should().Equal(0u, 1u, 2u, 2u, 1u, 9u);

        uint[] degenerate = [0, 0, 1, 1, 2, 2, 0, 1, 2, 2, 1, 3];
        var verts = Enumerable.Range(0, 4).Select(i => new Vertex3D(new Vector3(i, i * i, 0f), Vector3.UnitY, Vector2.Zero, Vector4.One)).ToArray();
        var before = Triangles(verts, degenerate);
        MeshOptimizer.OptimizeVertexCache(degenerate, 4);
        Triangles(verts, degenerate).Should().Equal(before);
    }
}
