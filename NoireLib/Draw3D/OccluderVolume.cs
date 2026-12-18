using Dalamud.Game.ClientState.Objects.Types;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D;

/// <summary>A box or an upright cylinder in the world, naming the surfaces inside it as one occluder.</summary>
/// <param name="Center">World-space centre.</param>
/// <param name="HalfExtents">Half size per axis. A cylinder reads X as its radius and Y as its half height.</param>
/// <param name="Cylinder">Whether the volume is an upright cylinder instead of an axis-aligned box.</param>
/// <param name="CharacterOnly">Whether only the pixels the game marks as a character count, which leaves out the ground the volume also covers.</param>
public readonly record struct OccluderVolume(Vector3 Center, Vector3 HalfExtents, bool Cylinder = false, bool CharacterOnly = false);
