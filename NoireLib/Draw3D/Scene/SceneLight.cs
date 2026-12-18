using NoireLib.Draw3D.Enums;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

/// <summary>
/// A point light a <see cref="SceneNode"/> carries, at the node's position. The game's own light shader draws it, so it
/// lights the world, the characters and the Draw3D objects lit by the game as the game's lamps do.
/// </summary>
public sealed class SceneLight
{
    private float intensity = 1f;
    private float range = 5f;
    private float specular = 1f;

    /// <summary>The light's colour, linear RGB. Default white.</summary>
    public Vector3 Color { get; set; } = Vector3.One;

    /// <summary>The colour's strength one metre away. It falls off with the square of the distance. Default 1.</summary>
    public float Intensity
    {
        get => intensity;
        set => intensity = Math.Max(0f, value);
    }

    /// <summary>Metres past which the light reaches nothing. Default 5.</summary>
    public float Range
    {
        get => range;
        set => range = Math.Max(MinRange, value);
    }

    /// <summary>How much the light shines on glossy surfaces, 0 for none. Default 1.</summary>
    public float Specular
    {
        get => specular;
        set => specular = Math.Max(0f, value);
    }

    /// <summary>Whether the light has a shadow, cast by <see cref="ShadowCasters"/>. Default true.</summary>
    public bool CastShadows { get; set; } = true;

    /// <summary>
    /// What casts the shadow when <see cref="CastShadows"/> is on. Default <see cref="LightShadowCasters.All"/>. The game's
    /// lamps cast the world's shadow, the characters' or both, each its own way: <see cref="LightShadowCasters.World"/> or
    /// <see cref="LightShadowCasters.Characters"/> alone shades like such a lamp.
    /// </summary>
    public LightShadowCasters ShadowCasters { get; set; } = LightShadowCasters.All;

    /// <summary>The shortest range a light keeps.</summary>
    public const float MinRange = 0.05f;
}
