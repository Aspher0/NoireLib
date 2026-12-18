namespace NoireLib.Draw3D.Enums;

/// <summary>Which lights shade a Draw3D material, and where.</summary>
public enum LightingSource
{
    /// <summary>The fixed light of <see cref="Draw3DLighting"/>.</summary>
    Own = 0,

    /// <summary>
    /// The game's own lighting replayed in Draw3D's pass: its lights, shadows, ambient, reflections, fog and tone curve,
    /// with outlines, fades, transparency and occlusion modes kept.
    /// </summary>
    GameReplay = 1,

    /// <summary>
    /// Drawn into the game's own G-buffer and lit as the game's geometry. Opaque meshes only, without Draw3D's per-pixel
    /// effects. Meant for assets loaded from the game; anything else falls back to <see cref="GameReplay"/>.
    /// </summary>
    GameGBuffer = 2,
}
