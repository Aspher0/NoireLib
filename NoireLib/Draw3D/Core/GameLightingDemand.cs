using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System.Collections.Generic;

namespace NoireLib.Draw3D.Core;

internal static class GameLightingDemand
{
    internal static bool RequiresCapture(
        IReadOnlyList<Scene3D> scenes, bool gameLighting, bool replayRequested, bool immediatePending, bool queuedLights, bool shadowProbe)
    {
        if (!gameLighting)
            return false;
        if (replayRequested || immediatePending || queuedLights || shadowProbe)
            return true;
        if (scenes.Count == 0)
            return false;

        lock (Scene3D.GraphLock)
        {
            for (var i = 0; i < scenes.Count; i++)
            {
                var scene = scenes[i];
                if (scene.IsDisposed)
                    continue;
                // Even hidden scenes can submit immediate work from a prepare callback.
                if (scene.HasFramePreparers)
                    return true;
                if (!scene.Visible)
                    continue;

                foreach (var root in scene.Roots)
                {
                    if (UsesGameLighting(root))
                        return true;
                }
            }
        }

        return false;
    }

    private static bool UsesGameLighting(SceneNode node)
    {
        if (!node.Visible || node.IsDestroyed)
            return false;
        if (node.Light != null)
            return true;
        if (node.Renderer is { Mesh: { IsDisposed: false, IndexCount: > 0 } } renderer
            && MaterialData.TryFrom(renderer.Material, out var data) && UsesGameLighting(in data))
            return true;

        foreach (var child in node.Children)
        {
            if (UsesGameLighting(child))
                return true;
        }

        return false;
    }

    internal static bool UsesGameLighting(in MaterialData data)
        => ScenePass.WantsGameLight(in data) || ScenePass.WantsDecalReplay(in data);

    internal static bool KeepRecording(ref int idleFrames, bool wasRecording, bool requested, int graceFrames)
    {
        if (requested)
        {
            idleFrames = 0;
            return true;
        }

        return wasRecording && ++idleFrames <= graceFrames;
    }
}
