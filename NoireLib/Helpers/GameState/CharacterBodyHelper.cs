namespace NoireLib.Helpers;

/// <summary>
/// The body the client moves a character with: a collision sphere carried above the feet, the same for every race.
/// Read from the client's movement code, where the sphere of radius 0.5 spans 0.51 to 1.51 above the ground.
/// </summary>
public static class CharacterBodyHelper
{
    /// <summary>Radius of the collision sphere, in world units.</summary>
    public const float Radius = 0.5f;

    /// <summary>Height of the top of the collision sphere above the feet, in world units.</summary>
    public const float Height = 1.51f;
}
