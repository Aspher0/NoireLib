using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Scene;
using System;
using System.Collections.Generic;

namespace NoireLib.Draw3D.Assets;

/// <summary>An imported model: a detached node subtree plus the meshes and textures it owns. The scene never releases them.</summary>
public sealed class Model3D : IDisposable
{
    private readonly List<Mesh> meshes;
    private readonly List<GpuTexture> textures;
    private readonly List<SceneNode> copies = new();
    private bool disposed;

    /// <summary>The root node of the imported hierarchy (detached until attached to a scene).</summary>
    public SceneNode Root { get; }

    /// <summary>The meshes this import created (owned by the model).</summary>
    public IReadOnlyList<Mesh> Meshes => meshes;

    /// <summary>The textures this import created (owned by the model).</summary>
    public IReadOnlyList<GpuTexture> Textures => textures;

    internal Model3D(SceneNode root, List<Mesh> meshes, List<GpuTexture> textures)
    {
        Root = root;
        this.meshes = meshes;
        this.textures = textures;
    }

    /// <summary>Attaches the model's root to a scene.</summary>
    /// <param name="scene">The target scene.</param>
    public void AttachTo(Scene3D scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ThrowIfDisposed();
        scene.AdoptRoot(Root);
    }

    /// <summary>Attaches the model's root under an existing node.</summary>
    /// <param name="parent">The new parent node.</param>
    public void AttachTo(SceneNode parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ThrowIfDisposed();
        Root.SetParent(parent);
    }

    /// <summary>
    /// Adds another copy of the model to a scene, drawing the same meshes and textures as <see cref="Root"/>.
    /// Copies batch with each other and are destroyed with the model.
    /// </summary>
    /// <param name="scene">The target scene.</param>
    /// <param name="position">Local position for the copy's root.</param>
    /// <param name="name">Optional name override for the copy's root.</param>
    /// <returns>The copy's root node.</returns>
    public SceneNode Instantiate(Scene3D scene, System.Numerics.Vector3 position = default, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var copy = CreateCopy(position, name);
        scene.AdoptRoot(copy);
        return copy;
    }

    /// <summary>Adds another copy of the model under a node, drawing the same meshes and textures as <see cref="Root"/>.</summary>
    /// <param name="parent">The parent node.</param>
    /// <param name="position">Local position for the copy's root.</param>
    /// <param name="name">Optional name override for the copy's root.</param>
    /// <returns>The copy's root node.</returns>
    public SceneNode Instantiate(SceneNode parent, System.Numerics.Vector3 position = default, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var copy = CreateCopy(position, name);
        copy.SetParent(parent);
        return copy;
    }

    private SceneNode CreateCopy(System.Numerics.Vector3 position, string? name)
    {
        ThrowIfDisposed();

        SceneNode copy;
        lock (Scene3D.GraphLock)
        {
            copy = Root.CloneSubtreeDetached();
            copies.RemoveAll(static c => c.IsDestroyed);
            copies.Add(copy);
        }

        copy.LocalPosition = position;
        if (name != null)
            copy.Name = name;
        return copy;
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
            throw new ObjectDisposedException(nameof(Model3D));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Root.Destroy();

        SceneNode[] owned;
        lock (Scene3D.GraphLock)
        {
            owned = copies.ToArray();
            copies.Clear();
        }

        foreach (var copy in owned)
            copy.Destroy();

        foreach (var mesh in meshes)
            mesh.Dispose();
        meshes.Clear();
        foreach (var texture in textures)
            texture.Dispose();
        textures.Clear();
    }
}
