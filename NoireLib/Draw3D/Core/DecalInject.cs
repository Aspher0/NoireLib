using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using System;
using System.Collections.Generic;
using System.Numerics;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// Paints decals into the game's albedo target as its geometry pass ends, so the game lights them with the surface
// under them: its lights, shadows, ambient and reflections. Queued at present time for the frame drawn next.
internal sealed unsafe class DecalInject : IDisposable
{
    internal readonly record struct Item(Mesh Mesh, Matrix4x4 World, Vector4 Color, MaterialData Material, IReadOnlyList<ExcludeVolume>? ExcludeVolumes);

    // The G-buffer binds its targets in this order: normal, material, albedo, misc, geometric normal.
    private const int AlbedoTarget = 2;

    private readonly object gate = new();
    private List<Item> pending = new(16);
    private List<Item> active = new(16);
    private readonly StateGuard guard = new();

    private GpuBuffer? frameCb;
    private GpuBuffer? objectCb;
    private GpuBuffer? actorCb;
    private ID3D11BlendState* blend;
    private ID3D11DepthStencilState* depthOff;
    private ID3D11RasterizerState* cullFront;
    private ID3D11SamplerState* pointClamp;
    private ID3D11SamplerState* linearWrap;
    private bool ready;

    // A view of the game's first G-buffer target, whose alpha says which pixels are characters.
    private ID3D11ShaderResourceView* normalIdSrv;
    private nint normalIdResource;

    // The frame the decals were last painted into, counted like NoireDraw3D's presents.
    public long InjectedFrame { get; private set; } = -1;

    public int LastInjectedCount { get; private set; }

    public bool HasWork
    {
        get
        {
            lock (gate)
                return active.Count > 0 || pending.Count > 0;
        }
    }

    public void Enqueue(in Item item)
    {
        lock (gate)
            pending.Add(item);
    }

    public void OnFrameBoundary()
    {
        lock (gate)
        {
            (active, pending) = (pending, active);
            pending.Clear();
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            pending.Clear();
            active.Clear();
        }
    }

    // Render thread, inside the tap, with the game's G-buffer targets still bound. viewProj is the game's camera with
    // the layer's Z column; depthSrv the scene depth as the pass ends.
    public void Execute(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, in Matrix4x4 viewProj, in Matrix4x4 invViewProj,
        float nearPlane, Vector4 depthCal, ID3D11ShaderResourceView* depthSrv, long frame)
    {
        List<Item> items;
        lock (gate)
        {
            if (active.Count == 0)
                return;
            items = active;
        }

        if (depthSrv == null || !EnsureResources(device))
            return;

        var rtvs = stackalloc ID3D11RenderTargetView*[8];
        ID3D11DepthStencilView* dsv = null;
        ctx->OMGetRenderTargets(8, rtvs, &dsv);
        if (dsv != null)
            dsv->Release();

        var albedo = rtvs[AlbedoTarget];
        try
        {
            var normalId = NormalIdView(device, rtvs[0]);
            if (albedo == null || normalId == null)
                return;

            ID3D11Resource* resource = null;
            albedo->GetResource(&resource);
            if (resource == null)
                return;

            D3D11_TEXTURE2D_DESC desc;
            ((ID3D11Texture2D*)resource)->GetDesc(&desc);
            resource->Release();

            guard.Capture(ctx);
            try
            {
                Draw(device, shaders, ctx, items, albedo, desc.Width, desc.Height, in viewProj, in invViewProj, nearPlane, depthCal, depthSrv, normalId);
                InjectedFrame = frame;
            }
            finally
            {
                guard.Restore(ctx);
            }
        }
        finally
        {
            for (var i = 0; i < 8; i++)
            {
                if (rtvs[i] != null)
                    rtvs[i]->Release();
            }
        }
    }

    private void Draw(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, List<Item> items, ID3D11RenderTargetView* albedo,
        uint width, uint height, in Matrix4x4 viewProj, in Matrix4x4 invViewProj, float nearPlane, Vector4 depthCal, ID3D11ShaderResourceView* depthSrv,
        ID3D11ShaderResourceView* normalId)
    {
        ctx->OMSetRenderTargets(1, &albedo, null);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(blend, blendFactor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(depthOff, 0);
        ctx->RSSetState(cullFront);
        var viewport = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        // The decal shader's scene-depth reads, with the depth on the same pixel grid as the camera.
        var frame = new FrameCBData
        {
            ViewProj = Matrix4x4.Transpose(viewProj),
            InvViewProj = Matrix4x4.Transpose(invViewProj),
            Viewport = new Vector4(width, height, 1f / width, 1f / height),
            DepthUv = new Vector4(1f, 1f, 0f, nearPlane),
            DepthCal = new Vector4(depthCal.X, depthCal.Y, depthCal.Z, 0f),
        };
        frameCb!.UpdateConstant(ctx, frame);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb!.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var acb = actorCb!.Buffer;
        ctx->PSSetConstantBuffers(2, 1, &acb);

        var samplers = stackalloc ID3D11SamplerState*[2] { pointClamp, linearWrap };
        ctx->PSSetSamplers(0, 2, samplers);
        ctx->PSSetShaderResources(0, 1, &depthSrv);
        ctx->PSSetShaderResources(4, 1, &normalId);

        var drawn = 0;
        foreach (var item in items)
        {
            if (item.Mesh is not { IndexCount: > 0, IsDisposed: false } mesh || mesh.Vb == null || mesh.Ib == null)
                continue;

            var textured = item.Material.Textured;
            if (shaders.GetGroundDecalGBuffer(device, textured) is not { } pipeline)
                continue;

            if (!Matrix4x4.Invert(item.World, out var invWorld))
                continue;

            var obj = new ObjectCBData
            {
                World = Matrix4x4.Transpose(item.World),
                InvWorld = Matrix4x4.Transpose(invWorld),
                BaseColor = item.Color,
                Params0 = item.Material.Params0,
                Params1 = item.Material.Params1,
                Params2 = new Vector4(0f, 0f, item.Material.OutlineScaleRef, 0f),
                OutlineColor = item.Material.DecalOutlineColor,
            };
            objectCb.UpdateConstant(ctx, obj);
            var actors = ScenePass.ActorVolumes(item.ExcludeVolumes, 0u);
            actorCb.UpdateConstant(ctx, actors);

            ctx->IASetInputLayout(pipeline.Layout);
            ctx->VSSetShader(pipeline.Vs, null, 0);
            ctx->PSSetShader(pipeline.Ps, null, 0);
            if (textured)
            {
                var texture = (ID3D11ShaderResourceView*)item.Material.TexSrv;
                ctx->PSSetShaderResources(1, 1, &texture);
            }

            var vb = mesh.Vb;
            var stride = (uint)sizeof(Vertex3D);
            var offset = 0u;
            ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            ctx->IASetIndexBuffer(mesh.Ib, mesh.IndexFormat, 0);
            ctx->DrawIndexed((uint)mesh.IndexCount, 0, 0);
            drawn++;
        }

        LastInjectedCount = drawn;
    }

    // Unbound from output while the decals draw, so it can be read.
    private ID3D11ShaderResourceView* NormalIdView(RenderDevice device, ID3D11RenderTargetView* rtv)
    {
        if (rtv == null)
            return null;

        ID3D11Resource* resource = null;
        rtv->GetResource(&resource);
        if (resource == null)
            return null;

        resource->Release();
        if ((nint)resource == normalIdResource && normalIdSrv != null)
            return normalIdSrv;

        ComPtrUtil.Release(ref normalIdSrv);
        normalIdResource = 0;

        D3D11_RENDER_TARGET_VIEW_DESC rtvDesc;
        rtv->GetDesc(&rtvDesc);
        var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = rtvDesc.Format,
            ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D,
        };
        desc.Texture2D.MipLevels = 1;

        ID3D11ShaderResourceView* created = null;
        if (device.Device->CreateShaderResourceView(resource, &desc, &created) < 0 || created == null)
            return null;

        normalIdSrv = created;
        normalIdResource = (nint)resource;
        return created;
    }

    private bool EnsureResources(RenderDevice device)
    {
        if (ready)
            return true;

        frameCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(FrameCBData));
        objectCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ObjectCBData));
        actorCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ActorCBData));

        // Straight alpha into the albedo's colour. Its alpha is the game's own.
        var blendDesc = default(D3D11_BLEND_DESC);
        ref var target = ref blendDesc.RenderTarget[0];
        target.BlendEnable = 1;
        target.SrcBlend = D3D11_BLEND.D3D11_BLEND_SRC_ALPHA;
        target.DestBlend = D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA;
        target.BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        target.SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ZERO;
        target.DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE;
        target.BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD;
        target.RenderTargetWriteMask = (byte)(D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN | D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE);
        fixed (ID3D11BlendState** p = &blend)
        {
            if (device.Device->CreateBlendState(&blendDesc, p) < 0)
                return false;
        }

        var depthDesc = default(D3D11_DEPTH_STENCIL_DESC);
        fixed (ID3D11DepthStencilState** p = &depthOff)
        {
            if (device.Device->CreateDepthStencilState(&depthDesc, p) < 0)
                return false;
        }

        var rasterDesc = default(D3D11_RASTERIZER_DESC);
        rasterDesc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
        rasterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_FRONT;
        rasterDesc.DepthClipEnable = 0;
        fixed (ID3D11RasterizerState** p = &cullFront)
        {
            if (device.Device->CreateRasterizerState(&rasterDesc, p) < 0)
                return false;
        }

        var point = default(D3D11_SAMPLER_DESC);
        point.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT;
        point.AddressU = point.AddressV = point.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
        point.MaxLOD = float.MaxValue;
        fixed (ID3D11SamplerState** p = &pointClamp)
        {
            if (device.Device->CreateSamplerState(&point, p) < 0)
                return false;
        }

        var linear = default(D3D11_SAMPLER_DESC);
        linear.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        linear.AddressU = linear.AddressV = linear.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
        linear.MaxLOD = float.MaxValue;
        fixed (ID3D11SamplerState** p = &linearWrap)
        {
            if (device.Device->CreateSamplerState(&linear, p) < 0)
                return false;
        }

        ready = true;
        return true;
    }

    public void Dispose()
    {
        Clear();
        ready = false;
        frameCb?.Dispose();
        frameCb = null;
        objectCb?.Dispose();
        objectCb = null;
        actorCb?.Dispose();
        actorCb = null;
        ComPtrUtil.Release(ref blend);
        ComPtrUtil.Release(ref depthOff);
        ComPtrUtil.Release(ref cullFront);
        ComPtrUtil.Release(ref pointClamp);
        ComPtrUtil.Release(ref linearWrap);
        ComPtrUtil.Release(ref normalIdSrv);
        normalIdResource = 0;
    }
}
