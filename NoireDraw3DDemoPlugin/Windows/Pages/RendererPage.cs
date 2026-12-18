using NoireLib.Draw3D;

namespace NoireDraw3DDemoPlugin.Windows.Pages;

internal sealed class RendererPage
{
    private readonly DemoShell shell;

    public RendererPage(DemoShell shell) => this.shell = shell;

    public void Draw()
    {
        Ui.Section("Layer");
        using (Ui.Form("renderer.layer"))
        {
            Ui.Toggle("Enabled", static () => NoireDraw3D.Enabled, static v => NoireDraw3D.Enabled = v,
                "Master switch. Turning it back on re-arms the renderer after a fault.");
            Ui.Slider("Opacity", static () => NoireDraw3D.LayerOpacity, static v => NoireDraw3D.LayerOpacity = v, 0f, 1f,
                "Applied to the whole finished layer at composite time, over whatever each material already does.");
        }

        Ui.Section("World occlusion");
        using (Ui.Form("renderer.occlusion"))
        {
            Ui.Enum("Translucent surfaces", static () => NoireDraw3D.TranslucentOcclusion, static v => NoireDraw3D.TranslucentOcclusion = v,
                "SeeThrough: only opaque geometry occludes, so content under water shows from above. Occlude: water and later surfaces hide content like walls. Materials can override it.");
        }

        Ui.Section("UI hidden");
        using (Ui.Form("renderer.uihidden"))
        {
            Ui.Toggle("Keep 3D layer", static () => NoireDraw3D.KeepDrawingWhenUiHidden, static v => NoireDraw3D.KeepDrawingWhenUiHidden = v,
                "Keep rendering while the game UI is hidden (HUD hotkey, cutscene, gpose).");
            Ui.Toggle("Keep this window", () => shell.KeepWindowWhenUiHidden, v => shell.KeepWindowWhenUiHidden = v,
                "Keep this window open while the game UI is hidden. Independent of the layer.");
        }

        Ui.Section("Performance");
        using (Ui.Form("renderer.performance"))
        {
            Ui.Toggle("Batched object constants", static () => NoireDraw3D.Performance.BatchedObjectConstants, static v => NoireDraw3D.Performance.BatchedObjectConstants = v,
                "A/B experiment. Single draws ride the instanced route, and the object constant buffer re-uploads only when material params change. Compare fps and the Diagnostics page's objectCb counter in a heavy scene.");
            Ui.Toggle("Pick broad phase", static () => NoireDraw3D.Performance.PickBroadPhase, static v => NoireDraw3D.Performance.PickBroadPhase = v,
                "Hover picking walks a per-scene tree. Off tests every node. Compare Last pick on the Diagnostics page.");
            Ui.Toggle("Occlusion culling", static () => NoireDraw3D.Performance.OcclusionCulling, static v => NoireDraw3D.Performance.OcclusionCulling = v,
                "Stops drawing objects culled as one (imported models) while the game world fully hides them. Watch Occluded groups on the Diagnostics page.");
            Ui.Slider("Occlusion margin (deg)", static () => NoireDraw3D.Performance.OcclusionMarginDegrees, static v => NoireDraw3D.Performance.OcclusionMarginDegrees = v, 0f, 30f,
                "How far past the object the tested box reaches, as an angle from the camera. Raise it if an object shows late on a fast camera turn.");
            Ui.Slider("Occlusion margin (m)", static () => NoireDraw3D.Performance.OcclusionMarginMeters, static v => NoireDraw3D.Performance.OcclusionMarginMeters = v, 0f, 5f,
                "A fixed reach added on every side of the tested box.");
            Ui.Slider("Min screen size (px)", static () => NoireDraw3D.Performance.MinScreenPixels, static v => NoireDraw3D.Performance.MinScreenPixels = v, 0f, 32f,
                "Meshes smaller than this on screen stop drawing. 0 is off.");
            Ui.Slider("Max draw distance (m)", static () => NoireDraw3D.Performance.MaxDrawDistance, static v => NoireDraw3D.Performance.MaxDrawDistance = v, 0f, 500f,
                "Meshes further than this stop drawing. 0 is unlimited.");
            Ui.Toggle("Level of detail", static () => NoireDraw3D.Performance.Lod, static v => NoireDraw3D.Performance.Lod = v,
                "Draws the coarser levels of models imported with Generate LODs.");
        }

        Ui.Section("Debug draw");
        using (Ui.Form("renderer.debug"))
        {
            Ui.Toggle("Wireframe", static () => NoireDraw3D.Diagnostics.Wireframe, static v => NoireDraw3D.Diagnostics.Wireframe = v,
                "Draws geometry as wireframe. Decals still trace their painted outline.");
            Ui.Toggle("Decal outlines", static () => NoireDraw3D.Diagnostics.DecalShapeOutlines, static v => NoireDraw3D.Diagnostics.DecalShapeOutlines = v,
                "Traces what every decal paints. Always on while wireframe is.");
            Ui.Toggle("Decal volume boxes", static () => NoireDraw3D.Diagnostics.DecalVolumeOutlines, static v => NoireDraw3D.Diagnostics.DecalVolumeOutlines = v,
                "Draws every decal's projection box, the limit of what it can paint.");
        }
    }
}
