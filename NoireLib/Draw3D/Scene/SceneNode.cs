using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

/// <summary>A node in the retained scene graph: a local transform, children, visibility and an optional renderer. Mutation is thread-safe.</summary>
public sealed partial class SceneNode
{
    private Vector3 localPosition = Vector3.Zero;
    private Quaternion localRotation = Quaternion.Identity;
    private Vector3 localScale = Vector3.One;
    private Matrix4x4 worldMatrix = Matrix4x4.Identity;
    private bool worldDirty = true;
    private SceneNode? parent;
    internal readonly List<SceneNode> Children = new();
    internal Scene3D? SceneRef;
    internal bool Destroyed;

    // The pick index this node is registered in, and whether it changed since that index was built.
    internal ScenePickIndex? PickIndex;
    internal bool PickLoose;

    // Null for a shared mesh.
    private Mesh? ownedMesh;
    private ShadowCasterKind shadowCasterKind;

    /// <summary>Optional debug/lookup name.</summary>
    public string? Name { get; set; }

    /// <summary>The parent node, null for scene roots and detached subtrees.</summary>
    public SceneNode? Parent => parent;

    /// <summary>The scene this node currently belongs to, null while detached.</summary>
    public Scene3D? Scene => SceneRef;

    /// <summary>True once this node has been destroyed. A destroyed node must not be reused.</summary>
    public bool IsDestroyed => Destroyed;

    /// <summary>Draw layer ordering ground decals and draws within a bucket, higher layers drawing later.</summary>
    public int Layer { get; set; }

    /// <summary>Whether this node and its whole subtree render.</summary>
    public bool Visible { get; set; } = true;

    // The scene pass skips the node that frame. Visible = false would also remove it from picking.
    internal long GameLitFrameId;

    // The present the node was queued into the game's G-buffer at, for LightingSource.GameGBuffer.
    internal long GBufferPresent = -1;

    internal long ManualShadowPresent;

    // The poses the last two presents queued into the game's frames (shadow casters, G-buffer, occlusion), with the
    // present each was queued at. A frame the game drew from one draws this pass's meshes at the same pose.
    private Matrix4x4 framePose;
    private Matrix4x4 earlierFramePose;
    private long framePosePresent = -1;
    private long earlierFramePosePresent = -1;

    internal void NoteFramePose(in Matrix4x4 world, long present)
    {
        if (present == framePosePresent)
        {
            framePose = world;
            return;
        }

        earlierFramePose = framePose;
        earlierFramePosePresent = framePosePresent;
        framePose = world;
        framePosePresent = present;
    }

    internal bool HasFramePose(long present) => present >= 0 && present == framePosePresent;

    internal bool TryGetFramePose(long present, out Matrix4x4 world)
    {
        if (present >= 0 && present == framePosePresent)
        {
            world = framePose;
            return true;
        }

        if (present >= 0 && present == earlierFramePosePresent)
        {
            world = earlierFramePose;
            return true;
        }

        world = default;
        return false;
    }

    /// <summary>The node's renderer, when one was attached via <see cref="SetMesh"/>.</summary>
    public MeshRenderer? Renderer { get; private set; }

    /// <summary>Local position relative to the parent.</summary>
    public Vector3 LocalPosition
    {
        get => localPosition;
        set
        {
            lock (Scene3D.GraphLock)
            {
                localPosition = value;
                InvalidateGroupBounds(includeSelf: false);
                MarkDirty();
            }
        }
    }

    /// <summary>Local rotation relative to the parent.</summary>
    public Quaternion LocalRotation
    {
        get => localRotation;
        set
        {
            lock (Scene3D.GraphLock)
            {
                localRotation = value;
                InvalidateGroupBounds(includeSelf: false);
                MarkDirty();
            }
        }
    }

    /// <summary>Local scale relative to the parent.</summary>
    public Vector3 LocalScale
    {
        get => localScale;
        set
        {
            lock (Scene3D.GraphLock)
            {
                localScale = value;
                InvalidateGroupBounds(includeSelf: false);
                MarkDirty();
            }
        }
    }

    /// <summary>The resolved local-to-world matrix.</summary>
    public Matrix4x4 WorldMatrix
    {
        get
        {
            lock (Scene3D.GraphLock)
                return ResolveWorld();
        }
    }

    internal SceneNode(Scene3D? scene, string? name)
    {
        SceneRef = scene;
        Name = name;
    }

    /// <summary>Creates a child node.</summary>
    /// <param name="name">Optional debug/lookup name.</param>
    /// <returns>The new child.</returns>
    public SceneNode CreateChild(string? name = null)
    {
        lock (Scene3D.GraphLock)
        {
            ThrowIfDestroyed();
            var child = new SceneNode(SceneRef, name) { parent = this };
            Children.Add(child);
            SceneRef?.OnNodeAdded();
            return child;
        }
    }

    /// <summary>Attaches or replaces a renderer drawing a shared mesh, disposing any mesh the node previously owned.</summary>
    /// <param name="mesh">The mesh to draw. Referenced, never owned.</param>
    /// <param name="material">The material to draw with.</param>
    /// <returns>The attached renderer.</returns>
    public MeshRenderer SetMesh(Mesh mesh, Material material)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(material);

        lock (Scene3D.GraphLock)
        {
            ThrowIfDestroyed();
            DisposeOwnedMeshNoLock();
            Renderer = new MeshRenderer(this, mesh, material);
            SetShadowCasterKind(ShadowCasterRoster.Classify(material));
            InvalidateGroupBounds(includeSelf: true);
            SceneRef?.PickIndex?.NotifyChanged(this);
            return Renderer;
        }
    }

    /// <summary>Attaches or replaces a renderer drawing a mesh the node builds from the data and disposes when replaced, cleared or destroyed.</summary>
    /// <param name="data">CPU mesh data (see <see cref="MeshBuilder"/>).</param>
    /// <param name="material">The material to draw with.</param>
    /// <param name="keepCpuData">Retain the CPU arrays on the mesh for exact triangle picking.</param>
    /// <returns>The attached renderer.</returns>
    public MeshRenderer SetMesh(MeshData data, Material material, bool keepCpuData = false)
    {
        ArgumentNullException.ThrowIfNull(material);
        var mesh = new Mesh(data, keepCpuData, Name);
        return SetMeshOwnedInternal(mesh, material);
    }

    // The caller must not dispose or share the mesh.
    internal MeshRenderer SetMeshOwnedInternal(Mesh mesh, Material material)
    {
        lock (Scene3D.GraphLock)
        {
            ThrowIfDestroyed();
            DisposeOwnedMeshNoLock();
            ownedMesh = mesh;
            Renderer = new MeshRenderer(this, mesh, material);
            SetShadowCasterKind(ShadowCasterRoster.Classify(material));
            InvalidateGroupBounds(includeSelf: true);
            SceneRef?.PickIndex?.NotifyChanged(this);
            return Renderer;
        }
    }

    internal void OnShadowMaterialChanged(MeshRenderer renderer, ShadowCasterKind kind)
    {
        if (ReferenceEquals(Renderer, renderer))
            SetShadowCasterKind(kind);
    }

    private void SetShadowCasterKind(ShadowCasterKind kind)
    {
        if (shadowCasterKind == kind)
            return;

        SceneRef?.RemoveShadowCaster(this, shadowCasterKind);
        shadowCasterKind = kind;
        SceneRef?.AddShadowCaster(this, kind);
    }

    // The bounds the pick index holds for this node no longer match.
    internal void OnPickShapeChanged()
    {
        lock (Scene3D.GraphLock)
        {
            InvalidateGroupBounds(includeSelf: true);
            MarkDirty();
            SceneRef?.PickIndex?.NotifyChanged(this);
        }
    }

    /// <summary>Removes the node's renderer, disposing an owned mesh but not a shared one.</summary>
    public void ClearMesh()
    {
        lock (Scene3D.GraphLock)
        {
            DisposeOwnedMeshNoLock();
            Renderer = null;
            SetShadowCasterKind(ShadowCasterKind.None);
            InvalidateGroupBounds(includeSelf: true);
        }
    }

    // Caller holds GraphLock.
    private void DisposeOwnedMeshNoLock()
    {
        var owned = ownedMesh;
        ownedMesh = null;
        owned?.Dispose();
    }

    /// <summary>Reparents the node, or makes it a root of its scene when <paramref name="newParent"/> is null.</summary>
    /// <param name="newParent">The new parent, or null.</param>
    /// <exception cref="InvalidOperationException">The reparent would create a cycle.</exception>
    public void SetParent(SceneNode? newParent)
    {
        lock (Scene3D.GraphLock)
        {
            ThrowIfDestroyed();
            for (var walk = newParent; walk != null; walk = walk.parent)
            {
                if (ReferenceEquals(walk, this))
                    throw new InvalidOperationException("Draw3D: reparenting would create a cycle.");
            }

            InvalidateGroupBounds(includeSelf: false);
            DetachFromParentNoLock();
            parent = newParent;
            newParent?.InvalidateGroupBounds(includeSelf: true);
            if (newParent != null)
            {
                newParent.Children.Add(this);
                SetSceneRecursive(newParent.SceneRef);
            }
            else
            {
                SceneRef?.Roots.Add(this);
            }

            MarkDirty();
        }
    }

    /// <summary>Removes this node and its whole subtree from the scene, leaving shared meshes untouched.</summary>
    public void Destroy()
    {
        lock (Scene3D.GraphLock)
        {
            if (Destroyed)
                return;

            InvalidateGroupBounds(includeSelf: false);
            DetachFromParentNoLock();
            DestroyRecursiveNoLock();
        }
    }

    // Caller holds GraphLock. A detached copy of this subtree drawing the same meshes and materials.
    internal SceneNode CloneSubtreeDetached()
    {
        var clone = new SceneNode(null, Name)
        {
            localPosition = localPosition,
            localRotation = localRotation,
            localScale = localScale,
            Layer = Layer,
            Visible = Visible,
            CullAsGroup = CullAsGroup,
        };

        if (Renderer is { } renderer)
        {
            clone.Renderer = new MeshRenderer(clone, renderer.Mesh, renderer.Material)
            {
                CastsIntoPrivateDepth = renderer.CastsIntoPrivateDepth,
                Tint = renderer.Tint,
            };
            clone.SetShadowCasterKind(ShadowCasterRoster.Classify(renderer.Material));
        }

        foreach (var child in Children)
        {
            var copy = child.CloneSubtreeDetached();
            copy.parent = clone;
            clone.Children.Add(copy);
        }

        return clone;
    }

    internal void DestroyRecursiveNoLock()
    {
        Destroyed = true;
        DisposeOwnedMeshNoLock();
        Renderer = null;
        SetShadowCasterKind(ShadowCasterKind.None);
        ReleaseInteraction();
        ReleaseExclusions();
        ReleaseDecalShape();
        ReleaseDecalVolume();
        ReleaseText();
        SceneRef?.OnNodeRemoved();
        SceneRef = null;
        foreach (var child in Children)
            child.DestroyRecursiveNoLock();
        Children.Clear();
    }

    internal void SetSceneRecursive(Scene3D? scene)
    {
        if (!ReferenceEquals(SceneRef, scene))
        {
            SceneRef?.RemoveShadowCaster(this, shadowCasterKind);
            SceneRef?.OnNodeRemoved();
            scene?.OnNodeAdded();
            SceneRef = scene;
            scene?.AddShadowCaster(this, shadowCasterKind);
            scene?.PickIndex?.NotifyChanged(this);
        }

        foreach (var child in Children)
            child.SetSceneRecursive(scene);
    }

    internal void DetachFromParentNoLock()
    {
        if (parent != null)
        {
            parent.Children.Remove(this);
            parent = null;
        }
        else
        {
            SceneRef?.Roots.Remove(this);
        }
    }

    internal Matrix4x4 ResolveWorld()
    {
        if (!worldDirty)
            return worldMatrix;

        var local = Matrix4x4.CreateScale(localScale)
                    * Matrix4x4.CreateFromQuaternion(localRotation)
                    * Matrix4x4.CreateTranslation(localPosition);
        var world = ConstrainedWorld(parent != null ? local * parent.ResolveWorld() : local);

        worldMatrix = world;
        worldDirty = false;
        return worldMatrix;
    }

    // The matrix the meshes draw, pick and bound with. A text's size and its turn to the camera live here, not in the
    // pose, so the gizmo and the transform fields never see them.
    internal Matrix4x4 ResolveDrawWorld()
    {
        if (parent is { } owner && owner.TextPages.Contains(this))
            return owner.ResolveDrawWorld();

        var world = ResolveWorld();
        if (FacingActive)
            return Matrix4x4.CreateScale(FacingScale) * Matrix4x4.CreateFromQuaternion(FacingRotation) * Matrix4x4.CreateTranslation(world.Translation);

        return FacingScale == 1f ? world : Matrix4x4.CreateScale(FacingScale) * world;
    }

    // Re-oriented onto their plane. The shader needs no surface-mode branching.
    private Matrix4x4 ConstrainedWorld(Matrix4x4 world)
        => Renderer?.Material is { Domain: MaterialDomain.GroundDecal } decalMat && decalMat.Surface != DecalSurface.Both
            ? ConstrainDecalWorld(in world, decalMat.Surface)
            : world;

    // Local Y stays the projection sweep in both modes.
    private static Matrix4x4 ConstrainDecalWorld(in Matrix4x4 world, DecalSurface surface)
    {
        // Rows are local X/Y/Z in world. Length is per-axis scale.
        var xAxis = new Vector3(world.M11, world.M12, world.M13);
        var yAxis = new Vector3(world.M21, world.M22, world.M23);
        var zAxis = new Vector3(world.M31, world.M32, world.M33);
        float sx = xAxis.Length(), sy = yAxis.Length(), sz = zAxis.Length();

        // Heading from local Z, falling back to local X when Z is vertical.
        float yaw;
        var hz = new Vector2(zAxis.X, zAxis.Z);
        if (hz.LengthSquared() > 1e-8f)
            yaw = MathF.Atan2(hz.X, hz.Y);
        else
        {
            var hx = new Vector2(xAxis.X, xAxis.Z);
            yaw = hx.LengthSquared() > 1e-8f ? MathF.Atan2(hx.X, hx.Y) - MathF.PI / 2f : 0f;
        }

        var (sin, cos) = MathF.SinCos(yaw);
        var tangent = new Vector3(cos, 0f, -sin);
        var facing = new Vector3(sin, 0f, cos);
        var up = new Vector3(0f, 1f, 0f);

        Vector3 nx, ny, nz;
        if (surface == DecalSurface.Wall)
        {
            // -facing keeps det +1. A reflection breaks Matrix4x4.Decompose, which the gizmo uses.
            nx = tangent * sx;  // footprint width
            ny = -facing * sy;  // sweep through the wall
            nz = up * sz;       // footprint height
        }
        else // Ground
        {
            nx = tangent * sx; // footprint width
            ny = up * sy;      // sweep straight down
            nz = facing * sz;  // footprint depth
        }

        return new Matrix4x4(
            nx.X, nx.Y, nx.Z, 0f,
            ny.X, ny.Y, ny.Z, 0f,
            nz.X, nz.Y, nz.Z, 0f,
            world.M41, world.M42, world.M43, 1f);
    }

    internal void MarkDirty()
    {
        if (worldDirty)
            return;

        worldDirty = true;
        SceneRef?.PickIndex?.NotifyChanged(this);
        foreach (var child in Children)
            child.MarkDirty();
    }

    private void ThrowIfDestroyed()
    {
        if (Destroyed)
            throw new InvalidOperationException("Draw3D: this SceneNode has been destroyed.");
    }
}
