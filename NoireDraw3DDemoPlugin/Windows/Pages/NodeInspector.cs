using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility.Raii;
using NoireDraw3DDemoPlugin.Models;
using NoireDraw3DDemoPlugin.Services;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Windows.Pages;

internal sealed class NodeInspector
{
    // The inspector lives in a split pane.
    private const float InspectorLabelWidth = 150f;

    private readonly GameAssetLookEditor gameAssetLook = new("insp.gameasset");

    // The game assets spawned into the demo scenes, whose objects get a Game asset tab.
    public GameAssetService? GameAssets { get; set; }

    private float rotStepDeg = 15f;
    private Vector4 outlineColor = new(1f, 0.85f, 0.2f, 1f);
    private float outlineWidth = 4f;
    private Vector4 decalShapeColor = new(1f, 1f, 0f, 1f);
    private Vector4 decalVolumeColor = new(0.35f, 0.85f, 1f, 1f);

    // The renderers the Material tab edits: the node's own, or every mesh under a group.
    private readonly List<MeshRenderer> targets = new();

    // False when the node was destroyed here. The caller then drops its reference.
    public bool Draw(DemoScene demo, SceneNode node)
    {
        if (!DrawHeader(demo, node))
            return false;

        var isDecal = node.Renderer?.Material.Domain == MaterialDomain.GroundDecal;

        // The tab strip stays reachable however deep a tab's body runs.
        using var tabs = ImRaii.TabBar("##inspectortabs");
        if (!tabs)
            return true;

        using (var tab = ImRaii.TabItem("Transform"))
        {
            if (tab)
            {
                using var body = Ui.Scroll("##insp.transform");
                if (body)
                {
                    DrawBasics(node);
                    DrawTransform(node);
                }
            }
        }

        if (GameAssets?.FindModel(node) is { } model && ReferenceEquals(model.Root, node))
        {
            using var tab = ImRaii.TabItem("Game asset");
            if (tab)
            {
                using var body = Ui.Scroll("##insp.gameasset");
                if (body)
                    DrawGameAsset(model);
            }
        }

        targets.Clear();
        node.GetRenderers(targets);
        if (targets.Count > 0)
        {
            using (var tab = ImRaii.TabItem(node.HasRenderer ? "Material" : $"Material ({targets.Count} meshes)"))
            {
                if (tab)
                {
                    using var body = Ui.Scroll("##insp.material");
                    if (body)
                        DrawMaterial(targets, group: !node.HasRenderer);
                }
            }
        }

        if (node.Renderer is { } renderer)
        {

            using (var tab = ImRaii.TabItem("Overlays"))
            {
                if (tab)
                {
                    using var body = Ui.Scroll("##insp.overlays");
                    if (body)
                        DrawOverlays(node, renderer);
                }
            }
        }

        if (node.Light is { } light)
        {
            using var tab = ImRaii.TabItem("Light");
            if (tab)
            {
                using var body = Ui.Scroll("##insp.light");
                if (body)
                {
                    Ui.Section("Light");
                    using var form = Ui.Form("insp.light", InspectorLabelWidth);
                    Ui.Color3("Color", () => light.Color, v => light.Color = v);
                    Ui.Slider("Intensity", () => light.Intensity, v => light.Intensity = v, 0f, 40f, "Strength one metre away. Falls off with the square of the distance.");
                    Ui.Slider("Range", () => light.Range, v => light.Range = v, 0.5f, 30f, "Metres past which it reaches nothing.");
                    Ui.Slider("Specular", () => light.Specular, v => light.Specular = v, 0f, 2f, "Shine on glossy surfaces.");
                    Ui.Toggle("Cast shadows", () => light.CastShadows, v => light.CastShadows = v, "Objects between the light and a surface shade it.");
                    using (Ui.Disabled(!light.CastShadows))
                        Ui.Flags("Shadow from", () => light.ShadowCasters, v => light.ShadowCasters = v, "What casts the shadow. Objects: Draw3D's own.");
                }
            }
        }

        if (node.Text != null)
        {
            using var tab = ImRaii.TabItem("Text");
            if (tab)
            {
                using var body = Ui.Scroll("##insp.text");
                if (body)
                {
                    Ui.Section("Text");
                    using var form = Ui.Form("insp.text", InspectorLabelWidth);
                    Ui.Text("Text", () => node.Text ?? string.Empty, v => node.Text = v, maxLength: 256);
                    ScenesPage.TextStyleRows(() => node.TextStyle, v => node.TextStyle = v);
                }
            }
        }

        using (var tab = ImRaii.TabItem("Interaction"))
        {
            if (tab)
            {
                using var body = Ui.Scroll("##insp.pointer");
                if (body)
                    DrawInteraction(node);
            }
        }

        using (var tab = ImRaii.TabItem("Anchoring"))
        {
            if (tab)
            {
                using var body = Ui.Scroll("##insp.anchoring");
                if (body)
                    DrawAnchoring(node);
            }
        }

        using (var tab = ImRaii.TabItem("Triggers"))
        {
            if (tab)
            {
                using var body = Ui.Scroll("##insp.triggers");
                if (body)
                    DrawTriggers(node);
            }
        }

        if (!isDecal)
            return true;

        using (var tab = ImRaii.TabItem("Exclusions"))
        {
            if (tab)
            {
                using var body = Ui.Scroll("##insp.exclusions");
                if (body)
                    DrawExclusions(node);
            }
        }

        return true;
    }

    private static bool DrawHeader(DemoScene demo, SceneNode node)
    {
        var selection = demo.Selection;
        var selected = selection.Contains(node);

        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudWhite))
            ImGui.TextUnformatted(node.Name ?? "(unnamed)");

        if (selected)
        {
            ImGui.SameLine();
            using var color = ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.ParsedGold);
            ImGui.TextUnformatted("[selected]");
        }

        ImGui.SameLine();
        if (Ui.SmallButton(selected ? "Deselect" : "Select"))
        {
            if (selected)
                selection.Remove(node);
            else
                selection.SetSingle(node);
        }

        ImGui.SameLine();
        if (Ui.SmallButton("Add to selection"))
            selection.Add(node);
        if (ImGui.IsItemHovered())
            Ui.Tooltip("Adds this object to the selection without removing the others. Needs the scene's editor in multi-select mode to hold more than one.");

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudRed))
        {
            if (Ui.SmallButton("Destroy"))
            {
                demo.DestroyNode(node);
                return false;
            }
        }

        ImGui.Separator();
        return true;
    }

    private static void DrawBasics(SceneNode node)
    {
        Ui.Section("Object");
        using var form = Ui.Form("insp.basics", InspectorLabelWidth);
        Ui.Text("Name", () => node.Name ?? string.Empty, v => node.Name = string.IsNullOrWhiteSpace(v) ? null : v, maxLength: 128);
        Ui.Toggle("Visible", () => node.Visible, v => node.Visible = v,
            "ANDs down the hierarchy. Hiding a parent hides its children.");
        Ui.Int("Layer", () => node.Layer, v => node.Layer = v,
            "Orders ground decals against each other and feeds the sort key. Higher draws later within a bucket.");
        Ui.Value("Has renderer", node.HasRenderer ? "yes" : "no",
            "A model root or grouping node has none. Only its children draw.");
        Ui.Toggle("Cull as one object", () => node.CullAsGroup, v => node.CullAsGroup = v,
            "Tests this object and everything under it against the view, and against the world with occlusion culling on, in one go.");
    }

    private void DrawTransform(SceneNode node)
    {
        Ui.Section("Transform");
        using (Ui.Form("insp.transform", InspectorLabelWidth))
        {
            Ui.Drag3("Position", () => node.LocalPosition, v => node.LocalPosition = v, 0.05f,
                hint: "Local to the parent; world for a scene root.");

            Ui.Row("Scale", "For a decal this is the projection box: X/Z the footprint, Y the vertical sweep.");
            var scale = node.LocalScale;
            if (ImGui.DragFloat3("##scale", ref scale, 0.05f, 0.01f, 1000f))
                node.LocalScale = new Vector3(MathF.Max(0.001f, scale.X), MathF.Max(0.001f, scale.Y), MathF.Max(0.001f, scale.Z));
        }

        Ui.Section("Rotation");
        Ui.Note("Incremental, staying exact with no euler round-trip. A Ground/Wall decal ignores all but yaw.");
        Ui.Gap();
        using (Ui.Form("insp.rotation", InspectorLabelWidth))
        {
            Ui.Drag("Step (deg)", () => rotStepDeg, v => rotStepDeg = v, 1f, 1f, 180f);

            var step = rotStepDeg * MathF.PI / 180f;
            Ui.Row("Rotate");
            if (Ui.SmallButton("X-")) node.Rotate(Vector3.UnitX, -step);
            ImGui.SameLine(); if (Ui.SmallButton("X+")) node.Rotate(Vector3.UnitX, step);
            ImGui.SameLine(); if (Ui.SmallButton("Y-")) node.Rotate(Vector3.UnitY, -step);
            ImGui.SameLine(); if (Ui.SmallButton("Y+")) node.Rotate(Vector3.UnitY, step);
            ImGui.SameLine(); if (Ui.SmallButton("Z-")) node.Rotate(Vector3.UnitZ, -step);
            ImGui.SameLine(); if (Ui.SmallButton("Z+")) node.Rotate(Vector3.UnitZ, step);
            ImGui.SameLine(); if (Ui.SmallButton("Reset")) node.LocalRotation = Quaternion.Identity;

            Ui.Row("Aim", "Points local +Z at you.");
            if (Ui.SmallButton("Look at me"))
                node.LookAt(NoireLib.NoireService.ObjectTable.LocalPlayer?.Position ?? Vector3.Zero);
        }
    }

    private static readonly string[] TranslucentChoices = ["Renderer default", nameof(TranslucentOcclusion.SeeThroughWater), nameof(TranslucentOcclusion.SeeThrough), nameof(TranslucentOcclusion.Occlude)];

    private static readonly string[] LightChoices = ["Lighting page", "Own", "GameReplay", "GameGBuffer"];

    private static readonly string[] CastChoices = ["Unless on Own lights", "Always", "Never"];

    private static void CastRow(List<MeshRenderer> targets)
    {
        var renderer = targets[0];
        Ui.Row("Casts shadows", "Into the game's shadow maps: onto the world and onto other objects.");
        var index = renderer.Material.CastShadows switch
        {
            true => 1,
            false => 2,
            _ => 0,
        };

        if (Ui.Combo("##insp.casts", CastChoices, ref index))
        {
            bool? chosen = index switch
            {
                1 => true,
                2 => false,
                _ => null,
            };
            Change(targets, m => m with { CastShadows = chosen });
        }
    }

    private static void LightsRow(List<MeshRenderer> targets)
    {
        var renderer = targets[0];
        Ui.Row("Lights", "Which lights shade it. Lighting page follows the Source there. An explicit choice also lights an Unlit material.");
        var index = renderer.Material.LightingSource switch
        {
            LightingSource.Own => 1,
            LightingSource.GameReplay => 2,
            LightingSource.GameGBuffer => 3,
            _ => 0,
        };

        if (Ui.Combo("##insp.lights", LightChoices, ref index))
        {
            LightingSource? chosen = index switch
            {
                1 => LightingSource.Own,
                2 => LightingSource.GameReplay,
                3 => LightingSource.GameGBuffer,
                _ => null,
            };
            Change(targets, m => m with { LightingSource = chosen });
        }
    }

    private static void Change(List<MeshRenderer> targets, Func<Material, Material> change)
    {
        foreach (var target in targets)
            target.Material = change(target.Material);
    }

    private static void TranslucentRow(List<MeshRenderer> targets)
    {
        var renderer = targets[0];
        Ui.Row("Translucent surfaces", "Whether water and later surfaces hide this material. Renderer default follows the Renderer page.");
        var index = renderer.Material.TranslucentOcclusion switch
        {
            TranslucentOcclusion.SeeThroughWater => 1,
            TranslucentOcclusion.SeeThrough => 2,
            TranslucentOcclusion.Occlude => 3,
            _ => 0,
        };

        if (Ui.Combo("##insp.translucent", TranslucentChoices, ref index))
        {
            TranslucentOcclusion? chosen = index switch
            {
                1 => TranslucentOcclusion.SeeThroughWater,
                2 => TranslucentOcclusion.SeeThrough,
                3 => TranslucentOcclusion.Occlude,
                _ => null,
            };
            Change(targets, m => m with { TranslucentOcclusion = chosen });
        }
    }

    private static readonly string[] OccluderChoices =
    [
        "Everything hides it",
        "Only characters hide it",
        "Only the world hides it",
        "Only players hide it",
        "Only monsters hide it",
        "Shows through players",
        "Shows through furniture",
        "Shows through terrain and buildings",
        "Nothing hides it",
    ];

    // The filters are shared: every mesh using one refreshes its listed objects once.
    private static readonly OcclusionFilter?[] OccluderFilters =
    [
        null,
        OcclusionFilter.OnlyBehindCharacters,
        OcclusionFilter.OnlyBehindWorld,
        OcclusionFilter.OnlyBehind(static o => o.ObjectKind == ObjectKind.Pc),
        OcclusionFilter.OnlyBehind(static o => o.ObjectKind == ObjectKind.BattleNpc),
        OcclusionFilter.ThroughObjects(static o => o.ObjectKind == ObjectKind.Pc),
        OcclusionFilter.ThroughWorld(static c => c.ResourcePath.Contains("/hou/", StringComparison.OrdinalIgnoreCase)),
        OcclusionFilter.ThroughWorld(static c => !c.ResourcePath.Contains("/hou/", StringComparison.OrdinalIgnoreCase)),
        new OcclusionFilter { World = false, Characters = false },
    ];

    private static void DrawOcclusion(List<MeshRenderer> targets)
    {
        var renderer = targets[0];

        Ui.Section("Occlusion");
        using var form = Ui.Form("insp.occlusion", InspectorLabelWidth);

        Ui.Row("Hidden by", "Which game surfaces may hide the object. Listed objects are recognised by where they stand.");
        var index = Math.Max(0, Array.IndexOf(OccluderFilters, renderer.Occlusion));
        if (Ui.Combo("##insp.occluders", OccluderChoices, ref index))
        {
            foreach (var target in targets)
                target.Occlusion = OccluderFilters[index];
        }

        Ui.Slider("Hidden opacity", () => renderer.Material.OccludedAlpha, v => Change(targets, m => m with { OccludedAlpha = v }), 0f, 1f,
            "How much of the object still shows where the game world hides it. 0 hides it.");
        Ui.Drag("Tolerance (m)", () => renderer.Material.OcclusionTolerance, v => Change(targets, m => m with { OcclusionTolerance = MathF.Max(0f, v) }), 0.01f, 0f, 5f,
            "How far behind a surface the object still counts as in front of it.");
        Ui.Drag("Hidden fade start (m)", () => renderer.Material.OccludedFadeStart, v => Change(targets, m => m with { OccludedFadeStart = MathF.Max(0f, v) }), 0.5f, 0f, 1000f,
            "Distance from the camera at which the hidden part starts to fade out.");
        Ui.Drag("Hidden fade end (m)", () => renderer.Material.OccludedFadeEnd, v => Change(targets, m => m with { OccludedFadeEnd = MathF.Max(0f, v) }), 0.5f, 0f, 1000f,
            "Distance at which the hidden part is gone. No fade unless larger than the start.");
        Ui.Drag("Hidden depth start (m)", () => renderer.Material.OccludedDepthFadeStart, v => Change(targets, m => m with { OccludedDepthFadeStart = MathF.Max(0f, v) }), 0.05f, 0f, 100f,
            "How deep behind the surface hiding it the hidden part starts to fade out.");
        Ui.Drag("Hidden depth end (m)", () => renderer.Material.OccludedDepthFadeEnd, v => Change(targets, m => m with { OccludedDepthFadeEnd = MathF.Max(0f, v) }), 0.05f, 0f, 100f,
            "How deep behind it the hidden part is gone. No fade unless larger than the start.");
    }

    private static void DrawDistanceFade(List<MeshRenderer> targets)
    {
        var renderer = targets[0];

        Ui.Section("Distance fade");
        using var form = Ui.Form("insp.fade", InspectorLabelWidth);

        Ui.Drag("Fade start (m)", () => renderer.Material.FadeStart, v => Change(targets, m => m with { FadeStart = MathF.Max(0f, v) }), 0.5f, 0f, 1000f,
            "Distance from the camera at which the object starts to fade out.");
        Ui.Drag("Fade end (m)", () => renderer.Material.FadeEnd, v => Change(targets, m => m with { FadeEnd = MathF.Max(0f, v) }), 0.5f, 0f, 1000f,
            "Distance at which it is fully faded out and no longer drawn. No fade unless larger than the start.");
    }

    // A group shows its first mesh's values and writes every mesh.
    private static void DrawMaterial(List<MeshRenderer> targets, bool group)
    {
        var renderer = targets[0];

        if (group)
        {
            Ui.Note("Values read from the first mesh. A change applies to every mesh of the object.");
            Ui.Gap();
        }

        Ui.Section("Shading");
        using (Ui.Form("insp.shading", InspectorLabelWidth))
        {
            Ui.Enum("Domain", () => renderer.Material.Domain, v => Change(targets, m => m with { Domain = v }),
                "Unlit: flat color or texture. Lit: shaded against the Lighting settings. GroundDecal: projects its shape onto world surfaces.");
            LightsRow(targets);
            CastRow(targets);
            if (!group)
            {
                Ui.Color4("Color", () => renderer.Material.Color, c => renderer.Material = renderer.Material with { Color = c },
                    "Shared by every object using this material reference.");
            }

            Ui.Color4(group ? "Tint" : "Tint (this object)", () => renderer.Tint, c =>
            {
                foreach (var target in targets)
                    target.Tint = c;
            }, "A per-object multiplier on top of the material color. Alpha 0 stops the object drawing.");
        }

        Ui.Section("Blending & depth");
        using (Ui.Form("insp.blend", InspectorLabelWidth))
        {
            Ui.Enum("Blend", () => renderer.Material.Blend, v => Change(targets, m => m with { Blend = v }),
                "Opaque (z-tested against other Draw3D meshes), Premultiplied (standard translucent), or Additive (emissive glow, order-independent).");
            Ui.Enum("Depth", () => renderer.Material.Depth, v => Change(targets, m => m with { Depth = v }),
                "TestOnly: hidden behind walls. Ignore: x-ray. WorldOnly: hidden by walls, drawn over other objects.");
            TranslucentRow(targets);
            Ui.Enum("Cull", () => renderer.Material.Cull, v => Change(targets, m => m with { Cull = v }),
                "Which triangle faces rasterize. Back is the default; None for planes and ribbons seen from both sides; Front is what decal volume boxes use.");
            Ui.Enum("When depth unavailable", () => renderer.Material.WhenDepthUnavailable, v => Change(targets, m => m with { WhenDepthUnavailable = v }));
            Ui.Drag("Depth fade (m)", () => renderer.Material.DepthFade, v => Change(targets, m => m with { DepthFade = v }), 0.01f, 0f, 2f,
                "Softens the seam where a translucent shape meets world geometry. Blended materials only.");
            Ui.Toggle("Casts into private depth", () => renderer.CastsIntoPrivateDepth, v =>
            {
                foreach (var target in targets)
                    target.CastsIntoPrivateDepth = v;
            }, "Whether opaque draws occlude other objects of this layer. Ignored for blended materials.");
            Ui.Toggle("Unordered batching", () => renderer.Material.UnorderedBatching, v => Change(targets, m => m with { UnorderedBatching = v }),
                "Lets translucent draws render in any order for heavy instancing. Leave off when shapes visibly overlap.");
        }

        if (renderer.Material.Domain != MaterialDomain.GroundDecal)
            DrawOcclusion(targets);
            DrawDistanceFade(targets);

        if (group || renderer.Material.Domain != MaterialDomain.GroundDecal)
            return;

        Ui.Section("Decal projection");
        using (Ui.Form("insp.decal", InspectorLabelWidth))
        {
            Ui.Enum("Shape", () => renderer.Material.Shape, v => renderer.Material = renderer.Material with { Shape = v },
                "The projected footprint: Circle, Ring, Sector, Rect, or Texture (stamps the material's texture over the footprint).");
            Ui.Enum("Surface", () => renderer.Material.Surface, v => renderer.Material = renderer.Material with { Surface = v },
                "Ground projects down, Wall projects into the wall it faces, Both is free.");
            Ui.Enum("Projection", () => renderer.Material.Projection, v => renderer.Material = renderer.Material with { Projection = v },
                "AllSurfaces paints everything in the box. HighestOnly paints only the topmost surface per column and needs the height-map on (Decals page).");
            Ui.Drag("Outline width", () => renderer.Material.OutlineWidth, v => renderer.Material = renderer.Material with { OutlineWidth = v }, 0.005f, 0f, 0.5f,
                "Width of the rim at constant world thickness. 0 disables it.");

            Ui.Row("Custom border color", "Off, the border is the decal's own colour and only its opacity differs from the fill. On, it gets its own colour.");
            var hasOutlineColor = renderer.Material.OutlineColor.W > 0f;
            if (Ui.Check("##decaloutlinecol", ref hasOutlineColor))
            {
                renderer.Material = renderer.Material with
                {
                    // Alpha 0 is the shader's "unset" sentinel, restoring the decal-colored rim.
                    OutlineColor = hasOutlineColor
                        ? new Vector4(renderer.Material.Color.X, renderer.Material.Color.Y, renderer.Material.Color.Z, 1f)
                        : default,
                };
            }

            using (Ui.Disabled(renderer.Material.OutlineColor.W <= 0f))
            {
                Ui.Color4("Border color", () => renderer.Material.OutlineColor, v => renderer.Material = renderer.Material with { OutlineColor = v });
            }

            Ui.Drag("Height fade", () => renderer.Material.HeightFade, v => renderer.Material = renderer.Material with { HeightFade = v }, 0.02f, 0f, 1f,
                "Feathering near the top and bottom of the box volume.");
            Ui.Drag4("Shape params", () => renderer.Material.ShapeParams, v => renderer.Material = renderer.Material with { ShapeParams = v }, 0.02f,
                "Ring: X = inner radius ratio. Sector: X = half-angle, Y = inner ratio. W = fill opacity for every shape.");
        }
    }

    private void DrawOverlays(SceneNode node, MeshRenderer renderer)
    {
        Ui.Section("Outline");
        using (Ui.Form("insp.outline", InspectorLabelWidth))
        {
            Ui.Row("Outline", "A post-process rim from a coverage mask, tracing the real silhouette.");
            var hasOutline = node.HasOutline;
            if (Ui.Check("##hasoutline", ref hasOutline))
            {
                if (hasOutline)
                    node.ShowOutline(outlineColor, outlineWidth);
                else
                    node.HideOutline();
            }

            using (Ui.Disabled(!node.HasOutline))
            {
                Ui.Color4("Outline color", () => outlineColor, v =>
                {
                    outlineColor = v;
                    if (node.HasOutline)
                        node.ShowOutline(outlineColor, outlineWidth);
                });
                Ui.Drag("Outline width (px)", () => outlineWidth, v =>
                {
                    outlineWidth = v;
                    if (node.HasOutline)
                        node.ShowOutline(outlineColor, outlineWidth);
                }, 0.2f, 1f, 20f, "Outline thickness in screen pixels.");
            }
        }

        if (renderer.Material.Domain == MaterialDomain.GroundDecal)
        {
            Ui.Gap();
            Ui.Callout("This object is a ground decal. Decal outlines are inert since a decal has no mesh silhouette to trace. Use the decal shape outline below.");
        }

        Ui.Section("Decal overlays");
        using (Ui.Form("insp.decalshape", InspectorLabelWidth))
        {
            Ui.Row("Shape outline", "The exact circle / ring / pie / rect the shader's SDF paints, as a 3D line on the decal plane. Follows Shape, ShapeParams and Surface live.");
            var hasShape = node.HasDecalShape;
            if (Ui.Check("##hasdecalshape", ref hasShape))
            {
                if (hasShape)
                    node.ShowDecalShape(decalShapeColor);
                else
                    node.HideDecalShape();
            }

            using (Ui.Disabled(!node.HasDecalShape))
            {
                Ui.Color4("Shape outline color", () => decalShapeColor, v =>
                {
                    decalShapeColor = v;
                    if (node.HasDecalShape)
                        node.ShowDecalShape(decalShapeColor);
                });
            }

            Ui.Row("Volume box", "Shows the projection box, the limit of what the decal can paint.");
            var hasVolume = node.HasDecalVolume;
            if (Ui.Check("##hasdecalvolume", ref hasVolume))
            {
                if (hasVolume)
                    node.ShowDecalVolume(decalVolumeColor);
                else
                    node.HideDecalVolume();
            }

            using (Ui.Disabled(!node.HasDecalVolume))
            {
                Ui.Color4("Volume box color", () => decalVolumeColor, v =>
                {
                    decalVolumeColor = v;
                    if (node.HasDecalVolume)
                        node.ShowDecalVolume(decalVolumeColor);
                });
            }
        }
    }

    private string triggerLog = string.Empty;

    private static Vector3 ToEulerDegrees(Quaternion q)
    {
        var pitch = MathF.Asin(Math.Clamp(2f * ((q.W * q.X) - (q.Y * q.Z)), -1f, 1f));
        var yaw = MathF.Atan2(2f * ((q.W * q.Y) + (q.X * q.Z)), 1f - (2f * ((q.X * q.X) + (q.Y * q.Y))));
        var roll = MathF.Atan2(2f * ((q.W * q.Z) + (q.X * q.Y)), 1f - (2f * ((q.X * q.X) + (q.Z * q.Z))));
        return new Vector3(pitch, yaw, roll) * (180f / MathF.PI);
    }

    private static Quaternion FromEulerDegrees(Vector3 degrees)
        => Quaternion.CreateFromYawPitchRoll(degrees.Y * MathF.PI / 180f, degrees.X * MathF.PI / 180f, degrees.Z * MathF.PI / 180f);

    // Every field reads and writes the node's own options, so an edit here or by the gizmo shows at once.
    private void DrawAnchoring(SceneNode node)
    {
        Ui.Section("Follow a game object");
        using (Ui.Form("insp.follow", InspectorLabelWidth))
        {
            Ui.Text("Bone", () => node.FollowOptions.Bone, v => node.FollowOptions = node.FollowOptions with { Bone = string.IsNullOrWhiteSpace(v) ? NoireLib.Helpers.BoneHelper.Root : v.Trim() }, NoireLib.Helpers.BoneHelper.Root, 64,
                "The bone followed, by its skeleton name: n_root, j_kao (head), j_te_r (right hand). An unknown bone falls back to the object's position.");
            Ui.Drag3("Offset", () => node.FollowOptions.Offset, v => node.FollowOptions = node.FollowOptions with { Offset = v }, 0.02f,
                hint: "From the followed point, in its own frame: X right, Y up, Z forward. The gizmo edits it too.");
            Ui.Drag3("Rotation (deg)", () => ToEulerDegrees(node.FollowOptions.Rotation), v => node.FollowOptions = node.FollowOptions with { Rotation = FromEulerDegrees(v) }, 1f,
                hint: "Pitch, yaw, roll applied on top of the followed rotation. The gizmo edits it too.");
            Ui.Toggle("Turn with it", () => node.FollowOptions.FollowRotation, v => node.FollowOptions = node.FollowOptions with { FollowRotation = v },
                "Off, the object keeps its own rotation in the world.");
            Ui.Toggle("Hide when absent", () => node.FollowOptions.HideWhenAbsent, v => node.FollowOptions = node.FollowOptions with { HideWhenAbsent = v },
                "Stops drawing the object while there is nothing to follow.");
            Ui.Value("Following", node.IsFollowing ? "yes" : "no", node.IsFollowing ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);

            Ui.Row("Apply");
            if (Ui.SmallButton("Follow me"))
                node.Follow(static () => NoireLib.NoireService.ObjectTable.LocalPlayer, node.FollowOptions);
            ImGui.SameLine();
            if (Ui.SmallButton("Follow my target"))
                node.Follow(static () => NoireLib.NoireService.TargetManager.Target, node.FollowOptions);
            ImGui.SameLine();
            if (Ui.SmallButton("Stop"))
                node.StopFollowing();
        }
    }

    private void DrawTriggers(SceneNode node)
    {
        Ui.Section("Trigger volume");
        using (Ui.Form("insp.volume", InspectorLabelWidth))
        {
            var volume = node.TriggerVolume ?? new TriggerVolumeOptions { Show = true };
            Ui.Toggle("Enabled", () => node.TriggerVolume != null, v =>
            {
                if (v)
                    SetVolume(node, volume);
                else
                    node.TriggerVolume = null;
            }, "Every field below applies at once while this is on.");
            Ui.Toggle("Fit to the object", () => volume.FitToBounds, v => SetVolume(node, volume with { FitToBounds = v }),
                "The box takes the bounds of the object and of everything under it. Off, it is the size below.");
            using (Ui.Disabled(volume.FitToBounds && node.TryGetWorldBounds(out _)))
            {
                Ui.Drag3("Size", () => volume.Size, v => SetVolume(node, volume with { Size = v }), 0.05f,
                    hint: "Full size of the box in the object's own space.");
                Ui.Drag3("Center", () => volume.Center, v => SetVolume(node, volume with { Center = v }), 0.05f);
            }

            Ui.Drag("Padding (m)", () => volume.Padding, v => SetVolume(node, volume with { Padding = MathF.Max(0f, v) }), 0.02f, 0f, 20f,
                "Extra reach on every side of the box.");
            Ui.Enum("Body", () => volume.Body, v => SetVolume(node, volume with { Body = v }),
                "Dot: the line from the feet to the top of the collision sphere. Capsule: the same line with the sphere's width.");
            Ui.Toggle("Show the box", () => volume.Show, v => SetVolume(node, volume with { Show = v }));
            Ui.Toggle("Hidden by the world", () => volume.Occluded, v => SetVolume(node, volume with { Occluded = v }),
                "Off, the edges show through walls.");
            Ui.Color4("Color", () => volume.Color, v => SetVolume(node, volume with { Color = v }));
            Ui.Color4("Color when inside", () => volume.InsideColor, v => SetVolume(node, volume with { InsideColor = v }));
            Ui.Value("Inside", node.IsInsideTrigger ? "yes" : "no", node.IsInsideTrigger ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);
        }

        Ui.Section("Gaze");
        using (Ui.Form("insp.gaze", InspectorLabelWidth))
        {
            var gaze = node.Gaze ?? new GazeOptions();
            Ui.Toggle("Enabled", () => node.Gaze != null, v =>
            {
                if (v)
                    SetGaze(node, gaze);
                else
                    node.Gaze = null;
            }, "Every field below applies at once while this is on.");
            Ui.Slider("Visible share (%)", () => gaze.VisibleFraction * 100f, v => SetGaze(node, gaze with { VisibleFraction = v / 100f }), 0f, 100f,
                "How much of the object's silhouette has to be visible. At 0 a single pixel is enough.");
            Ui.Enum("Measured against", () => gaze.Measure, v => SetGaze(node, gaze with { Measure = v }),
                "WholeObject: what is off screen counts as hidden, and other Draw3D objects hide it. WholeObjectWorldOnly: only the game hides it. OnScreenPart: only the part on screen counts.");
            Ui.Int("Measure every (frames)", () => gaze.Interval, v => SetGaze(node, gaze with { Interval = Math.Clamp(v, 1, 120) }),
                "Each measure draws the object up to four times.");
            Ui.Value("Visible now", $"{node.VisibleFraction * 100f:F1} %");
            Ui.Value("Looked at", node.IsLookedAt ? "yes" : "no", node.IsLookedAt ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3);
        }

        Ui.Section("Events");
        using (Ui.Form("insp.events", InspectorLabelWidth))
        {
            Ui.Value("Last event", triggerLog.Length > 0 ? triggerLog : "-");
            Ui.Row("Apply");
            if (Ui.SmallButton("Clear triggers"))
                node.ClearTriggers();
        }
    }

    // Editing a field of a trigger that is off turns it on. The callbacks write the last event above.
    private void SetVolume(SceneNode node, TriggerVolumeOptions options)
        => node.OnEnterVolume(() => triggerLog = "walked in", () => triggerLog = "walked out", options);

    private void SetGaze(SceneNode node, GazeOptions options)
        => node.OnGaze(() => triggerLog = "looked at", () => triggerLog = "looked away", options);

    private static void DrawInteraction(SceneNode node)
    {
        Ui.Section("Pointer");
        using (Ui.Form("insp.interaction", InspectorLabelWidth))
        {
            Ui.Toggle("Interactable", () => node.Interactable, v => node.Interactable = v,
                "Off, it is invisible to picking.");
            Ui.Toggle("Draggable", () => node.Draggable, v => node.Draggable = v,
                "A left press begins a drag, which takes the mouse to keep the camera from panning underneath. Implies Interactable.");
            Ui.Toggle("Selectable", () => node.Selectable, v => node.Selectable = v,
                "A left-click routes into the scene selection, attaching the gizmo. Only while 'Select on click' is on.");
            Ui.Value("Hovered", node.IsHovered ? "yes" : "no",
                node.IsHovered ? ImGuiColors.HealerGreen : ImGuiColors.DalamudGrey3,
                "Whether the cursor is over this object right now.");
        }

        Ui.Section("Opt-in shortcuts");
        using (Ui.Form("insp.optin", InspectorLabelWidth))
        {
            Ui.Row("Apply", "MakeSelectable adds hover tint plus click-to-select. MakeInteractable adds hover and click only. ClearHoverHighlight drops the built-in tint.");
            if (Ui.SmallButton("MakeSelectable()"))
                node.MakeSelectable();
            ImGui.SameLine();
            if (Ui.SmallButton("MakeInteractable()"))
                node.MakeInteractable();
            ImGui.SameLine();
            if (Ui.SmallButton("ClearHoverHighlight()"))
                node.ClearHoverHighlight();
        }
    }

    private static void DrawExclusions(SceneNode node)
    {
        Ui.Section("Exclusions");
        Ui.Note("The decal paints the ground normally and the actor simply isn't painted on, cut along their exact stencil "
                + "silhouette. Refreshed each frame on the framework thread. No per-frame plumbing.");
        Ui.Gap();

        if (Ui.Button("Exclude characters, monsters and NPCs", new Vector2(280f * Ui.Scale, 0f)))
            node.ExcludeObjects(static (IGameObject o) => o.ObjectKind is ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc);

        ImGui.SameLine();
        if (Ui.Button("Clear exclusions", new Vector2(160f * Ui.Scale, 0f)))
            node.ClearExclusions();
        if (ImGui.IsItemHovered())
            Ui.Tooltip("The decal paints over everything again, actors included.");

        Ui.Gap();
        Ui.Callout("Needs the character stencil value set correctly (Decals page). That is what identifies an actor's pixels. Default 0x08.");
    }

    private void DrawGameAsset(SpawnedModel model)
    {
        Ui.Mono(model.Path, ImGuiColors.DalamudGrey3);
        Ui.Mono($"{model.Meshes.Length} mesh(es)"
            + (model.PartCount > 1 ? $" in {model.PartCount} parts" : string.Empty)
            + (model.DefaultStain > 0 && StainHelper.TryGet(model.DefaultStain, out var stain) ? $"   default dye {stain.Name}" : string.Empty),
            ImGuiColors.DalamudGrey3);
        Ui.Gap();

        using (Ui.Form("insp.gameasset.select"))
        {
            Ui.Toggle("Select meshes separately", () => !model.Joined, v => model.SetJoined(!v),
                "Off selects and moves the model as one object.");
        }

        Ui.Gap();
        model.Look = gameAssetLook.Draw(model.Look);
    }
}
