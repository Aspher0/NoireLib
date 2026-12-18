using NoireLib.Draw3D.Geometry;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

public sealed partial class SceneNode
{
    private bool groupBoundsValid;
    private bool groupBoundsEmpty;
    private bool groupShowsThrough;
    private Vector3 groupLocalMin;
    private Vector3 groupLocalMax;

    /// <summary>
    /// Whether this node and its descendants are culled as one object, by the view frustum and, with
    /// <see cref="Draw3DPerformance.OcclusionCulling"/>, by the game world in front of them. Imported models set it on their root.
    /// </summary>
    public bool CullAsGroup { get; set; }

    /// <summary>Appends the renderers of this node and of every descendant, in hierarchy order.</summary>
    /// <param name="into">The list to append to.</param>
    public void GetRenderers(System.Collections.Generic.List<MeshRenderer> into)
    {
        System.ArgumentNullException.ThrowIfNull(into);
        lock (Scene3D.GraphLock)
            AppendRenderers(into);
    }

    private void AppendRenderers(System.Collections.Generic.List<MeshRenderer> into)
    {
        if (Renderer is { } renderer)
            into.Add(renderer);

        foreach (var child in Children)
            child.AppendRenderers(into);
    }

    /// <summary>The sphere bounding this node's mesh and every descendant's, in world space.</summary>
    /// <param name="bounds">The bounding sphere.</param>
    /// <returns>False when no mesh is attached anywhere under the node.</returns>
    public bool TryGetWorldBounds(out BoundingSphere bounds)
    {
        lock (Scene3D.GraphLock)
            return TryGetGroupBounds(out bounds, out _);
    }

    // Valid after TryGetGroupBounds. A group with a mesh that shows through the world is never hidden by it.
    internal bool GroupShowsThroughWorld => groupShowsThrough;

    /// <summary>Chooses which game surfaces may hide this node's mesh and every descendant's. Fluent.</summary>
    /// <param name="filter">The filter, or null for every surface.</param>
    /// <returns>This node.</returns>
    public SceneNode SetOcclusion(OcclusionFilter? filter)
    {
        lock (Scene3D.GraphLock)
            ApplyOcclusion(filter);
        return this;
    }

    private void ApplyOcclusion(OcclusionFilter? filter)
    {
        if (Renderer is { } renderer)
            renderer.Occlusion = filter;

        foreach (var child in Children)
            child.ApplyOcclusion(filter);
    }

    // Caller holds GraphLock. The box bounds every descendant mesh, in this node's local space.
    // boxWorld maps the unit cube centered on the origin onto it.
    internal bool TryGetGroupBounds(out BoundingSphere worldSphere, out Matrix4x4 boxWorld)
    {
        worldSphere = default;
        boxWorld = default;

        var world = ResolveWorld();
        if (!groupBoundsValid)
        {
            groupBoundsValid = true;
            groupShowsThrough = false;
            groupLocalMin = new Vector3(float.MaxValue);
            groupLocalMax = new Vector3(float.MinValue);
            groupBoundsEmpty = !Matrix4x4.Invert(world, out var toLocal) || !GrowGroupBounds(this, in toLocal);
        }

        if (groupBoundsEmpty)
            return false;

        var center = (groupLocalMin + groupLocalMax) * 0.5f;
        var extent = Vector3.Max(groupLocalMax - groupLocalMin, new Vector3(1e-4f));
        worldSphere = new BoundingSphere(center, extent.Length() * 0.5f).Transform(world);
        boxWorld = Matrix4x4.CreateScale(extent) * Matrix4x4.CreateTranslation(center) * world;
        return true;
    }

    private bool GrowGroupBounds(SceneNode node, in Matrix4x4 toLocal)
    {
        var any = false;
        if (node.Renderer is { } renderer && !renderer.Mesh.IsDisposed)
        {
            groupShowsThrough |= renderer.ShowsThrough;
            // The mesh's own box, corner by corner: a sphere around it would pad the group's box.
            var toGroup = node.ResolveDrawWorld() * toLocal;
            var min = renderer.Mesh.LocalMin;
            var max = renderer.Mesh.LocalMax;
            if (float.IsFinite(toGroup.M41 + toGroup.M42 + toGroup.M43 + min.X + min.Y + min.Z + max.X + max.Y + max.Z))
            {
                for (var corner = 0; corner < 8; corner++)
                {
                    var p = Vector3.Transform(
                        new Vector3((corner & 1) != 0 ? max.X : min.X, (corner & 2) != 0 ? max.Y : min.Y, (corner & 4) != 0 ? max.Z : min.Z),
                        toGroup);
                    groupLocalMin = Vector3.Min(groupLocalMin, p);
                    groupLocalMax = Vector3.Max(groupLocalMax, p);
                }

                any = true;
            }
        }

        foreach (var child in node.Children)
            any |= GrowGroupBounds(child, in toLocal);

        return any;
    }

    // Caller holds GraphLock. A change inside a subtree moves the bounds of every group above it.
    internal void InvalidateGroupBounds(bool includeSelf)
    {
        for (var walk = includeSelf ? this : parent; walk != null; walk = walk.parent)
            walk.groupBoundsValid = false;
    }
}
