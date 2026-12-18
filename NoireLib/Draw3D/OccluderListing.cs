using Dalamud.Game.ClientState.Objects.Types;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D;

/// <summary>What the objects a filter lists do to the content behind them.</summary>
public enum OccluderListing
{
    /// <summary>The listed objects hide the content, whatever <see cref="OcclusionFilter.World"/> and <see cref="OcclusionFilter.Characters"/> say.</summary>
    Hide = 0,

    /// <summary>The content shows through the listed objects.</summary>
    ShowThrough = 1,
}
