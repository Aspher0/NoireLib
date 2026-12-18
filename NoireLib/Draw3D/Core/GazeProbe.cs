using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System;
using System.Collections.Generic;
using System.Numerics;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Measures how much of an object's silhouette is left visible on screen. Render thread only.
// The object is laid into a depth buffer of its own, then drawn again under an occlusion query that only passes
// where it equals that depth: once for the whole silhouette, once for what the world leaves of it.
internal sealed unsafe class GazeProbe : IDisposable
{
    private const uint DoNotFlush = 1; // D3D11_ASYNC_GETDATA_DONOTFLUSH
    private const int MaxMeasuresPerFrame = 8;
    private const long IdleFramesBeforeRelease = 600;

    private sealed class Entry
    {
        public ComPtr<ID3D11Query> Total;
        public ComPtr<ID3D11Query> Visible;
        public bool Pending;
        public float AreaScale = 1f; // screen pixels per counted pixel of the whole-silhouette draw
        public long LastFrame;
    }

    private readonly struct Part
    {
        public readonly Mesh Mesh;
        public readonly Matrix4x4 World;
        public readonly CullMode Cull;

        public Part(Mesh mesh, in Matrix4x4 world, CullMode cull)
        {
            Mesh = mesh;
            World = world;
            Cull = cull;
        }
    }

    private readonly Dictionary<SceneNode, Entry> entries = new();
    private readonly List<SceneNode> due = new();
    private readonly List<SceneNode> releaseScratch = new();
    private readonly List<Part> parts = new();
    private readonly DepthTarget ownDepth = new();

    public bool HasWork(long frameId)
    {
        due.Clear();
        SceneTickService.CollectGazeNodes(due, frameId);
        return due.Count > 0 || entries.Count > 0;
    }

    // Reads the answers that arrived. The share goes to the node, where the framework tick compares it.
    public void ReadBack(ID3D11DeviceContext* ctx, long frameId)
    {
        foreach (var (node, entry) in entries)
        {
            if (entry.Pending)
            {
                ulong total, visible;
                if (ctx->GetData((ID3D11Asynchronous*)entry.Total.Get(), &total, sizeof(ulong), DoNotFlush) == 0
                    && ctx->GetData((ID3D11Asynchronous*)entry.Visible.Get(), &visible, sizeof(ulong), DoNotFlush) == 0)
                {
                    entry.Pending = false;
                    var whole = total * (double)entry.AreaScale;
                    node.MeasuredAnyPixel = visible > 0;
                    node.MeasuredVisibleFraction = whole < 1.0 ? 0f : (float)Math.Clamp(visible / whole, 0.0, 1.0);
                }
            }

            if (node.Destroyed || node.Gaze == null || frameId - entry.LastFrame > IdleFramesBeforeRelease)
                releaseScratch.Add(node);
        }

        foreach (var node in releaseScratch)
        {
            if (entries.Remove(node, out var entry))
            {
                entry.Total.Dispose();
                entry.Visible.Dispose();
            }
        }

        releaseScratch.Clear();
    }

    // After the scene pass, on its target. The caller holds the StateGuard and has bound the frame and object
    // constant buffers. frameData is what the frame constant buffer holds, restored before returning.
    public void Execute(
        RenderDevice device,
        ID3D11DeviceContext* ctx,
        in FrameContext frame,
        in FrameCBData frameData,
        GpuBuffer frameCb,
        GpuBuffer objectCb,
        RenderTarget sceneRt,
        ID3D11ShaderResourceView* gameDepthSrv,
        ID3D11ShaderResourceView* layerDepthSrv,
        ShaderLibrary shaders,
        StateCache cache)
    {
        if (due.Count == 0)
            return;

        var pipeline = shaders.GetGazeProbe(device);
        if (pipeline == null || !ownDepth.EnsureSize(device, sceneRt.Width, sceneRt.Height))
            return;

        var rtv = sceneRt.Rtv;
        var viewport = new D3D11_VIEWPORT { Width = sceneRt.Width, Height = sceneRt.Height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new RECT { right = (int)sceneRt.Width, bottom = (int)sceneRt.Height };
        ctx->RSSetScissorRects(1, &scissor);

        // The probe outputs zero: premultiplied blending leaves the target as it was.
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(cache.GetBlend(device, BlendKey.Premultiplied), blendFactor, 0xFFFFFFFF);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->IASetInputLayout(pipeline.Layout);
        ctx->VSSetShader(pipeline.Vs, null, 0);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var pointClamp = cache.GetSampler(device, SamplerKey.PointClamp);
        ctx->PSSetSamplers(0, 1, &pointClamp);
        ctx->PSSetShaderResources(0, 1, &gameDepthSrv);
        ctx->PSSetShaderResources(2, 1, &layerDepthSrv);

        var measured = 0;
        foreach (var node in due)
        {
            if (measured >= MaxMeasuresPerFrame)
                break;

            if (node.Gaze is not { } options)
                continue;

            if (!entries.TryGetValue(node, out var entry))
            {
                entry = new Entry();
                entries[node] = entry;
            }

            entry.LastFrame = frame.FrameId;
            if (entry.Pending)
                continue;

            if (!Gather(node, frame.EyePos, options.MaxDistance, out var box))
            {
                // Hidden, out of reach or without a mesh: nothing of it is visible.
                node.MeasuredAnyPixel = false;
                node.MeasuredVisibleFraction = 0f;
                node.GazeMeasuredFrame = frame.FrameId;
                continue;
            }

            if (!EnsureQueries(device, entry))
                continue;

            measured++;
            node.GazeMeasuredFrame = frame.FrameId;

            var whole = options.Measure != GazeMeasure.OnScreenPart;
            var ownObjectsHide = options.Measure != GazeMeasure.WholeObjectWorldOnly && layerDepthSrv != null;
            var fit = Matrix4x4.Identity;
            var scale = 1f;
            var fitted = whole && TryFit(in box, in frame, out fit, out scale);
            entry.AreaScale = fitted ? 1f / (scale * scale) : 1f;

            if (fitted)
            {
                // The whole silhouette, shrunk to fit the target, then what is visible at its real size.
                var shrunk = frameData;
                shrunk.ViewProj = Matrix4x4.Transpose(frame.ViewProj * fit);
                frameCb.UpdateConstant(ctx, in shrunk);
                Lay(device, ctx, rtv, objectCb, cache);
                Count(device, ctx, rtv, objectCb, cache, pipeline, entry.Total.Get(), worldHides: false, ownObjectsHide: false);

                frameCb.UpdateConstant(ctx, in frameData);
                Lay(device, ctx, rtv, objectCb, cache);
                Count(device, ctx, rtv, objectCb, cache, pipeline, entry.Visible.Get(), worldHides: gameDepthSrv != null, ownObjectsHide);
            }
            else
            {
                Lay(device, ctx, rtv, objectCb, cache);
                Count(device, ctx, rtv, objectCb, cache, pipeline, entry.Total.Get(), worldHides: false, ownObjectsHide: false);
                Count(device, ctx, rtv, objectCb, cache, pipeline, entry.Visible.Get(), worldHides: gameDepthSrv != null, ownObjectsHide);
            }

            entry.Pending = true;
        }

        parts.Clear();
        ID3D11ShaderResourceView* none = null;
        ctx->PSSetShaderResources(0, 1, &none);
        ctx->PSSetShaderResources(2, 1, &none);
        ctx->OMSetRenderTargets(1, &rtv, null);
    }

    // The meshes of the node and of everything under it, where they stand this frame.
    private bool Gather(SceneNode node, Vector3 eye, float maxDistance, out Matrix4x4 box)
    {
        parts.Clear();
        box = default;
        lock (Scene3D.GraphLock)
        {
            if (node.Destroyed || !ScenePickIndex.VisibleInTree(node) || !node.TryGetGroupBounds(out var sphere, out box))
                return false;

            if (Vector3.Distance(sphere.Center, eye) - sphere.Radius > maxDistance)
                return false;

            Collect(node);
        }

        return parts.Count > 0;
    }

    private void Collect(SceneNode node)
    {
        if (!node.Visible)
            return;

        if (node.Renderer is { } renderer && !renderer.Mesh.IsDisposed && renderer.Material.Domain != MaterialDomain.GroundDecal)
            parts.Add(new Part(renderer.Mesh, node.ResolveDrawWorld(), renderer.Material.Cull));

        foreach (var child in node.Children)
            Collect(child);
    }

    // A clip-space scale and shift bringing the whole object inside the target. False when it already is, or
    // when part of it is behind the camera, where it has no place on screen to be brought back from.
    internal static bool TryFit(in Matrix4x4 box, in FrameContext frame, out Matrix4x4 fit, out float scale)
    {
        fit = Matrix4x4.Identity;
        scale = 1f;

        var min = new Vector2(float.MaxValue);
        var max = new Vector2(float.MinValue);
        for (var corner = 0; corner < 8; corner++)
        {
            var clip = Vector4.Transform(new Vector4(TriggerMath.Corner(in box, corner), 1f), frame.ViewProj);
            if (clip.W <= frame.NearPlane)
                return false;

            var ndc = new Vector2(clip.X, clip.Y) / clip.W;
            min = Vector2.Min(min, ndc);
            max = Vector2.Max(max, ndc);
        }

        if (min.X >= -1f && min.Y >= -1f && max.X <= 1f && max.Y <= 1f)
            return false;

        var size = Vector2.Max(max - min, new Vector2(1e-4f));
        scale = MathF.Min(1f, 1.9f / MathF.Max(size.X, size.Y));
        var centre = (min + max) * 0.5f;

        // Row vectors: clip' = clip * fit, the last row multiplied by clip w.
        fit = new Matrix4x4(
            scale, 0f, 0f, 0f,
            0f, scale, 0f, 0f,
            0f, 0f, 1f, 0f,
            -centre.X * scale, -centre.Y * scale, 0f, 1f);
        return true;
    }

    private static bool EnsureQueries(RenderDevice device, Entry entry)
    {
        if (entry.Total.Get() != null && entry.Visible.Get() != null)
            return true;

        var desc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_OCCLUSION };
        ID3D11Query* total = null;
        ID3D11Query* visible = null;
        if (device.Device->CreateQuery(&desc, &total) < 0 || total == null)
            return false;

        if (device.Device->CreateQuery(&desc, &visible) < 0 || visible == null)
        {
            total->Release();
            return false;
        }

        entry.Total.Attach(total);
        entry.Visible.Attach(visible);
        return true;
    }

    // The object alone, into its own depth.
    private void Lay(RenderDevice device, ID3D11DeviceContext* ctx, ID3D11RenderTargetView* rtv, GpuBuffer objectCb, StateCache cache)
    {
        ctx->OMSetRenderTargets(1, &rtv, ownDepth.Dsv);
        ctx->ClearDepthStencilView(ownDepth.Dsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0f, 0);
        ctx->OMSetDepthStencilState(cache.GetDepth(device, DepthKey.WriteGE), 0);
        ctx->PSSetShader(null, null, 0);
        Draw(device, ctx, objectCb, cache, default);
    }

    private void Count(RenderDevice device, ID3D11DeviceContext* ctx, ID3D11RenderTargetView* rtv, GpuBuffer objectCb, StateCache cache,
        ShaderPipeline pipeline, ID3D11Query* query, bool worldHides, bool ownObjectsHide)
    {
        ctx->OMSetRenderTargets(1, &rtv, ownDepth.Dsv);
        ctx->OMSetDepthStencilState(cache.GetDepth(device, DepthKey.ReadEqual), 0);
        ctx->PSSetShader(pipeline.Ps, null, 0);

        ctx->Begin((ID3D11Asynchronous*)query);
        Draw(device, ctx, objectCb, cache, new Vector4(worldHides ? 1f : 0f, ownObjectsHide ? 1f : 0f, 0f, 0f));
        ctx->End((ID3D11Asynchronous*)query);
    }

    private void Draw(RenderDevice device, ID3D11DeviceContext* ctx, GpuBuffer objectCb, StateCache cache, Vector4 mode)
    {
        foreach (var part in parts)
        {
            var vb = part.Mesh.Vb;
            if (vb == null)
                continue;

            ctx->RSSetState(cache.GetRaster(device, part.Cull switch
            {
                CullMode.Front => RasterKey.CullFront,
                CullMode.None => RasterKey.TwoSided,
                _ => RasterKey.CullBack,
            }));

            uint stride = (uint)sizeof(Vertex3D), offset = 0;
            ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            ctx->IASetIndexBuffer(part.Mesh.Ib, part.Mesh.IndexFormat, 0);

            var objData = new ObjectCBData
            {
                World = Matrix4x4.Transpose(part.World),
                InvWorld = Matrix4x4.Identity,
                Params0 = mode,
            };
            objectCb.UpdateConstant(ctx, in objData);
            ctx->DrawIndexed((uint)part.Mesh.IndexCount, 0, 0);
        }
    }

    public void Dispose()
    {
        foreach (var entry in entries.Values)
        {
            entry.Total.Dispose();
            entry.Visible.Dispose();
        }

        entries.Clear();
        ownDepth.Dispose();
    }
}
