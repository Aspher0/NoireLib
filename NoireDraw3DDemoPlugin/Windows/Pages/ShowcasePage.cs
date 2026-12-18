using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using NoireDraw3DDemoPlugin.Remote;
using NoireDraw3DDemoPlugin.Services;
using NoireLib.Draw3D.Enums;
using System;

namespace NoireDraw3DDemoPlugin.Windows.Pages;

/// <summary>
/// The showcase scene page: spawns and clears <see cref="ShowcaseSceneService"/>'s gallery and forwards the gizmo
/// backend and model-import controls to it.
/// </summary>
public sealed class ShowcasePage : IDisposable
{
    private static readonly string[] ImLightChoices = ["Default", "Own", "GameReplay"];

    private readonly ShowcaseSceneService showcase = new();
    private string modelPath = string.Empty;

    internal Draw3DDemoSnapshot GetRemoteSnapshot() => showcase.GetRemoteSnapshot();

    internal void SetRemote(Draw3DDemoRemote remote) => showcase.Remote = remote;

    public void Draw()
    {
        Ui.Section("Scene");
        if (Ui.IconButton(FontAwesomeIcon.Cubes, showcase.IsSpawned ? "Respawn here" : "Spawn here", 150f))
            showcase.Spawn();
        if (ImGui.IsItemHovered())
            Ui.Tooltip("Builds the gallery around where you are standing. Respawning moves it to you.");

        ImGui.SameLine();
        using (Ui.Disabled(!showcase.IsSpawned))
        {
            if (Ui.IconButton(FontAwesomeIcon.TrashAlt, "Clear", 110f))
                showcase.Clear();
        }

        if (!showcase.IsSpawned)
        {
            Ui.Gap();
            Ui.Note("Every primitive, every decal footprint, the material families, a custom pipeline, a textured quad, an "
                    + "RTT portal and the immediate layer, all in one scene, all of it selectable.");
            return;
        }

        ImGui.SameLine();
        Ui.Status(showcase.Status);

        Ui.Section("Stations");
        using (Ui.Form("showcase.stations", 110f))
        {
            Station("North", "Mesh primitives",
                "Box, sphere, cylinder, cone, torus, disc, ring, arrow, sector, an extruded path, and one mesh combining two builders. All Lit. The Lighting page moves them together.");
            Station("South", "Decal footprints",
                "Every decal shape with a constant-thickness rim, cut around characters standing in them. Three additive circles overlap to white.");
            Station("Far south", "Immediate layer",
                "Donut, sweeping pie, orbiting additive orb, spinning line. Redrawn every frame from OnPrepareFrame. There is no node to select.");
            Station("West", "Materials",
                "Additive sphere, a depth-faded quad softening where it meets the ground, and a box on a custom HLSL pipeline pulsing with EyePosTime.w.");
            Station("West, up", "RTT portal",
                "This scene rendered from a second camera above it. The texture only exists after the view's first frame. It starts as a dark placeholder.");
            Station("East", "Depth, textures",
                "A stack of rotated opaque boxes occluding each other through Draw3D's private depth, and a quad stamped with a game icon.");
        }

        if (showcase.Editor is { } editor)
        {
            Ui.Section("Gizmo");
            using (Ui.Form("showcase.gizmo"))
            {
                Ui.Enum("Backend", () => editor.Gizmo.Backend, v => editor.Gizmo.Backend = v,
                    "Native: in-world handles that occlude correctly. ImGuizmo: flat handles, always on top.");
                Ui.Value("Attached to", editor.Selection.Count switch
                {
                    0 => "-",
                    1 => editor.Selection.Primary?.Name ?? "?",
                    var n => $"{n} objects, primary {editor.Selection.Primary?.Name ?? "?"}",
                }, "Click an object in the world; Shift-click to add more.");
            }
        }

        Ui.Section("Immediate shapes");
        using (Ui.Form("showcase.immediate"))
        {
            Ui.Row("Lights", "Default: the donut and the sector follow the Lighting page, the line and the path stay unlit. The additive orb stays a glow.");
            var index = showcase.ImLighting switch
            {
                LightingSource.Own => 1,
                LightingSource.GameReplay => 2,
                _ => 0,
            };

            if (Ui.Combo("##showcase.imlights", ImLightChoices, ref index))
            {
                showcase.ImLighting = index switch
                {
                    1 => LightingSource.Own,
                    2 => LightingSource.GameReplay,
                    _ => null,
                };
            }
        }

        Ui.Section("Path");
        using (Ui.Form("showcase.path"))
        {
            Ui.Enum("Join", () => showcase.PathJoin, v => showcase.PathJoin = v,
                "How the zigzag behind the immediate layer fills its corners.");
            Ui.Enum("Cap", () => showcase.PathCap, v => showcase.PathCap = v,
                "How both ends are finished.");
            Ui.Slider("Width", () => showcase.PathWidth, v => showcase.PathWidth = v, 0.02f, 1.5f);
            Ui.Slider("Miter limit", () => showcase.PathMiterLimit, v => showcase.PathMiterLimit = v, 1f, 12f,
                "A miter corner longer than this many half widths is beveled.");
            Ui.Int("Round segments", () => showcase.PathRoundSegments, v => showcase.PathRoundSegments = Math.Clamp(v, 1, 32),
                "Segments per half turn of a round join or cap.");
            Ui.Slider("Dash length (m)", () => showcase.PathDash, v => showcase.PathDash = v, 0f, 3f,
                "0 is a solid stroke.");
            Ui.Slider("Dash gap (m)", () => showcase.PathDashGap, v => showcase.PathDashGap = v, 0f, 3f,
                "0 uses the dash length.");
            Ui.Slider("Dash speed (m/s)", () => showcase.PathDashSpeed, v => showcase.PathDashSpeed = v, -5f, 5f,
                "How fast the dashes travel along the path.");
            Ui.Toggle("Gradient", () => showcase.PathGradient, v => showcase.PathGradient = v,
                "Colors the path from one end to the other.");
            Ui.Slider("Hidden opacity", () => showcase.PathOccludedAlpha, v => showcase.PathOccludedAlpha = v, 0f, 1f,
                "How much of the path still shows behind walls.");
        }

        Ui.Section("Custom pipeline");
        if (Ui.Button("Register again", new System.Numerics.Vector2(160f * Ui.Scale, 0f)))
            showcase.RegisterPulse(broken: false);
        if (ImGui.IsItemHovered())
            Ui.Tooltip("Replaces the pulse box's pipeline while it draws.");
        ImGui.SameLine();
        if (Ui.Button("Register broken", new System.Numerics.Vector2(160f * Ui.Scale, 0f)))
            showcase.RegisterPulse(broken: true);
        if (ImGui.IsItemHovered())
            Ui.Tooltip("Registers a source that does not compile. RegisterPipeline returns false.");
        if (showcase.PipelineStatus.Length > 0)
        {
            ImGui.SameLine();
            Ui.Status(showcase.PipelineStatus);
        }

        Ui.Section("Model");
        using (Ui.Form("showcase.model"))
        {
            Ui.Text("glTF / glb", () => modelPath, v => modelPath = v, @"Absolute path", 512,
                "Blender: File > Export > glTF 2.0. Base colour and textures import; PBR maps, skins and animations are skipped and logged. Surrounding quotes are stripped.");
        }

        if (Ui.IconButton(FontAwesomeIcon.FileImport, "Load", 110f))
            showcase.SpawnModel(modelPath);
    }

    private static void Station(string where, string what, string detail)
    {
        Ui.Row(where);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(what);
        Ui.HelpMarker(detail);
    }

    public void Dispose() => showcase.Dispose();
}
