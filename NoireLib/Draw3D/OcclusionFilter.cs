using Dalamud.Game.ClientState.Objects.Types;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D;

/// <summary>
/// Chooses which game surfaces may hide Draw3D content. The game's depth carries no identity, so listed objects are
/// recognised by where they stand: a surface inside a listed volume belongs to it.
/// </summary>
public sealed class OcclusionFilter
{
    /// <summary>The most volumes one filter carries to the GPU. The nearest to the camera win.</summary>
    public const int MaxVolumes = 32;

    private static readonly OccluderVolume[] None = Array.Empty<OccluderVolume>();

    // Swapped whole by the refresh on the framework thread, read by the render thread.
    private volatile OccluderVolume[] resolved = None;

    /// <summary>Whether terrain, buildings, furniture and every other surface that is not a character hides the content (default true).</summary>
    public bool World { get; init; } = true;

    /// <summary>Whether characters hide the content (default true).</summary>
    public bool Characters { get; init; } = true;

    /// <summary>What the listed objects do, overriding <see cref="World"/> and <see cref="Characters"/> for their own surfaces.</summary>
    public OccluderListing Listed { get; init; } = OccluderListing.Hide;

    /// <summary>Lists game objects: players, monsters, NPCs, minions, event objects. Evaluated every framework tick.</summary>
    public Func<IGameObject, bool>? Objects { get; init; }

    /// <summary>Lists pieces of the loaded world by their collider: terrain, buildings, housing furniture. Evaluated twice a second.</summary>
    public Func<ColliderInfo, bool>? Colliders { get; init; }

    /// <summary>Lists fixed volumes.</summary>
    public IReadOnlyList<OccluderVolume>? Volumes { get; init; }

    /// <summary>How far from the camera objects and colliders are looked for, in world units (default 80).</summary>
    public float Range { get; init; } = 80f;

    /// <summary>Extra reach added around each listed object, in world units (default 0.3).</summary>
    public float Padding { get; init; } = 0.3f;

    /// <summary>Only the listed game objects hide the content. It shows through everything else.</summary>
    /// <param name="objects">Returns true for the objects that hide the content.</param>
    /// <returns>The filter.</returns>
    public static OcclusionFilter OnlyBehind(Func<IGameObject, bool> objects)
        => new() { World = false, Characters = false, Listed = OccluderListing.Hide, Objects = objects };

    /// <summary>Everything hides the content except the listed game objects.</summary>
    /// <param name="objects">Returns true for the objects the content shows through.</param>
    /// <returns>The filter.</returns>
    public static OcclusionFilter ThroughObjects(Func<IGameObject, bool> objects)
        => new() { Listed = OccluderListing.ShowThrough, Objects = objects };

    /// <summary>Everything hides the content except the listed pieces of the world.</summary>
    /// <param name="colliders">Returns true for the colliders the content shows through.</param>
    /// <returns>The filter.</returns>
    public static OcclusionFilter ThroughWorld(Func<ColliderInfo, bool> colliders)
        => new() { Listed = OccluderListing.ShowThrough, Colliders = colliders };

    /// <summary>The content shows through the world and hides behind characters only.</summary>
    public static OcclusionFilter OnlyBehindCharacters { get; } = new() { World = false, Characters = true };

    /// <summary>The content shows through characters and hides behind the world only.</summary>
    public static OcclusionFilter OnlyBehindWorld { get; } = new() { World = true, Characters = false };

    internal bool NeedsRefresh => Objects != null || Colliders != null;

    internal bool ShowsThroughSomething => !World || !Characters || Listed == OccluderListing.ShowThrough;

    internal long LastDrawnFrame;

    internal long LastColliderRefreshTick;

    internal OccluderVolume[] ColliderVolumes = None;

    internal OccluderVolume[] Resolved => NeedsRefresh ? resolved : FixedVolumes();

    internal void Publish(OccluderVolume[] volumes) => resolved = volumes;

    private OccluderVolume[]? fixedCache;

    private OccluderVolume[] FixedVolumes()
    {
        if (fixedCache != null)
            return fixedCache;

        var source = Volumes;
        if (source == null || source.Count == 0)
            return fixedCache = None;

        var copy = new OccluderVolume[Math.Min(source.Count, MaxVolumes)];
        for (var i = 0; i < copy.Length; i++)
            copy[i] = source[i];
        return fixedCache = copy;
    }
}
