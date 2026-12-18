using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Scene;
using System;
using System.Collections.Generic;
using System.Numerics;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Hides culling groups the game world fully covers. Render thread only.
// A group is tested through a box larger than itself, so the box comes into view, and the group is drawn
// again, before any pixel of the group could be seen. Going hidden needs several covered answers in a row.
internal sealed unsafe class OcclusionCuller : IDisposable
{
    private const uint DoNotFlush = 1; // D3D11_ASYNC_GETDATA_DONOTFLUSH
    private const int CoveredAnswersToHide = 3;
    private const long IdleFramesBeforeRelease = 300;

    private sealed class Entry
    {
        public ComPtr<ID3D11Query> Query;
        public bool Pending;
        public bool Queued;
        public bool Visible = true;
        public int CoveredStreak;
        public long LastSeenFrame;
        public Matrix4x4 Box;
    }

    private readonly Dictionary<SceneNode, Entry> entries = new();
    private readonly List<Entry> queued = new();
    private readonly List<SceneNode> releaseScratch = new();
    private long frameId;

    public int HiddenLastFrame { get; private set; }

    public bool HasQueued => queued.Count > 0;

    // Reads the answers that arrived and forgets groups that stopped drawing.
    public void BeginFrame(ID3D11DeviceContext* ctx, long frame)
    {
        frameId = frame;
        HiddenLastFrame = 0;
        queued.Clear();

        foreach (var (node, entry) in entries)
        {
            entry.Queued = false;
            if (entry.Pending && entry.Query.Get() != null)
            {
                ulong visiblePixels;
                if (ctx->GetData((ID3D11Asynchronous*)entry.Query.Get(), &visiblePixels, sizeof(ulong), DoNotFlush) == 0)
                {
                    entry.Pending = false;
                    if (visiblePixels > 0)
                    {
                        entry.Visible = true;
                        entry.CoveredStreak = 0;
                    }
                    else if (++entry.CoveredStreak >= CoveredAnswersToHide)
                    {
                        entry.Visible = false;
                    }
                }
            }

            if (node.Destroyed || frame - entry.LastSeenFrame > IdleFramesBeforeRelease)
                releaseScratch.Add(node);
        }

        foreach (var node in releaseScratch)
        {
            if (entries.Remove(node, out var entry))
                entry.Query.Dispose();
        }

        releaseScratch.Clear();
    }

    // Whether the group draws this frame. boxWorld maps the unit cube onto the group's bounds.
    public bool Test(SceneNode group, in Matrix4x4 boxWorld, Vector3 eye, float marginMeters, float marginRadians)
    {
        if (!entries.TryGetValue(group, out var entry))
        {
            entry = new Entry();
            entries[group] = entry;
        }

        // A group that was not drawing has no recent answer: it starts visible again.
        if (frameId - entry.LastSeenFrame > 1)
        {
            entry.Visible = true;
            entry.CoveredStreak = 0;
        }

        entry.LastSeenFrame = frameId;

        var center = Vector3.Transform(Vector3.Zero, boxWorld);
        var margin = marginMeters + (Vector3.Distance(center, eye) * MathF.Tan(marginRadians));
        var box = Inflate(in boxWorld, margin);

        // From inside the box no face of it can be tested.
        if (!Matrix4x4.Invert(box, out var toBox) || IsInsideUnitCube(Vector3.Transform(eye, toBox)))
        {
            entry.Visible = true;
            entry.CoveredStreak = 0;
            return true;
        }

        if (!entry.Pending && !entry.Queued)
        {
            entry.Queued = true;
            entry.Box = box;
            queued.Add(entry);
        }

        if (!entry.Visible)
            HiddenLastFrame++;
        return entry.Visible;
    }

    // The caller has bound the target, the viewport, the constant buffers, the probe pipeline and the unit cube.
    public void Execute(RenderDevice device, ID3D11DeviceContext* ctx, GpuBuffer objectCb, uint cubeIndexCount)
    {
        foreach (var entry in queued)
        {
            if (entry.Query.Get() == null)
            {
                var desc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_OCCLUSION };
                ID3D11Query* created = null;
                if (device.Device->CreateQuery(&desc, &created) < 0 || created == null)
                {
                    entry.Visible = true; // without a query the group always draws
                    continue;
                }

                entry.Query.Attach(created);
            }

            var objData = new ObjectCBData
            {
                World = Matrix4x4.Transpose(entry.Box),
                InvWorld = Matrix4x4.Identity,
                BaseColor = Vector4.Zero,
            };
            objectCb.UpdateConstant(ctx, in objData);

            ctx->Begin((ID3D11Asynchronous*)entry.Query.Get());
            ctx->DrawIndexed(cubeIndexCount, 0, 0);
            ctx->End((ID3D11Asynchronous*)entry.Query.Get());
            entry.Pending = true;
        }

        queued.Clear();
    }

    // Grows the box by the margin on every side, whatever its scale.
    internal static Matrix4x4 Inflate(in Matrix4x4 boxWorld, float margin)
    {
        var sx = new Vector3(boxWorld.M11, boxWorld.M12, boxWorld.M13).Length();
        var sy = new Vector3(boxWorld.M21, boxWorld.M22, boxWorld.M23).Length();
        var sz = new Vector3(boxWorld.M31, boxWorld.M32, boxWorld.M33).Length();
        var grow = new Vector3(
            sx > 1e-6f ? (sx + (2f * margin)) / sx : 1f,
            sy > 1e-6f ? (sy + (2f * margin)) / sy : 1f,
            sz > 1e-6f ? (sz + (2f * margin)) / sz : 1f);
        return Matrix4x4.CreateScale(grow) * boxWorld;
    }

    internal static bool IsInsideUnitCube(Vector3 local)
        => MathF.Abs(local.X) <= 0.5f && MathF.Abs(local.Y) <= 0.5f && MathF.Abs(local.Z) <= 0.5f;

    public void Dispose()
    {
        foreach (var entry in entries.Values)
            entry.Query.Dispose();

        entries.Clear();
        queued.Clear();
    }
}
