using System;
using System.Numerics;

namespace NoireLib.Draw3D.Geometry;

/// <summary>Colors geometry with an <see cref="IGradient"/>.</summary>
public static class GradientExtensions
{
    /// <summary>Returns the mesh with every vertex colored by the gradient at its position, multiplied over the color it had.</summary>
    /// <typeparam name="T">The gradient type.</typeparam>
    /// <param name="mesh">The mesh data, left untouched.</param>
    /// <param name="gradient">The gradient, evaluated in the mesh's own space.</param>
    /// <returns>A copy of the mesh data with the new vertex colors, sharing the index array.</returns>
    public static MeshData WithGradient<T>(this MeshData mesh, in T gradient) where T : struct, IGradient
    {
        var vertices = new Vertex3D[mesh.Vertices.Length];
        for (var i = 0; i < vertices.Length; i++)
        {
            vertices[i] = mesh.Vertices[i];
            vertices[i].Color *= gradient.ColorAt(vertices[i].Position);
        }

        return new MeshData(vertices, mesh.Indices);
    }
}
