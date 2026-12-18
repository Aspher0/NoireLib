using Dalamud.Game.ClientState.Objects.Types;
using NoireLib.Helpers;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

/// <summary>How a node follows a game object.</summary>
public sealed record FollowOptions
{
    /// <summary>The bone followed, by its name in the skeleton. Falls back to the object's own position while the bone cannot be read.</summary>
    public string Bone { get; init; } = BoneHelper.Root;

    /// <summary>Offset from the followed point, in its own frame: X to its right, Y up, Z forward.</summary>
    public Vector3 Offset { get; init; }

    /// <summary>Rotation applied on top of the followed one, or on its own when <see cref="FollowRotation"/> is off.</summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;

    /// <summary>Whether the node turns with what it follows (default true). Off, it keeps <see cref="Rotation"/> in the world and the offset stays world-aligned.</summary>
    public bool FollowRotation { get; init; } = true;

    /// <summary>Whether the node stops drawing while there is nothing to follow (default true).</summary>
    public bool HideWhenAbsent { get; init; } = true;
}
