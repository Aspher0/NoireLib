using Dalamud.Plugin.Services;
using NoireLib.Draw3D.Im;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace NoireLib.Draw3D.Scene;

// The game draws frame N on a render thread while the game thread computes N+1, and Dalamud's draw callback runs on
// the game thread just before frame N is handed over. A follower read there is the pose frame N is drawn with; a
// follower read on the tick is the pose of the frame before. So: tick moves the triggers, Dalamud's draw samples the
// followers, the render places them from that sample and draws the trigger boxes.
internal static class SceneTickService
{
    private const string DisposeKey = "NoireLib.Draw3D.SceneTickService";
    private const double IdleRenderMs = 250;

    private static readonly object Sync = new();
    private static readonly List<SceneNode> Followers = new();
    private static readonly List<SceneNode> Triggers = new();
    private static readonly List<SceneNode> Scratch = new();
    private static readonly List<SceneNode> RenderScratch = new();
    private static readonly List<SceneNode> DrawScratch = new();
    private static bool hooked;
    private static long lastRenderTicks;

    public static void RegisterFollower(SceneNode node) => Register(Followers, node);

    public static void RegisterTrigger(SceneNode node) => Register(Triggers, node);

    private static void Register(List<SceneNode> list, SceneNode node)
    {
        lock (Sync)
        {
            if (!list.Contains(node))
                list.Add(node);

            if (hooked || !NoireService.IsInitialized())
                return;

            NoireService.Framework.Update += OnUpdate;
            NoireService.PluginInterface.UiBuilder.Draw += OnDraw;
            NoireDraw3D.OnRenderOverlay += OnRenderOverlay;
            hooked = true;
            if (!NoireLibMain.IsRegisteredOnDispose(DisposeKey))
                NoireLibMain.RegisterOnDispose(DisposeKey, Cleanup);
        }
    }

    private static void OnUpdate(IFramework framework)
    {
        // While nothing renders, the tick keeps the followers where their object stands so the triggers still see them.
        if (System.Diagnostics.Stopwatch.GetElapsedTime(Volatile.Read(ref lastRenderTicks)).TotalMilliseconds > IdleRenderMs)
        {
            Snapshot(Followers, Scratch, static n => n.Destroyed || !n.IsFollowing);
            foreach (var node in Scratch)
            {
                try
                {
                    node.FollowNow();
                }
                catch (Exception ex)
                {
                    NoireLogger.LogError(ex, "A node could not follow its game object this tick.", "[Draw3D] ");
                }
            }
        }

        Snapshot(Triggers, Scratch, static n => !n.HasTriggers || (n.Destroyed && !n.IsInsideTrigger && !n.IsLookedAt));
        if (Scratch.Count == 0)
            return;

        var frameId = NoireDraw3D.LastFrameValid ? NoireDraw3D.LastFrame.FrameId : 0;
        foreach (var node in Scratch)
        {
            try
            {
                node.UpdateTriggers(frameId);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "A node's triggers could not be evaluated this tick.", "[Draw3D] ");
            }
        }
    }

    // Game thread, at Present: the frame about to be drawn is final.
    private static void OnDraw()
    {
        Snapshot(Followers, DrawScratch, static n => n.Destroyed || !n.IsFollowing);
        foreach (var node in DrawScratch)
        {
            try
            {
                node.SampleFollow();
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "A node could not read its game object this frame.", "[Draw3D] ");
            }
        }
    }

    // Render thread. Drawn here, the edges stand where the node stands in the frame being rendered.
    private static void OnRenderOverlay(FrameContext frame)
    {
        Volatile.Write(ref lastRenderTicks, System.Diagnostics.Stopwatch.GetTimestamp());
        PlaceFollowers();
        Snapshot(Triggers, RenderScratch, null);
        foreach (var node in RenderScratch)
        {
            if (node.TriggerVolume is not { Show: true } options || node.Destroyed)
                continue;

            Matrix4x4 box;
            lock (Scene3D.GraphLock)
            {
                if (!ScenePickIndex.VisibleInTree(node) || !node.TryGetTriggerBox(out box))
                    continue;
            }

            var style = new ImShapeStyle { Placement = ImShapePlacement.Flat, IgnoreDepth = !options.Occluded, Layer = node.Layer };
            var color = node.IsInsideTrigger ? options.InsideColor : options.Color;
            var edges = TriggerMath.Edges;
            for (var e = 0; e < edges.Length; e += 2)
                NoireDraw3D.Im.DrawLine(TriggerMath.Corner(in box, edges[e]), TriggerMath.Corner(in box, edges[e + 1]), options.LineWidth, color, style);
        }
    }

    // With the game rendering on its own thread the sample is used; rendering on the game thread, the pose is read here.
    private static void PlaceFollowers()
    {
        var onGameThread = NoireService.Framework.IsInFrameworkUpdateThread;
        Snapshot(Followers, RenderScratch, null);
        foreach (var node in RenderScratch)
        {
            if (node.Destroyed || !node.IsFollowing)
                continue;

            try
            {
                if (onGameThread)
                    node.FollowNow();
                else
                    node.PlaceSampledFollow();
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "A node could not follow its game object this frame.", "[Draw3D] ");
            }
        }
    }

    // Render thread. The nodes whose visible share is due a measure this frame.
    public static void CollectGazeNodes(List<SceneNode> into, long frameId)
    {
        lock (Sync)
        {
            foreach (var node in Triggers)
            {
                if (node.Gaze is { } gaze && !node.Destroyed && frameId - node.GazeMeasuredFrame >= Math.Max(1, gaze.Interval))
                    into.Add(node);
            }
        }
    }

    // Drops what no longer needs the tick, then copies the rest out of the lock.
    private static void Snapshot(List<SceneNode> list, List<SceneNode> into, Predicate<SceneNode>? done)
    {
        into.Clear();
        lock (Sync)
        {
            if (done != null)
                list.RemoveAll(done);
            into.AddRange(list);
        }
    }

    private static void Cleanup()
    {
        lock (Sync)
        {
            if (hooked && NoireService.IsInitialized())
            {
                NoireService.Framework.Update -= OnUpdate;
                NoireService.PluginInterface.UiBuilder.Draw -= OnDraw;
                NoireDraw3D.OnRenderOverlay -= OnRenderOverlay;
            }

            hooked = false;
            Followers.Clear();
            Triggers.Clear();
        }
    }
}
