using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

// Framework tick, where the object table and the collision world are safe to walk.
internal static class OcclusionFilterService
{
    private const string DisposeKey = "NoireLib.Draw3D.OcclusionFilterService";
    private const long ColliderRefreshMs = 500;
    private const long IdleFramesBeforeForget = 600;

    private static readonly object Sync = new();
    private static readonly List<OcclusionFilter> Filters = new();
    private static readonly List<OcclusionFilter> Scratch = new();
    private static readonly List<(float Distance, OccluderVolume Volume)> Candidates = new();
    private static readonly List<ColliderInfo> Colliders = new();
    private static bool hooked;

    // Any thread. A filter with nothing to evaluate needs no tick.
    public static void Register(OcclusionFilter filter)
    {
        if (!filter.NeedsRefresh)
            return;

        lock (Sync)
        {
            if (!Filters.Contains(filter))
                Filters.Add(filter);
            EnsureHooked();
        }
    }

    private static void EnsureHooked()
    {
        if (hooked || !NoireService.IsInitialized())
            return;

        NoireService.Framework.Update += OnUpdate;
        hooked = true;

        if (!NoireLibMain.IsRegisteredOnDispose(DisposeKey))
            NoireLibMain.RegisterOnDispose(DisposeKey, Cleanup);
    }

    private static void OnUpdate(IFramework framework)
    {
        lock (Sync)
        {
            if (Filters.Count == 0)
                return;

            Scratch.Clear();
            Scratch.AddRange(Filters);
        }

        if (!NoireDraw3D.LastFrameValid)
            return;

        var frame = NoireDraw3D.LastFrame;
        var now = Environment.TickCount64;
        foreach (var filter in Scratch)
        {
            // Nothing has drawn with it for a while. The next draw registers it again.
            if (frame.FrameId - filter.LastDrawnFrame > IdleFramesBeforeForget)
            {
                lock (Sync)
                    Filters.Remove(filter);
                continue;
            }

            try
            {
                Refresh(filter, frame.EyePos, now);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "An occlusion filter's predicate threw. Its listed objects are left out this tick.", "[Draw3D] ");
            }
        }
    }

    private static void Refresh(OcclusionFilter filter, Vector3 eye, long now)
    {
        Candidates.Clear();
        var range = MathF.Max(1f, filter.Range);

        if (filter.Volumes is { } fixedVolumes)
        {
            foreach (var volume in fixedVolumes)
                Candidates.Add((Vector3.Distance(volume.Center, eye), volume));
        }

        if (filter.Objects is { } objects)
        {
            foreach (var obj in NoireService.ObjectTable)
            {
                if (obj == null || Vector3.Distance(obj.Position, eye) > range || !objects(obj))
                    continue;

                var volume = VolumeOf(obj, filter.Padding);
                Candidates.Add((Vector3.Distance(volume.Center, eye), volume));
            }
        }

        if (filter.Colliders is { } colliders)
        {
            if (now - filter.LastColliderRefreshTick >= ColliderRefreshMs && GameCollisionHelper.Available)
            {
                filter.LastColliderRefreshTick = now;
                filter.ColliderVolumes = CollectColliders(colliders, eye, range, filter.Padding);
            }

            foreach (var volume in filter.ColliderVolumes)
                Candidates.Add((Vector3.Distance(volume.Center, eye), volume));
        }

        Candidates.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        var kept = new OccluderVolume[Math.Min(Candidates.Count, OcclusionFilter.MaxVolumes)];
        for (var i = 0; i < kept.Length; i++)
            kept[i] = Candidates[i].Volume;
        filter.Publish(kept);
    }

    // An upright cylinder around the object. A character is cut along the game's own silhouette of it.
    internal static OccluderVolume VolumeOf(IGameObject obj, float padding)
    {
        var radius = (obj.HitboxRadius > 0f ? obj.HitboxRadius : 0.5f) + 0.8f + padding;
        var character = obj is ICharacter;
        var halfHeight = character ? 3f + radius : MathF.Max(1.5f, radius);
        var center = obj.Position + new Vector3(0f, character ? halfHeight - 1f : 0f, 0f);
        return new OccluderVolume(center, new Vector3(radius, halfHeight, radius), Cylinder: true, CharacterOnly: character);
    }

    private static OccluderVolume[] CollectColliders(Func<ColliderInfo, bool> predicate, Vector3 eye, float range, float padding)
    {
        Colliders.Clear();
        GameCollisionHelper.Collect(eye, range, Colliders, limit: 2048);

        var list = new List<OccluderVolume>();
        foreach (var collider in Colliders)
        {
            if (!predicate(collider))
                continue;

            var half = ((collider.Max - collider.Min) * 0.5f) + new Vector3(padding);
            list.Add(new OccluderVolume((collider.Min + collider.Max) * 0.5f, half));
        }

        Colliders.Clear();
        return list.ToArray();
    }

    private static void Cleanup()
    {
        lock (Sync)
        {
            if (hooked && NoireService.IsInitialized())
                NoireService.Framework.Update -= OnUpdate;
            hooked = false;
            Filters.Clear();
        }
    }
}
