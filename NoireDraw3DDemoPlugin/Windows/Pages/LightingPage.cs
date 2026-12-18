using Dalamud.Bindings.ImGui;
using NoireDraw3DDemoPlugin.Services;
using NoireLib.Draw3D;
using System;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Windows.Pages;

// Unlit, textured and decal materials ignore all of it.
internal sealed class LightingPage : IDisposable
{
    private readonly GameLightTwinService twin = new();

    public void Draw()
    {
        var light = NoireDraw3D.Lighting;

        Ui.Section("Source");
        using (Ui.Form("lighting.source"))
        {
            Ui.Enum("Draw3D objects", () => light.Source, v => light.Source = v,
                "Lit, glTF and decal materials that do not choose. Own: the light below. GameReplay: the game's lighting replayed in Draw3D's pass. GameGBuffer: drawn into the game's G-buffer, opaque Lit meshes only.");
            Ui.Enum("Game assets", () => light.GameAssetSource, v => light.GameAssetSource = v,
                "Materials loaded from the game's archives that do not choose.");
        }

        Ui.Section("Game lights");
        using (Ui.Form("lighting.shadows"))
        {
            Ui.Enum("Shadows", () => NoireDraw3D.LightShadowRule, v => NoireDraw3D.LightShadowRule = DemoConfig.Instance.LightShadowRule = v,
                "Which Draw3D lights keep their shadow. EveryLight: all that cast one. LikeTheGame: the game's rule for its lamps.");
        }

        Ui.Note("Left of each pair: GameReplay. Right: GameGBuffer.");
        Ui.Gap();
        using (Ui.Form("lighting.twin"))
        {
            Ui.Color4("Color", () => twin.Color, v => twin.Color = v);
        }

        if (Ui.Button(twin.IsOn ? "Respawn pairs" : "Spawn pairs", new Vector2(160f * Ui.Scale, 0f)))
            twin.Spawn();

        if (twin.IsOn)
        {
            ImGui.SameLine();
            if (Ui.Button("Clear pairs", new Vector2(120f * Ui.Scale, 0f)))
                twin.Clear();
        }

        Ui.Gap();
        Ui.Status(NoireDraw3D.Stats.GameLighting);

        Ui.Section("Ambient");
        Ui.Note("Lit materials on their own light. Spawn a lit primitive before expecting to see anything move.");
        Ui.Gap();

        using (Ui.Form("lighting.ambient"))
        {
            Ui.Color3("Color", () => light.AmbientColor, v => light.AmbientColor = v,
                "Reaches every surface regardless of facing. This is what fills the shadowed side.");
            Ui.Slider("Intensity", () => light.AmbientIntensity, v => light.AmbientIntensity = v, 0f, 1f,
                "At 0, a surface facing away from the light goes black.");
        }

        Ui.Section("Directional");
        using (Ui.Form("lighting.directional"))
        {
            Ui.Slider3("Direction", () => light.LightDirection, v => light.LightDirection = v, -1f, 1f,
                "Direction toward the source, normalized on upload. +Y is lit from above.");
            Ui.Color3("Color", () => light.LightColor, v => light.LightColor = v);
            Ui.Slider("Intensity", () => light.LightIntensity, v => light.LightIntensity = v, 0f, 2f,
                "Above 1 over-brightens the facing side deliberately.");
        }
    }

    public void Dispose() => twin.Dispose();
}
