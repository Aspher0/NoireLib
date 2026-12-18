using Dalamud.Game.ClientState.Objects.Types;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

/// <summary>An invisible box carried by a node, raising callbacks when a character walks into it and out of it.</summary>
public sealed record TriggerVolumeOptions
{
    /// <summary>Whether the box takes the bounds of the node's mesh and of every mesh under it (default true). Off, it is <see cref="Size"/> around <see cref="Center"/>.</summary>
    public bool FitToBounds { get; init; } = true;

    /// <summary>Full size of the box in the node's local space, scaled and turned with the node. Ignored with <see cref="FitToBounds"/> while the node has a mesh.</summary>
    public Vector3 Size { get; init; } = Vector3.One;

    /// <summary>Centre of the box in the node's local space. Ignored with <see cref="FitToBounds"/> while the node has a mesh.</summary>
    public Vector3 Center { get; init; }

    /// <summary>Extra reach added on every side of the box, in world units.</summary>
    public float Padding { get; init; }

    /// <summary>What of the character has to be inside.</summary>
    public TriggerBody Body { get; init; } = TriggerBody.Capsule;

    /// <summary>Returns the character watched, null for the local player.</summary>
    public Func<IGameObject?>? Subject { get; init; }

    /// <summary>Whether the box is drawn, as its twelve edges.</summary>
    public bool Show { get; init; }

    /// <summary>Edge color while nothing is inside, in straight alpha.</summary>
    public Vector4 Color { get; init; } = new(0.35f, 0.85f, 1f, 0.9f);

    /// <summary>Edge color while the character is inside, in straight alpha.</summary>
    public Vector4 InsideColor { get; init; } = new(1f, 0.75f, 0.2f, 1f);

    /// <summary>Edge width in world units.</summary>
    public float LineWidth { get; init; } = 0.04f;

    /// <summary>Whether the game world hides the drawn edges (default false, they show through it).</summary>
    public bool Occluded { get; init; }
}
