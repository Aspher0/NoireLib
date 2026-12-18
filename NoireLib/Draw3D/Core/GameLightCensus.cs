using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using RenderLight = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Light;
using RenderLightFlags = FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightFlags;
using RenderLightShape = FFXIVClientStructs.FFXIV.Client.Graphics.Render.LightShape;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;

namespace NoireLib.Draw3D.Core;

// The game's lights in the scene for the report: how many of each shape, which shadows their flags ask for, and the
// nearest ones in detail. Framework thread, where the scene graph is safe to walk.
internal sealed unsafe class GameLightCensus
{
    // A bound on the scene walk, far above any real scene.
    private const int MaxObjects = 1 << 16;

    private const int Nearest = 8;

    private readonly List<(float Distance, string Text)> near = new();
    private readonly Dictionary<RenderLightShape, int> shapes = new();
    private int visited;
    private int objectShadows;
    private int characterShadows;
    private int dynamicShadows;
    private int unshadowed;

    public string Last { get; private set; } = "not taken yet";

    public void Take(Vector3 around)
    {
        near.Clear();
        shapes.Clear();
        objectShadows = characterShadows = dynamicShadows = unshadowed = 0;
        visited = 0;
        var world = SceneWorld.Instance();
        if (world != null)
            Walk(((SceneObject*)world)->ChildObject, around);

        var total = 0;
        var text = new StringBuilder();
        foreach (var (shape, count) in shapes)
        {
            total += count;
            text.Append(text.Length == 0 ? string.Empty : ", ").Append($"{shape} {count}");
        }

        near.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        var detail = new StringBuilder();
        for (var i = 0; i < near.Count && i < Nearest; i++)
            detail.Append(i == 0 ? string.Empty : "; ").Append(near[i].Text);

        var config = FFXIVClientStructs.FFXIV.Client.Graphics.Render.GraphicsConfig.Instance();
        var characterLamps = config != null ? config->ShadowLightValidType.ToString() : "unknown";
        Last = $"{total} game lights ({text}), character shadows allowed from {characterLamps} lamps, flags: {objectShadows} object shadows, {characterShadows} character shadows, "
               + $"{dynamicShadows} dynamic shadows, {unshadowed} none; nearest: {detail}";
    }

    // Siblings form a ring.
    private void Walk(SceneObject* first, Vector3 around)
    {
        var current = first;
        while (current != null && visited++ < MaxObjects)
        {
            if (current->GetObjectType() == SceneObjectType.Light)
                Count(((SceneLight*)current)->RenderLight, around);

            if (current->ChildObject != null)
                Walk(current->ChildObject, around);

            current = current->NextSiblingObject;
            if (current == first)
                break;
        }
    }

    private void Count(RenderLight* light, Vector3 around)
    {
        if (light == null || light->Transform == null)
            return;

        shapes[light->LightShape] = shapes.GetValueOrDefault(light->LightShape) + 1;
        var flags = light->LightFlags;
        var shadows = flags & (RenderLightFlags.ObjectShadows | RenderLightFlags.CharacterShadows | RenderLightFlags.DynamicShadows);
        if ((flags & RenderLightFlags.ObjectShadows) != 0)
            objectShadows++;
        if ((flags & RenderLightFlags.CharacterShadows) != 0)
            characterShadows++;
        if ((flags & RenderLightFlags.DynamicShadows) != 0)
            dynamicShadows++;
        if (shadows == 0)
            unshadowed++;

        Vector3 position = light->Transform->Position;
        var distance = Vector3.Distance(position, around);
        near.Add((distance, $"{light->LightShape} {distance:F1} m [{flags}] range {light->Range:F1}, character shadow range "
                            + $"{light->CharacterShadowRange:F1}, shadow distances {light->ShadowStartDist:F1} to {light->ShadowEndDist:F1}"));
    }
}
