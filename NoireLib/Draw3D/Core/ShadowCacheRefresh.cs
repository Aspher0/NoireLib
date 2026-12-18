using System;
using System.Collections.Generic;
using System.Numerics;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;
using RenderLightFlags = FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightFlags;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;

namespace NoireLib.Draw3D.Core;

// Makes the game redraw the cached shadow maps of the lights near a caster that moved, appeared or went away, so the
// caster's shadow follows it on the next frame rather than whenever the game next redraws the map for its own reasons.
//
// The game keeps a point or spot light's object shadow map from frame to frame. Each frame its shadow manager computes
// one value per light holding a map, and redraws the map when that value differs from the one the map was last rendered
// at, which Render.Light keeps right after ShadowEndDist. A value the computation never yields marks that one map stale.
// ShadowInject then draws Draw3D's casters into it as the game redraws it.
internal sealed unsafe class ShadowCacheRefresh
{
    // The computed value lies between the light's two shadow distances, never below zero.
    private const float NeverRendered = -1f;

    // A bound on the scene walk, far above any real scene.
    private const int MaxObjects = 1 << 16;

    private readonly object gate = new();
    private Vector4[] pending = [];
    private volatile bool hasPending;
    private int visited;

    // The lights whose map the last refresh marked stale.
    public int LastRefreshed { get; private set; }

    // Any thread. Each sphere is a centre and a radius in w.
    public void Request(List<Vector4> spheres)
    {
        lock (gate)
        {
            pending = spheres.ToArray();
            hasPending = true;
        }
    }

    // Framework thread, where the scene graph is safe to walk.
    public void Apply()
    {
        if (!hasPending)
            return;

        Vector4[] spheres;
        lock (gate)
        {
            spheres = pending;
            hasPending = false;
        }

        LastRefreshed = 0;
        var world = SceneWorld.Instance();
        if (world == null || spheres.Length == 0)
            return;

        visited = 0;
        Walk(((SceneObject*)world)->ChildObject, spheres);
    }

    // Siblings form a ring.
    private void Walk(SceneObject* first, Vector4[] spheres)
    {
        var current = first;
        while (current != null && visited++ < MaxObjects)
        {
            if (current->GetObjectType() == SceneObjectType.Light)
                Refresh(((SceneLight*)current)->RenderLight, spheres);

            if (current->ChildObject != null)
                Walk(current->ChildObject, spheres);

            current = current->NextSiblingObject;
            if (current == first)
                break;
        }
    }

    private void Refresh(RenderLight* light, Vector4[] spheres)
    {
        if (light == null || light->Transform == null || (light->LightFlags & RenderLightFlags.ObjectShadows) == 0)
            return;

        var position = light->Transform->Position;
        foreach (var sphere in spheres)
        {
            var reach = light->Range + sphere.W;
            if (Vector3.DistanceSquared(position, new Vector3(sphere.X, sphere.Y, sphere.Z)) > reach * reach)
                continue;

            *(float*)((byte*)&light->ShadowEndDist + sizeof(float)) = NeverRendered;
            LastRefreshed++;
            return;
        }
    }
}
