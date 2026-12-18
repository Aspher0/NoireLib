using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Core;

internal enum ShadowCasterKind : byte
{
    None,
    Always,
    Ordinary,
    GameAsset,
}

internal sealed class ShadowCasterRoster
{
    internal readonly record struct Candidate(SceneNode Node, Mesh Mesh, Matrix4x4 World, bool QueueNative);

    private readonly HashSet<SceneNode>?[] byKind = new HashSet<SceneNode>?[3];

    internal void Add(SceneNode node, ShadowCasterKind kind)
        => (byKind[(int)kind - 1] ??= new()).Add(node);

    internal void Remove(SceneNode node, ShadowCasterKind kind)
        => byKind[(int)kind - 1]?.Remove(node);

    internal static ShadowCasterKind Classify(Material material)
    {
        if (material.Domain == MaterialDomain.GroundDecal || material.CastShadows == false)
            return ShadowCasterKind.None;
        if (material.CastShadows == true)
            return ShadowCasterKind.Always;
        if (material.Blend != BlendMode.Opaque || material.LightingSource == LightingSource.Own
            || !ScenePass.HasGameEncoding(material.Domain, material.LightingSource, material.CustomPipeline))
            return ShadowCasterKind.None;
        if (material.LightingSource.HasValue)
            return ShadowCasterKind.Always;

        return material.CustomPipeline == GameMaterialPipeline.Name ? ShadowCasterKind.GameAsset : ShadowCasterKind.Ordinary;
    }

    // The camera cannot reject a caster whose shadow can reach a visible receiver.
    internal static int Collect(IReadOnlyList<Scene3D> scenes, LightingSource ordinary, LightingSource assets, List<Candidate> into, long pendingPresent = 0, bool firstOnly = false)
    {
        into.Clear();
        var considered = 0;
        for (var i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            if (scene.IsDisposed || !scene.Visible || scene.ShadowCasters is not { } roster)
                continue;

            for (var group = 0; group < roster.byKind.Length; group++)
            {
                var kind = (ShadowCasterKind)(group + 1);
                if ((kind == ShadowCasterKind.Ordinary && ordinary == LightingSource.Own)
                    || (kind == ShadowCasterKind.GameAsset && assets == LightingSource.Own)
                    || roster.byKind[group] is not { } members)
                    continue;

                foreach (var node in members)
                {
                    considered++;
                    if (!ReferenceEquals(node.Scene, scene) || !VisiblePath(node)
                        || node.Renderer is not { Mesh: { IsDisposed: false, IndexCount: > 0 } mesh } renderer)
                        continue;

                    var material = renderer.Material;
                    if (Classify(material) != kind || !MaterialData.TryFrom(material, out _))
                        continue;

                    var nativeQueued = pendingPresent > 0 && node.ManualShadowPresent == pendingPresent;
                    into.Add(new Candidate(node, mesh, node.PredictDrawWorld(), QueueNative: !nativeQueued));
                    if (firstOnly)
                        return considered;
                }
            }
        }

        return considered;
    }

    internal static void NoteCasterTrees(List<Candidate> casters, HashSet<SceneNode> roots, long present)
    {
        foreach (var caster in casters)
        {
            var root = caster.Node;
            while (root.Parent is { } parent)
                root = parent;

            if (roots.Add(root))
                NoteFramePoses(root, present);
        }
    }

    internal static void NoteFramePoses(SceneNode node, long present)
    {
        if (!node.Visible || node.IsDestroyed)
            return;

        if (node.Renderer?.Mesh is { IsDisposed: false } && !node.HasFramePose(present))
            node.NoteFramePose(node.PredictDrawWorld(), present);

        foreach (var child in node.Children)
            NoteFramePoses(child, present);
    }

    private static bool VisiblePath(SceneNode node)
    {
        for (var walk = node; walk != null; walk = walk.Parent)
        {
            if (!walk.Visible || walk.IsDestroyed)
                return false;
        }

        return true;
    }
}
