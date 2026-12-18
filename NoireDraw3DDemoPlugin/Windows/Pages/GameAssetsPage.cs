using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using NoireDraw3DDemoPlugin.Models;
using NoireDraw3DDemoPlugin.Services;
using NoireLib.Draw3D.Assets;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;

namespace NoireDraw3DDemoPlugin.Windows.Pages;

internal sealed class GameAssetsPage
{
    private const string DefaultPath = "bgcommon/hou/indoor/general/0001/bgparts/fun_b0_m0001.mdl";

    // A level file can decode into thousands of meshes.
    private const int MaxListedMeshes = 64;

    // Both vertex layouts, both material shader packages, and a multi-part scene.
    private static readonly (string Label, string Path)[] Presets =
    [
        ("Furniture", "bgcommon/hou/indoor/general/0001/bgparts/fun_b0_m0001.mdl"),
        ("Scene", "bgcommon/hou/indoor/general/0116/asset/fun_b0_m0116.sgb"),
        ("Body", "chara/human/c0101/obj/body/b0001/model/c0101b0001_top.mdl"),
        ("Equipment", "chara/equipment/e0001/model/c0101e0001_top.mdl"),
        ("Monster", "chara/monster/m0001/obj/body/b0001/model/m0001b0001.mdl"),
    ];

    private readonly GameAssetService assetService;
    private readonly Func<DemoScene> target;
    private readonly GameAssetLookEditor lookEditor = new("assets.look");

    public GameAssetsPage(GameAssetService assetService, Func<DemoScene> target)
    {
        this.assetService = assetService;
        this.target = target;
    }

    public void Draw()
    {
        Ui.Section("Load a model");
        Ui.Note("Loads a model and its materials from the game archives into the scene open on the Scenes page. Only files are read. No actor, no object table entry, nothing the game or its server knows about.");
        Ui.Gap();

        DrawPresets();
        Ui.Gap();

        // The fallback drops dye, normal and specular.
        if (!GameMaterialPipeline.Ready && GameMaterialPipeline.Unavailable is { } why)
            Ui.Callout($"Game materials are drawing without dye, normal or specular maps: {why}", ImGuiColors.DalamudOrange);

        using (Ui.Form("assets.load"))
        {
            Ui.Text("Game path", () => assetService.ModelPath, v => { assetService.ModelPath = v; assetService.ModelLabel = string.Empty; }, DefaultPath, 512,
                "Archive path of a model (.mdl), a scene (.sgb) or a level file (.lgb). A scene spawns every model it places. Furniture items are scenes. A level file's models stand where the game places them.");
            Ui.Text("Layer filter", () => assetService.LayerFilter, v => assetService.LayerFilter = v, string.Empty, 128,
                "Level files only. Loads the layers whose name contains this text. Empty loads every layer, which can be thousands of models.");
            Ui.Int("Level of detail", () => assetService.Lod, v => assetService.Lod = Math.Clamp(v, 0, 2),
                "0 is the most detailed. Models carry up to three levels.");
            Ui.Int("Material variant", () => assetService.Variant, v => assetService.Variant = Math.Max(0, v),
                "Character materials resolve against a numbered variant folder. Background models ignore this.");
            Ui.Toggle("Import vertex colors", () => assetService.ImportVertexColors, v => assetService.ImportVertexColors = v,
                "Off by default. The game uses this channel for shader masks.");
            Ui.Toggle("Keep CPU data", () => assetService.KeepCpuData, v => assetService.KeepCpuData = v,
                "Retains the decoded geometry so exact per-triangle picking works on the spawned model.");
            Ui.Toggle("Unjoin meshes", () => assetService.UnjoinMeshes, v => assetService.UnjoinMeshes = v,
                "Off selects and moves each model as one object. On exposes its individual meshes. Each object has its own in the inspector.");
            Ui.Slider("Distance", () => assetService.Distance, v => assetService.Distance = v, 1f, 20f,
                "How far in front of you the model is placed.");
        }

        Ui.Section("Look of the next spawn");
        Ui.Note("Each spawned object keeps its own look, edited in its inspector on the Scenes page.");
        Ui.Gap();
        assetService.Look = lookEditor.Draw(assetService.Look);

        if (assetService.Look.Shade == GameAssetService.Shading.Game && !GameMaterialPipeline.EnsureRegistered())
        {
            Ui.Gap();
            Ui.Callout(
                $"The mask shader is unavailable: {GameMaterialPipeline.Unavailable} Dye colors have no effect.",
                ImGuiColors.DalamudOrange);
        }

        Ui.Gap();
        DrawActions();

        if (assetService.Status.Length > 0)
        {
            Ui.Gap();
            if (assetService.Failed)
                Ui.Callout(assetService.Status, ImGuiColors.DalamudRed);
            else
                Ui.Status(assetService.Status);
        }

        DrawDecoded();
    }

    private void DrawPresets()
    {
        for (var i = 0; i < Presets.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine();

            if (Ui.SmallButton(Presets[i].Label))
            {
                assetService.ModelPath = Presets[i].Path;
                assetService.ModelLabel = string.Empty;
            }
        }

        ImGui.SameLine();
        Ui.HelpMarker("Sample paths from a complete installation. Character entries load without skinning applied.");
    }

    private void DrawActions()
    {
        using (Ui.Disabled(assetService.Loading || assetService.ModelPath.Length == 0))
        {
            if (Ui.IconButton(FontAwesomeIcon.Download, assetService.Loading ? "Loading..." : "Load and spawn"))
                assetService.BeginLoad(target());
        }

        ImGui.SameLine();

        using (Ui.Disabled(assetService.Models.Count == 0))
        {
            if (Ui.IconButton(FontAwesomeIcon.Trash, assetService.Models.Count > 1 ? $"Clear all {assetService.Models.Count}" : "Clear"))
                assetService.Clear();
        }
    }

    private void DrawDecoded()
    {
        var models = assetService.Models;
        if (models.Count == 0)
            return;

        var model = models[^1];
        if (model.Meshes.Length == 0)
            return;

        Ui.Section("What was decoded");

        var vertices = 0;
        var indices = 0;
        foreach (var mesh in model.Meshes)
        {
            vertices += mesh.Geometry.Vertices.Length;
            indices += mesh.Geometry.Indices.Length;
        }

        Ui.Mono($"{model.Meshes.Length} mesh(es)"
            + (model.PartCount > 1 ? $" in {model.PartCount} parts" : string.Empty)
            + $"   {vertices} vertices   {indices / 3} triangles"
            + (model.DefaultStain > 0 ? $"   {DefaultStainName(model.DefaultStain)}" : string.Empty));
        Ui.Gap();

        var listed = Math.Min(model.Meshes.Length, MaxListedMeshes);
        for (var i = 0; i < listed; i++)
        {
            var raw = model.Meshes[i].MaterialPath;
            model.Materials.TryGetValue(raw, out var material);

            var detail = material is null
                ? raw.Length > 0 ? $"{raw}  (not loaded)" : "(no material)"
                : $"{material.File.ShaderPackage}  maps [{Maps(material)}]"
                  + (material.DiffuseColor is { } d ? $"  diffuse {d.X:F2},{d.Y:F2},{d.Z:F2}" : string.Empty)
                  + (material.File.HasColorTable ? $"  color table {material.File.ColorTable.Length}B" : string.Empty);

            Ui.Mono($"[{i}] {model.Meshes[i].Geometry.Vertices.Length,6} verts   {detail}", ImGuiColors.DalamudGrey3);
        }

        if (model.Meshes.Length > listed)
            Ui.Note($"{model.Meshes.Length - listed} more meshes not listed.");

        if (model.Materials.Count > 0)
        {
            Ui.Gap();
            Ui.Note("Character color tables are parsed but not applied yet.");
        }
    }

    private static string DefaultStainName(ushort stainId)
        => StainHelper.TryGet(stainId, out var stain) ? $"default dye '{stain.Name}' ({stain.Id})" : $"default dye {stainId}";

    private static string Maps(GameMaterial material)
    {
        var present = new List<string>(3);
        if (material.BaseColor is not null)
            present.Add("color");
        if (material.Normal is not null)
            present.Add("normal");
        if (material.Specular is not null)
            present.Add("specular");

        return present.Count == 0 ? "none" : string.Join(", ", present);
    }
}
