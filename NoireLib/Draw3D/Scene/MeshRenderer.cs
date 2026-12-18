using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace NoireLib.Draw3D.Scene;

/// <summary>Draws a mesh with a material at its node's world transform, attached via <see cref="SceneNode.SetMesh"/>.</summary>
public sealed class MeshRenderer
{
    private readonly SceneNode node;
    private Mesh mesh;
    private Material material;
    private OcclusionFilter? occlusion;

    /// <summary>The mesh to draw. Referenced, never owned.</summary>
    public Mesh Mesh
    {
        get => mesh;
        set
        {
            var changed = !ReferenceEquals(mesh, value);
            mesh = value;
            if (changed)
                node.OnPickShapeChanged();
        }
    }

    /// <summary>The material to draw with.</summary>
    public Material Material
    {
        get => material;
        set
        {
            var previous = Volatile.Read(ref material);
            if (ReferenceEquals(previous, value))
                return;

            var kind = ShadowCasterRoster.Classify(value);
            if (ShadowCasterRoster.Classify(previous) == kind
                && ReferenceEquals(Interlocked.CompareExchange(ref material, value, previous), previous))
            {
                if (PickShapeChanged(previous, value))
                    node.OnPickShapeChanged();
                return;
            }

            lock (Scene3D.GraphLock)
            {
                previous = Interlocked.Exchange(ref material, value);
                node.OnShadowMaterialChanged(this, kind);
                if (PickShapeChanged(previous, value))
                    node.OnPickShapeChanged();
            }
        }
    }

    /// <summary>Whether opaque draws write the Draw3D depth buffer so other Draw3D meshes occlude against them. Ignored for blended materials.</summary>
    public bool CastsIntoPrivateDepth { get; set; } = true;

    /// <summary>Which game surfaces may hide this renderer, null (the default) for all of them.</summary>
    public OcclusionFilter? Occlusion
    {
        get => occlusion;
        set
        {
            var changed = (occlusion?.ShowsThroughSomething ?? false) != (value?.ShowsThroughSomething ?? false);
            occlusion = value;
            if (changed)
                node.OnPickShapeChanged();
        }
    }

    // Whether the renderer can still be seen while the game world covers it. Such a renderer keeps its group drawing.
    internal bool ShowsThrough => ShowsThroughWorld(material) || (occlusion?.ShowsThroughSomething ?? false);

    private static bool PickShapeChanged(Material previous, Material current)
        => (previous.Domain == MaterialDomain.GroundDecal) != (current.Domain == MaterialDomain.GroundDecal)
           || ShowsThroughWorld(previous) != ShowsThroughWorld(current);

    private static bool ShowsThroughWorld(Material material)
        => material.Depth == DepthMode.Ignore || material.OccludedAlpha > 0f;

    /// <summary>Per-node color multiplier on top of the material color.</summary>
    public Vector4 Tint { get; set; } = new(1f, 1f, 1f, 1f);

    /// <summary>Screen-space silhouette outline color in straight alpha, where alpha 0 (the default) draws no outline.</summary>
    public Vector4 OutlineColor { get; set; }

    /// <summary>Outline thickness in screen pixels (default 4).</summary>
    public float OutlineWidthPixels { get; set; } = 4f;

    /// <summary><see cref="MaterialDomain.GroundDecal"/> only: world cylinders the decal skips, up to 64. <see cref="SceneNode.ExcludeObjects(System.Func{Dalamud.Game.ClientState.Objects.Types.IGameObject, bool}, float)"/> fills this each tick.</summary>
    public IReadOnlyList<ExcludeVolume>? ExcludeVolumes { get; set; }

    /// <summary>The mesh bounds transformed by the node's current world matrix.</summary>
    public BoundingSphere WorldBounds
    {
        get
        {
            lock (Scene3D.GraphLock)
                return Mesh.LocalBounds.Transform(node.ResolveDrawWorld());
        }
    }

    // Render thread. What the scene pass draws the material with, rebuilt when the material reference changes.
    private Material? drawSource;
    private MaterialData drawData;
    private int drawHash;

    // False when a texture the material references is disposed.
    internal bool TryGetDrawData(out MaterialData data, out int hash)
    {
        var source = material;
        if (!ReferenceEquals(source, drawSource))
        {
            drawSource = null;
            if (!MaterialData.TryFrom(source, out drawData))
            {
                data = default;
                hash = 0;
                return false;
            }

            drawSource = source;
            drawHash = drawData.GetHashCode();
            if (drawHash == 0)
                drawHash = 1; // 0 means not computed
        }
        else if (source.Texture is { IsDisposed: true } || source.AuxTexture0 is { IsDisposed: true } || source.AuxTexture1 is { IsDisposed: true })
        {
            drawSource = null;
            data = default;
            hash = 0;
            return false;
        }

        data = drawData;
        hash = drawHash;
        return true;
    }

    /// <summary>The node this renderer is attached to.</summary>
    public SceneNode Node => node;

    internal MeshRenderer(SceneNode node, Mesh mesh, Material material)
    {
        this.node = node;
        this.mesh = mesh;
        this.material = material;
    }
}
