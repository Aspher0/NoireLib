using NoireDraw3DDemoPlugin.Models;
using NoireDraw3DDemoPlugin.Services;
using NoireLib.Helpers;
using NoireLib.UI;
using System;
using System.Collections.Generic;

namespace NoireDraw3DDemoPlugin.Windows.Pages;

// The look rows of a game asset: the next spawn's on the Game Assets page, a spawned object's own in the inspector.
internal sealed class GameAssetLookEditor
{
    private readonly string id;
    private NoireComboBox<GameStain>? stainCombo;

    public GameAssetLookEditor(string id) => this.id = id;

    public GameAssetLook Draw(GameAssetLook look)
    {
        var current = look;
        using (Ui.Form(id))
        {
            Ui.Toggle("Use game materials", () => current.UseGameMaterials, v => current = current with { UseGameMaterials = v },
                "Resolves each piece's material and textures at spawn. Off draws everything with the flat tint.");
            Ui.Enum<GameAssetService.Shading>("Shading", () => current.Shade, v => current = current with { Shade = v },
                "Game matches the game's shading. Diffuse variants multiply the diffuse constant everywhere. Unlit draws the raw texture.");
            Ui.Toggle("Apply a dye color", () => current.OverrideDye, v => current = current with { OverrideDye = v },
                "Off renders the item as an undyed placement shows in game.");
            DrawStainPicker(ref current);
            Ui.Color3("Dye color", () => current.Dye, v => current = current with { Dye = v },
                "Applied to the dyeable area while the toggle above is on.");
            Ui.Toggle("Ignore this renderer's light", () => current.IgnoreSceneLight, v => current = current with { IgnoreSceneLight = v },
                "Removes this renderer's lighting from Game shading.");
            Ui.Slider("Dye reference", () => current.DyeReference, v => current = current with { DyeReference = v }, 0f, 1f,
                "0 multiplies the authored color by the dye, as the game does. Above 0 divides the area by that value first.");
            Ui.Slider("Normal strength", () => current.NormalStrength, v => current = current with { NormalStrength = v }, 0f, 2f,
                "1 is the authored strength. 0 disables the normal map.");
            Ui.Slider("Specular strength", () => current.SpecularStrength, v => current = current with { SpecularStrength = v }, 0f, 2f,
                "0 is matte, as the game's furniture.");
            Ui.Color4("Tint", () => current.Tint, v => current = current with { Tint = v },
                "Multiplied over the texture. White leaves it untouched.");
        }

        return current;
    }

    private void DrawStainPicker(ref GameAssetLook current)
    {
        if (stainCombo is null)
        {
            var all = new List<GameStain>(StainHelper.All(housingOnly: true));
            all.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
            stainCombo = new NoireComboBox<GameStain>($"{id}.stain", all,
                stain => stain.Name.Length > 0 ? stain.Name : $"Dye {stain.Id}");
            stainCombo.FilterEnabled = true;
            stainCombo.PreviewPlaceholder = "Pick a dye...";
        }

        Ui.Row("Dye", "The game's housing dyes. Picking one sets the dye color to its exact value.");

        if (stainCombo.Draw() && stainCombo.SelectedItem is { Id: > 0 } picked)
            current = current with { Dye = picked.Color, OverrideDye = true };
    }
}
