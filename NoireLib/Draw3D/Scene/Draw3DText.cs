using NoireLib.Draw3D.Text;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

/// <summary>Text in the world: standing where it is put, or flying off and fading as a damage number does.</summary>
public static class Draw3DText
{
    /// <summary>Adds a text to the scene.</summary>
    /// <param name="scene">The target scene.</param>
    /// <param name="text">The text. Lines break on a line feed.</param>
    /// <param name="position">Where it stands, in the world.</param>
    /// <param name="style">How it looks, or null for white text outlined in black, facing the camera.</param>
    /// <param name="name">Optional name for the node.</param>
    /// <returns>The node carrying the text. Its <see cref="SceneNode.Text"/> and <see cref="SceneNode.TextStyle"/> change it.</returns>
    public static SceneNode AddText(this Scene3D scene, string text, Vector3 position, WorldTextStyle? style = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(text);
        return scene.CreateNode(name ?? "Text").At(position).SetText(text, style ?? new WorldTextStyle());
    }

    /// <summary>Spawns a text that flies off, fades and removes itself.</summary>
    /// <param name="scene">The target scene.</param>
    /// <param name="text">The text.</param>
    /// <param name="position">Where it appears, in the world.</param>
    /// <param name="options">How it looks, moves and how long it lives, or null for a short rise.</param>
    /// <returns>The node carrying the text, destroyed at the end of its life.</returns>
    public static SceneNode SpawnFlyText(this Scene3D scene, string text, Vector3 position, FlyTextOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(text);

        var fly = options ?? new FlyTextOptions();
        var node = scene.CreateNode("FlyText").At(position);
        node.FlyOrigin = position;
        node.Fly = fly;
        return node.SetText(text, fly.Style);
    }
}
