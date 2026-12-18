using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Scene;
using System.Collections.Generic;

namespace NoireDraw3DDemoPlugin.Models;

internal sealed class SpawnedModel
{
    // Every part's meshes, flattened in spawn order and index-aligned with Nodes.
    public required GameModelMesh[] Meshes { get; init; }

    // A scene places several models, a model file one.
    public required int PartCount { get; init; }

    // Keyed by material path, owned here and disposed with the model.
    public required Dictionary<string, GameMaterial> Materials { get; init; }

    public required string Path { get; init; }

    // What the object list calls it: the item's name, or the file's.
    public required string Label { get; init; }

    public required GameAssetLook Look { get; set; }

    // The look and pipeline state the materials were last built for.
    public GameAssetLook? AppliedLook { get; set; }

    public bool AppliedPipelineReady { get; set; }

    public bool Joined { get; private set; } = true;

    public required int Slot { get; init; }

    // The sgb's default stain, 0 when it states none.
    public required ushort DefaultStain { get; init; }

    // Parts read from a level file already stand at world positions.
    public required bool AtLevelPosition { get; init; }

    public List<SceneNode> Nodes { get; } = [];

    // Position and gizmo moves target this node.
    public SceneNode? Root { get; set; }

    // Joined: the meshes answer as Root, its Interactable and hover included. Otherwise each mesh answers for itself.
    public void SetJoined(bool joined)
    {
        Joined = joined;
        foreach (var node in Nodes)
        {
            if (node.IsDestroyed)
                continue;

            if (joined)
                node.Interactable = false;
            else
                node.MakeSelectable();
        }
    }

    // Keeps the materials.
    public void DestroyNodes()
    {
        if (Root is { IsDestroyed: false })
            Root.Destroy();

        foreach (var node in Nodes)
        {
            if (!node.IsDestroyed)
                node.Destroy();
        }

        Nodes.Clear();
        Root = null;
    }

    public void Dispose()
    {
        DestroyNodes();

        foreach (var material in Materials.Values)
            material.Dispose();

        Materials.Clear();
    }
}
