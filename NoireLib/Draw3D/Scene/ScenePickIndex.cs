using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

internal readonly record struct PickCandidate(SceneNode Node, float Entry, float SphereDistance);

// One scene's pick broad phase. Every member runs under Scene3D.GraphLock.
// Nodes that moved or appeared since the build sit in a loose list tested one by one, so a scene that
// animates a few nodes keeps the tree for the rest.
internal sealed class ScenePickIndex
{
    // A build costs a few milliseconds at ten thousand nodes. Hover picks once a frame.
    private const int MinPicksBetweenBuilds = 300;
    private const int MinStaleForRebuild = 32;

    // The unit cube a decal projects through.
    private static readonly BoundingSphere DecalVolume = new(Vector3.Zero, 0.8661f);

    private readonly Scene3D scene;
    private readonly List<SceneNode> loose = new();
    private readonly List<SphereHit> hitScratch = new();
    private SceneNode[] nodes = Array.Empty<SceneNode>();
    private Vector3[] centers = Array.Empty<Vector3>();
    private float[] radii = Array.Empty<float>();
    private SphereBvh? bvh;
    private int count;
    private int removed;
    private int picksSinceBuild;

    public ScenePickIndex(Scene3D scene) => this.scene = scene;

    public void NotifyChanged(SceneNode node)
    {
        if (bvh == null || (ReferenceEquals(node.PickIndex, this) && node.PickLoose))
            return;

        // Nothing picks while the list grows: drop the tree and rebuild on the next pick.
        if (loose.Count > count * 4 + 1024)
        {
            Invalidate();
            return;
        }

        node.PickIndex = this;
        node.PickLoose = true;
        loose.Add(node);
    }

    public void NotifyRemoved()
    {
        if (bvh != null)
            removed++;
    }

    public void Collect(Vector3 origin, Vector3 direction, float maxDistance, List<PickCandidate> output, ref int tested)
    {
        picksSinceBuild++;
        if (bvh == null
            || (picksSinceBuild >= MinPicksBetweenBuilds && removed + loose.Count > Math.Max(MinStaleForRebuild, count / 8)))
            Rebuild();

        hitScratch.Clear();
        bvh!.Query(origin, direction, maxDistance, hitScratch);
        tested += hitScratch.Count;
        foreach (var hit in hitScratch)
        {
            var node = nodes[hit.Index];
            if (node.PickLoose || !Owns(node) || !VisibleInTree(node))
                continue;

            output.Add(new PickCandidate(node, hit.Entry, hit.Distance));
        }

        foreach (var node in loose)
        {
            if (!node.PickLoose || !Owns(node) || !VisibleInTree(node))
                continue;

            tested++;
            if (TryGetBounds(node, out var bounds)
                && SphereBvh.TryEnter(origin, direction, bounds.Center, bounds.Radius, out var entry, out var t)
                && entry <= maxDistance)
                output.Add(new PickCandidate(node, entry, t));
        }
    }

    internal static bool TryGetBounds(SceneNode node, out BoundingSphere bounds)
    {
        bounds = default;
        var renderer = node.Renderer;
        if (renderer == null || renderer.Mesh.IsDisposed)
            return false;

        var world = node.ResolveDrawWorld();
        bounds = renderer.Material.Domain == MaterialDomain.GroundDecal
            ? DecalVolume.Transform(world)
            : renderer.Mesh.LocalBounds.Transform(world);
        return true;
    }

    internal static bool VisibleInTree(SceneNode node)
    {
        for (var walk = node; walk != null; walk = walk.Parent)
        {
            if (!walk.Visible)
                return false;
        }

        return true;
    }

    private bool Owns(SceneNode node)
        => ReferenceEquals(node.PickIndex, this) && !node.Destroyed && ReferenceEquals(node.SceneRef, scene);

    private void Invalidate()
    {
        bvh = null;
        loose.Clear();
        Array.Clear(nodes, 0, count);
        count = 0;
        removed = 0;
    }

    private void Rebuild()
    {
        Array.Clear(nodes, 0, count);
        count = 0;
        loose.Clear();
        removed = 0;
        picksSinceBuild = 0;

        foreach (var root in scene.Roots)
            Add(root);

        bvh = SphereBvh.Build(centers, radii, count);
    }

    private void Add(SceneNode node)
    {
        node.PickIndex = this;
        node.PickLoose = false;

        if (TryGetBounds(node, out var bounds))
        {
            if (count == nodes.Length)
            {
                var capacity = Math.Max(64, count * 2);
                Array.Resize(ref nodes, capacity);
                Array.Resize(ref centers, capacity);
                Array.Resize(ref radii, capacity);
            }

            nodes[count] = node;
            centers[count] = bounds.Center;
            radii[count] = bounds.Radius;
            count++;
        }

        foreach (var child in node.Children)
            Add(child);
    }
}
