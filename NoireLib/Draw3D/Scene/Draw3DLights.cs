using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

/// <summary>Lights in the world, drawn by the game's own light shader.</summary>
public static class Draw3DLights
{
    /// <summary>Adds a point light to the scene.</summary>
    /// <param name="scene">The target scene.</param>
    /// <param name="position">Where it shines from, in the world.</param>
    /// <param name="light">The light, or null for a white light of intensity 1 reaching 5 metres.</param>
    /// <param name="name">Optional name for the node.</param>
    /// <returns>The node carrying the light. Moving the node moves the light; <see cref="SceneNode.Light"/> changes it.</returns>
    public static SceneNode AddLight(this Scene3D scene, Vector3 position, SceneLight? light = null, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        return scene.CreateNode(name ?? "Light").At(position).SetLight(light ?? new SceneLight());
    }
}
