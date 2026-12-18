using NoireDraw3DDemoPlugin.Helpers;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Services;

// Pairs drawn side by side: on the left lit by replaying the game's lighting in Draw3D's own pass, on the right drawn
// into the game's G-buffer.
internal sealed class GameLightTwinService : IDisposable
{
    private const float Distance = 4f;
    private const float Spacing = 1.6f;

    private Scene3D? scene;

    public bool IsOn => scene is { IsDisposed: false };

    public Vector4 Color { get; set; } = new(0.8f, 0.8f, 0.8f, 1f);

    public void Spawn()
    {
        Clear();

        scene = NoireDraw3D.CreateScene("Draw3DDemo.GameLightTwin");

        var forward = DemoPlayerHelper.Forward();
        var right = new Vector3(forward.Z, 0f, -forward.X);
        var origin = DemoPlayerHelper.Position() + (forward * Distance) + new Vector3(0f, 0.8f, 0f);

        var replayed = Material.Lit(Color) with { LightingSource = LightingSource.GameReplay };
        var gbuffer = Material.Lit(Color) with { LightingSource = LightingSource.GameGBuffer };

        scene.AddSphere(0.6f, replayed, origin - (right * Spacing * 0.5f), "Twin.Sphere.Replayed", keepCpuData: true);
        scene.AddSphere(0.6f, gbuffer, origin + (right * Spacing * 0.5f), "Twin.Sphere.GBuffer", keepCpuData: true);

        var low = origin - new Vector3(0f, 0.6f, 0f) + (forward * 1.6f);
        scene.AddBox(new Vector3(0.9f), replayed, low - (right * Spacing * 0.5f), "Twin.Box.Replayed", keepCpuData: true);
        scene.AddBox(new Vector3(0.9f), gbuffer, low + (right * Spacing * 0.5f), "Twin.Box.GBuffer", keepCpuData: true);
    }

    public void Clear()
    {
        var target = scene;
        scene = null;
        target?.Dispose();
    }

    public void Dispose() => Clear();
}
