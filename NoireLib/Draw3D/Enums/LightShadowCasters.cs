using System;

namespace NoireLib.Draw3D.Enums;

/// <summary>
/// What casts a Draw3D light's shadow. The game's own lamps choose the world and the characters apart, each lamp with its
/// own pair of switches; <see cref="All"/> shades with everything.
/// </summary>
[Flags]
public enum LightShadowCasters
{
    /// <summary>Nothing casts: the light shines without a shadow.</summary>
    None = 0,

    /// <summary>The game's background objects: walls, furniture, props.</summary>
    World = 1 << 0,

    /// <summary>The game's characters: players, NPCs, mounts and minions.</summary>
    Characters = 1 << 1,

    /// <summary>Draw3D's own objects whose material casts shadows.</summary>
    Objects = 1 << 2,

    /// <summary>The world, the characters and Draw3D's objects. The default.</summary>
    All = World | Characters | Objects,
}
