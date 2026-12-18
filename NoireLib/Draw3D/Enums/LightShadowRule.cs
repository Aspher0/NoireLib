namespace NoireLib.Draw3D.Enums;

/// <summary>Which Draw3D lights keep their shadow in a frame.</summary>
public enum LightShadowRule
{
    /// <summary>Every light with <see cref="Scene.SceneLight.CastShadows"/> on has its shadow. The default.</summary>
    EveryLight,

    /// <summary>
    /// The game's own rule for its lamps. A light needs its brightest colour channel times its intensity above 0.3, and
    /// the lights are ranked by their distance from the player: the nearest 20 within 200 metres keep a shadow, and the
    /// characters cast only for those within 75 metres, up to the count the game's graphics settings allow (8, 14 or 20).
    /// </summary>
    LikeTheGame,
}
