using NoireLib.Draw3D.Enums;
using System.Numerics;

namespace NoireLib.Draw3D;

/// <summary>
/// The lighting of Draw3D materials: which lights shade those that do not choose for themselves, and the parameters of
/// Draw3D's own half-Lambert light.
/// </summary>
public sealed class Draw3DLighting
{
    /// <summary>Gets or sets the lights of <see cref="Materials.MaterialDomain.Lit"/>, glTF materials and decals that do not choose.</summary>
    public LightingSource Source { get; set; } = LightingSource.GameReplay;

    /// <summary>Gets or sets the lights of materials loaded from the game's archives that do not choose.</summary>
    public LightingSource GameAssetSource { get; set; } = LightingSource.GameGBuffer;

    /// <summary>Gets or sets the ambient light color.</summary>
    public Vector3 AmbientColor { get; set; } = new(1f, 1f, 1f);

    /// <summary>Gets or sets the ambient light intensity, typically 0 to 1.</summary>
    public float AmbientIntensity { get; set; } = 0.45f;

    /// <summary>Gets or sets the direction <b>toward</b> the light source, normalized at upload.</summary>
    public Vector3 LightDirection { get; set; } = new(0.35f, 0.8f, 0.25f);

    /// <summary>Gets or sets the directional light color.</summary>
    public Vector3 LightColor { get; set; } = new(1f, 1f, 1f);

    /// <summary>Gets or sets the directional light intensity, typically 0 to 1.</summary>
    public float LightIntensity { get; set; } = 0.75f;
}
