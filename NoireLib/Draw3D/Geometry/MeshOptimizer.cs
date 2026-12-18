using System;

namespace NoireLib.Draw3D.Geometry;

// Reorders a mesh for the GPU without changing a single triangle: the triangle order for the post-transform
// vertex cache (Forsyth's linear-speed method), then the vertex order for memory locality.
internal static class MeshOptimizer
{
    private const int CacheSize = 32;
    private const float LastTriangleScore = 0.75f;
    private const float CacheDecayPower = 1.5f;
    private const float ValenceBoostScale = 2f;
    private const float ValenceBoostPower = 0.5f;

    // In place. Triangle winding is kept, only the order of the triangles changes.
    public static void OptimizeVertexCache(uint[] indices, int vertexCount)
    {
        var triCount = indices.Length / 3;
        if (triCount < 2 || vertexCount < 3)
            return;

        // Triangles of each vertex, as one flat list.
        var live = new int[vertexCount];
        for (var i = 0; i < triCount * 3; i++)
        {
            if (indices[i] >= vertexCount)
                return; // malformed: leave the mesh as it is
            live[indices[i]]++;
        }

        var offset = new int[vertexCount + 1];
        for (var v = 0; v < vertexCount; v++)
            offset[v + 1] = offset[v] + live[v];

        var fill = new int[vertexCount];
        var adjacency = new int[triCount * 3];
        for (var t = 0; t < triCount; t++)
        {
            for (var c = 0; c < 3; c++)
            {
                var v = (int)indices[(t * 3) + c];
                adjacency[offset[v] + fill[v]++] = t;
            }
        }

        var cachePos = new int[vertexCount];
        Array.Fill(cachePos, -1);
        var score = new float[vertexCount];
        for (var v = 0; v < vertexCount; v++)
            score[v] = VertexScore(-1, live[v]);

        var triScore = new float[triCount];
        var emitted = new bool[triCount];
        for (var t = 0; t < triCount; t++)
            triScore[t] = score[indices[t * 3]] + score[indices[(t * 3) + 1]] + score[indices[(t * 3) + 2]];

        var output = new uint[triCount * 3];
        var cache = new int[CacheSize + 3];
        var cacheCount = 0;
        var cursor = 0;
        var best = -1;

        for (var done = 0; done < triCount; done++)
        {
            if (best < 0)
            {
                // Nothing near the cache is left: take the next triangle in input order.
                while (cursor < triCount && emitted[cursor])
                    cursor++;
                best = cursor;
            }

            var tri = best;
            emitted[tri] = true;
            for (var c = 0; c < 3; c++)
            {
                var v = (int)indices[(tri * 3) + c];
                output[(done * 3) + c] = (uint)v;

                // The triangle leaves the vertex's live list.
                var start = offset[v];
                for (var k = 0; k < live[v]; k++)
                {
                    if (adjacency[start + k] != tri)
                        continue;

                    adjacency[start + k] = adjacency[start + live[v] - 1];
                    break;
                }

                live[v]--;

                // To the front of the cache.
                var at = -1;
                for (var k = 0; k < cacheCount; k++)
                {
                    if (cache[k] == v)
                    {
                        at = k;
                        break;
                    }
                }

                if (at < 0)
                    at = cacheCount++;
                for (var k = at; k > 0; k--)
                    cache[k] = cache[k - 1];
                cache[0] = v;
            }

            // What fell off the end is out of the cache.
            for (var k = CacheSize; k < cacheCount; k++)
                cachePos[cache[k]] = -1;
            if (cacheCount > CacheSize)
                cacheCount = CacheSize;

            best = -1;
            var bestScore = -1f;
            for (var k = 0; k < cacheCount; k++)
            {
                var v = cache[k];
                cachePos[v] = k;
                var updated = VertexScore(k, live[v]);
                var delta = updated - score[v];
                score[v] = updated;

                var start = offset[v];
                for (var a = 0; a < live[v]; a++)
                {
                    var t = adjacency[start + a];
                    triScore[t] += delta;
                    if (triScore[t] > bestScore)
                    {
                        bestScore = triScore[t];
                        best = t;
                    }
                }
            }

            // The vertices that fell out changed score too.
            for (var k = cacheCount; k < CacheSize + 3; k++)
            {
                if (k >= cache.Length)
                    break;
                var v = cache[k];
                if (v < 0 || v >= vertexCount || cachePos[v] >= 0)
                    continue;

                var updated = VertexScore(-1, live[v]);
                var delta = updated - score[v];
                if (delta == 0f)
                    continue;

                score[v] = updated;
                var start = offset[v];
                for (var a = 0; a < live[v]; a++)
                    triScore[adjacency[start + a]] += delta;
            }
        }

        Array.Copy(output, indices, output.Length);
    }

    // Renumbers the vertices in the order the indices first use them. Unused vertices are dropped.
    public static Vertex3D[] OptimizeVertexFetch(Vertex3D[] vertices, uint[] indices)
    {
        var remap = new int[vertices.Length];
        Array.Fill(remap, -1);
        var next = 0;
        for (var i = 0; i < indices.Length; i++)
        {
            var v = (int)indices[i];
            if (remap[v] < 0)
                remap[v] = next++;
            indices[i] = (uint)remap[v];
        }

        var ordered = new Vertex3D[next];
        for (var v = 0; v < vertices.Length; v++)
        {
            if (remap[v] >= 0)
                ordered[remap[v]] = vertices[v];
        }

        return ordered;
    }

    // Vertex shader runs per triangle through a first-in first-out cache of the given size. Lower is better.
    public static float AverageCacheMissRatio(ReadOnlySpan<uint> indices, int cacheSize = 16)
    {
        if (indices.Length < 3)
            return 0f;

        Span<uint> fifo = stackalloc uint[cacheSize];
        fifo.Fill(uint.MaxValue);
        var head = 0;
        var misses = 0;
        foreach (var index in indices)
        {
            if (fifo.Contains(index))
                continue;

            misses++;
            fifo[head] = index;
            head = (head + 1) % cacheSize;
        }

        return misses / (indices.Length / 3f);
    }

    private static float VertexScore(int cachePosition, int liveTriangles)
    {
        if (liveTriangles <= 0)
            return -1f; // nothing left to draw with it

        var score = 0f;
        if (cachePosition >= 0)
        {
            score = cachePosition < 3
                ? LastTriangleScore
                : MathF.Pow(1f - ((cachePosition - 3) / (float)(CacheSize - 3)), CacheDecayPower);
        }

        return score + (ValenceBoostScale * MathF.Pow(liveTriangles, -ValenceBoostPower));
    }
}
