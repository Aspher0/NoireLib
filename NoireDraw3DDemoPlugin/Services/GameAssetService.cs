using NoireDraw3DDemoPlugin.Helpers;
using NoireDraw3DDemoPlugin.Models;
using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Services;

// Loads models from the game archives into a demo scene, one object per model, each with its own look.
internal sealed class GameAssetService : IDisposable
{
    public enum Shading
    {
        // Opaque and lit, the dye confined to the color map's dyeable alpha, like the game.
        Game,

        // Base color texture untouched.
        Lit,

        // Diffuse constant multiplied over every pixel.
        LitDiffuse,

        // The texture's own colors.
        Unlit,

        // Diffuse constant over every pixel.
        UnlitDiffuse,
    }

    private const float SlotSpacing = 1.5f;

    private readonly List<SpawnedModel> models = [];

    public IReadOnlyList<SpawnedModel> Models => models;

    private int nextSlot;

    private Dictionary<string, GameMaterial> pendingMaterials = new(StringComparer.Ordinal);

    public string ModelPath { get; set; } = "bgcommon/hou/indoor/general/0001/bgparts/fun_b0_m0001.mdl";

    // The item name the next spawn is listed under, empty for the file's own name.
    public string ModelLabel { get; set; } = string.Empty;

    // Empty loads every layer.
    public string LayerFilter { get; set; } = string.Empty;
    public int Lod { get; set; }
    public int Variant { get; set; } = 1;
    public bool ImportVertexColors { get; set; }
    public bool KeepCpuData { get; set; } = true;

    // The next spawn's starting values. Each spawned model then keeps its own.
    public GameAssetLook Look { get; set; } = new();
    public bool UnjoinMeshes { get; set; }
    public float Distance { get; set; } = 4f;

    public string Status { get; set; } = string.Empty;
    public bool Failed { get; private set; }
    public bool Loading { get; private set; }
    private GameScenePart[]? loaded;

    // Set off the draw thread.
    private ushort pendingStain;

    private bool pendingAtLevelPosition;
    private DemoScene? pendingTarget;
    private string pendingLabel = string.Empty;
    private string loadedFrom = string.Empty;
    private SpawnedModel? spawned;

    public void Update()
    {
        Prune();
        ConsumeLoaded();
        RefreshMaterialsIfChanged();
    }

    // The model a spawn finished since the last call, once.
    public SpawnedModel? TakeSpawned()
    {
        var model = spawned;
        spawned = null;
        return model;
    }

    // The model a node belongs to: its root, or any node under it.
    public SpawnedModel? FindModel(SceneNode? node)
    {
        for (var current = node; current != null; current = current.Parent)
        {
            foreach (var model in models)
            {
                if (ReferenceEquals(model.Root, current))
                    return model;
            }
        }

        return null;
    }

    public void BeginLoad(DemoScene target)
    {
        Loading = true;
        Failed = false;
        Status = string.Empty;
        pendingTarget = target;
        pendingLabel = ModelLabel.Length > 0 ? ModelLabel : Path.GetFileNameWithoutExtension(ModelPath);

        var requestedPath = ModelPath;
        var requestedLod = Lod;
        var requestedVariant = Variant;
        var colors = ImportVertexColors;
        var withMaterials = Look.UseGameMaterials;
        var requestedLayers = LayerFilter.Trim();

        _ = LoadAsync(requestedPath, requestedLayers, requestedLod, requestedVariant, colors, withMaterials);
    }

    private async System.Threading.Tasks.Task LoadAsync(
        string modelPath, string layerFragment, int requestedLod, int requestedVariant, bool colors, bool withMaterials)
    {
        try
        {
            GameScenePart[] parts;
            ushort defaultStain;
            var isLevel = modelPath.EndsWith(".lgb", StringComparison.OrdinalIgnoreCase);
            if (isLevel)
            {
                Func<LayerGroupLayer, bool>? filter = layerFragment.Length == 0
                    ? null
                    : layer => layer.Name.Contains(layerFragment, StringComparison.OrdinalIgnoreCase);
                parts = await GameSceneLoader.LoadAsync(modelPath, filter, requestedLod, colors).ConfigureAwait(false);
                defaultStain = 0;
            }
            else if (modelPath.EndsWith(".sgb", StringComparison.OrdinalIgnoreCase))
            {
                parts = await GameSceneLoader.LoadAsync(modelPath, requestedLod, colors).ConfigureAwait(false);
                defaultStain = StainHelper.DefaultStainForScene(modelPath) ?? 0;
            }
            else
            {
                var meshes = await GameModelLoader.LoadAsync(modelPath, requestedLod, colors).ConfigureAwait(false);
                parts = meshes.Length == 0
                    ? []
                    : [new GameScenePart(meshes, modelPath, Vector3.Zero, Quaternion.Identity, Vector3.One)];
                defaultStain = StainHelper.DefaultStainForModel(modelPath) ?? 0;
            }

            if (parts.Length == 0)
            {
                Failed = true;
                Status = $"Nothing decoded from '{modelPath}'. The path may not exist, or it has no geometry at level {requestedLod}.";
                return;
            }

            var resolvedMaterials = new Dictionary<string, GameMaterial>(StringComparer.Ordinal);
            if (withMaterials)
            {
                var resolvedModels = new HashSet<string>(StringComparer.Ordinal);
                foreach (var part in parts)
                {
                    if (!resolvedModels.Add(part.ModelPath))
                        continue;

                    var paths = new List<string>(part.Meshes.Length);
                    foreach (var mesh in part.Meshes)
                        paths.Add(mesh.MaterialPath);

                    var resolved = await GameMaterialLoader.LoadForModelAsync(part.ModelPath, paths, requestedVariant).ConfigureAwait(false);
                    foreach (var pair in resolved)
                    {
                        if (!resolvedMaterials.TryAdd(pair.Key, pair.Value))
                            pair.Value.Dispose(); // duplicate material
                    }
                }
            }

            pendingMaterials = resolvedMaterials;
            pendingStain = defaultStain;
            pendingAtLevelPosition = isLevel;
            loadedFrom = modelPath;
            loaded = parts;
        }
        catch (Exception ex)
        {
            Failed = true;
            Status = ex.Message;
        }
        finally
        {
            Loading = false;
        }
    }

    private void ConsumeLoaded()
    {
        if (loaded is null)
            return;

        var parts = loaded;
        loaded = null;

        var demo = pendingTarget;
        pendingTarget = null;
        if (demo is null || demo.Scene.IsDisposed)
        {
            DisposePending();
            Failed = true;
            Status = "The scene closed before the model finished loading.";
            return;
        }

        var target = demo.Scene;
        demo.EnsureEditor();

        var flattened = new List<GameModelMesh>();
        foreach (var part in parts)
            flattened.AddRange(part.Meshes);

        var model = new SpawnedModel
        {
            Meshes = flattened.ToArray(),
            PartCount = parts.Length,
            Materials = pendingMaterials,
            Path = loadedFrom,
            Label = pendingLabel,
            Look = Look,
            Slot = nextSlot++,
            DefaultStain = pendingStain,
            AtLevelPosition = pendingAtLevelPosition,
        };

        pendingMaterials = new Dictionary<string, GameMaterial>(StringComparer.Ordinal);

        var textured = 0;
        model.Root = target.CreateNode(model.Label).MakeSelectable();
        model.Root.LocalPosition = model.AtLevelPosition ? Vector3.Zero : OriginFor(model.Slot);

        foreach (var part in parts)
        {
            var partNode = target.CreateNode($"Part '{part.ModelPath}'");
            partNode.SetParent(model.Root);
            partNode.LocalPosition = part.Translation;
            partNode.LocalRotation = part.Rotation;
            partNode.LocalScale = part.Scale;

            foreach (var mesh in part.Meshes)
            {
                var node = target.Spawn(mesh.Geometry, Flat(model.Look), default, "Mesh", KeepCpuData);
                node.SetParent(partNode);
                model.Nodes.Add(node);
                if (model.Materials.TryGetValue(mesh.MaterialPath, out var game) && game.BaseColor is not null)
                    textured++;
            }
        }

        ApplyLook(model);
        model.SetJoined(!UnjoinMeshes);
        models.Add(model);
        demo.Track(model.Root);
        demo.Selection.SetSingle(model.Root);
        spawned = model;

        var partsSuffix = model.PartCount > 1 ? $" in {model.PartCount} parts" : string.Empty;
        Status = model.Look.UseGameMaterials && textured > 0
            ? $"Spawned '{model.Label}': {model.Nodes.Count} mesh(es){partsSuffix}, {textured} with a game texture."
            : $"Spawned '{model.Label}': {model.Nodes.Count} mesh(es){partsSuffix} with the flat tint.";
    }

    private void RefreshMaterialsIfChanged()
    {
        foreach (var model in models)
        {
            if (model.Look != model.AppliedLook || GameMaterialPipeline.Ready != model.AppliedPipelineReady)
                ApplyLook(model);
        }
    }

    // A rebuilt material keeps the lighting and shadow choices made on the object since.
    private static void ApplyLook(SpawnedModel model)
    {
        model.AppliedLook = model.Look;
        model.AppliedPipelineReady = GameMaterialPipeline.Ready;

        var look = model.Look;
        var flat = Flat(look);
        for (var i = 0; i < model.Nodes.Count && i < model.Meshes.Length; i++)
        {
            var node = model.Nodes[i];
            if (node.IsDestroyed || node.Renderer is not { } renderer)
                continue;

            var material = look.UseGameMaterials && model.Materials.TryGetValue(model.Meshes[i].MaterialPath, out var game)
                ? Build(game, model.DefaultStain, look)
                : flat;

            renderer.Material = material with
            {
                LightingSource = renderer.Material.LightingSource,
                CastShadows = renderer.Material.CastShadows,
            };
        }
    }

    // A model whose object was destroyed in the scene frees its materials.
    private void Prune()
    {
        for (var i = models.Count - 1; i >= 0; i--)
        {
            if (models[i].Root is { IsDestroyed: false })
                continue;

            models[i].Dispose();
            models.RemoveAt(i);
        }
    }

    private static Material Flat(GameAssetLook look)
        => look.Shade is Shading.Unlit or Shading.UnlitDiffuse ? Material.Unlit(look.Tint) : Material.Lit(look.Tint);

    private static Material Build(GameMaterial game, ushort defaultStain, GameAssetLook look) => look.Shade switch
    {
        Shading.Lit => game.ToLit(look.Tint),
        Shading.LitDiffuse => game.ToLit(look.Tint, applyDiffuseColor: true),
        Shading.Unlit => game.ToUnlit(look.Tint),
        Shading.UnlitDiffuse => game.ToUnlit(look.Tint, applyDiffuseColor: true),
        _ => game.ToGameShaded(EffectiveDye(defaultStain, look), look.Tint, look.NormalStrength, look.SpecularStrength, look.DyeReference, look.IgnoreSceneLight),
    };

    private static Vector3? EffectiveDye(ushort defaultStain, GameAssetLook look)
    {
        if (look.OverrideDye)
            return look.Dye;

        return defaultStain > 0 ? StainHelper.ColorOf(defaultStain) : null;
    }

    public void Clear()
    {
        foreach (var model in models)
            model.Dispose();

        models.Clear();
        nextSlot = 0;
        DisposePending();
        loaded = null;
        loadedFrom = string.Empty;
        Status = string.Empty;
        Failed = false;
    }

    private void DisposePending()
    {
        foreach (var material in pendingMaterials.Values)
            material.Dispose();

        pendingMaterials.Clear();
    }

    private Vector3 OriginFor(int slot)
    {
        var forward = DemoPlayerHelper.Forward();
        var right = new Vector3(forward.Z, 0f, -forward.X);
        return DemoPlayerHelper.Position() + (forward * Distance) + (right * (slot * SlotSpacing));
    }

    public void Dispose()
    {
        foreach (var model in models)
            model.Dispose();

        models.Clear();
        DisposePending();
    }
}
