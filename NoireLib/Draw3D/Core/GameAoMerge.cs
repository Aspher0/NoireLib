using System;
using System.Collections.Generic;
using System.Numerics;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// The game's ambient occlusion, computed with Draw3D's opaque replayed objects in the scene, while the game's own
// buffers never hold them. Measured (HBAO+): after the G-buffer the game turns its depth into a full-size R32_FLOAT
// linear depth, sixteen deinterleaved occlusion draws read that and the G-buffer's normal target, three filters read
// the linear depth again, and a last draw writes the occlusion the composite reads. Its lighting comes after.
//
// As the G-buffer pass ends, copies of the game's depth and normal target receive our objects. The draw that writes
// the linear depth runs a second time into our own texture, from the merged depth. Until the occlusion is written,
// every draw that reads the linear depth, the normal target or the depth reads ours instead. The occlusion then
// holds our objects' contact on the world and the world's on them; nothing else the game draws sees them.
internal sealed unsafe class GameAoMerge : IDisposable
{
    private enum Window : byte
    {
        Idle,
        Armed,
        Open,
    }

    private readonly StateGuard guard = new();
    private Window window;
    private int armedStamp = -1;

    // The game's textures for this frame, and ours.
    private nint sceneDepth;
    private nint normals;
    private nint linearDepthGame;
    private ID3D11Texture2D* mergedDepth;
    private ID3D11Texture2D* mergedNormals;
    private ID3D11Texture2D* linearDepth;
    private D3D11_TEXTURE2D_DESC mergedDepthDesc;
    private D3D11_TEXTURE2D_DESC mergedNormalsDesc;
    private D3D11_TEXTURE2D_DESC linearDepthDesc;
    private readonly Dictionary<(nint Texture, DXGI_FORMAT Format, D3D_SRV_DIMENSION Dimension), nint> srvs = new();
    private readonly Dictionary<(nint Texture, DXGI_FORMAT Format), nint> rtvs = new();
    private ID3D11DepthStencilView* mergedDepthDsv;
    private DXGI_FORMAT mergedDepthDsvFormat;

    // The draw in flight: the slots it reads ours through, and the game's views to put back.
    private readonly ID3D11ShaderResourceView*[] restore = new ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
    private uint restoreMask;

    // The frame stamp whose occlusion holds our objects.
    public int CompletedStamp { get; private set; } = -1;

    // Render thread, as the G-buffer pass ends. items holds the opaque replayed meshes; viewProj is the game's, transposed.
    public void Merge(RenderDevice device, ShaderLibrary shaders, GBufferInject items, in Matrix4x4 viewProj, Draw3DGameLit options, long present,
        in GameDrawCapture.TargetInfo depth, in GameDrawCapture.TargetInfo normalTarget, int frameStamp)
    {
        window = Window.Idle;
        if (!items.HasWork || depth.Resource == 0 || normalTarget.Resource == 0)
        {
            items.Clear();
            return;
        }

        var ctx = device.Context;
        if (!Ensure(device, depth, normalTarget))
        {
            items.Clear();
            return;
        }

        var rtv = Rtv(device, (nint)mergedNormals, normalTarget.ViewFormat);
        var dsv = Dsv(device, depth.ViewFormat);
        if (rtv == null || dsv == null)
        {
            items.Clear();
            return;
        }

        guard.Capture(ctx);
        try
        {
            ctx->CopyResource((ID3D11Resource*)mergedDepth, (ID3D11Resource*)depth.Resource);
            ctx->CopyResource((ID3D11Resource*)mergedNormals, (ID3D11Resource*)normalTarget.Resource);
            ctx->OMSetRenderTargets(1, &rtv, dsv);
            items.Execute(device, shaders, in viewProj, options, present, forceDepth: true);
        }
        finally
        {
            guard.Restore(ctx);
        }

        sceneDepth = depth.Resource;
        normals = normalTarget.Resource;
        armedStamp = frameStamp;
        window = Window.Armed;
    }

    // Before a game draw. Returns true when the draw reads ours: AfterDraw puts the game's views back.
    public bool BeforeDraw(ID3D11DeviceContext* ctx, in GameDrawCapture.DrawArgs args, nint occlusion, int frameStamp)
    {
        if (window == Window.Idle)
            return false;

        if (frameStamp != armedStamp)
        {
            window = Window.Idle;
            return false;
        }

        var targets = stackalloc ID3D11RenderTargetView*[1];
        ID3D11DepthStencilView* dsv = null;
        ctx->OMGetRenderTargets(1, targets, &dsv);
        var target = ViewResource((ID3D11View*)targets[0]);
        var depthTarget = ViewResource((ID3D11View*)dsv);
        if (targets[0] != null)
            targets[0]->Release();
        if (dsv != null)
            dsv->Release();

        // The lighting binds the scene depth: no occlusion pass is left.
        if (depthTarget == sceneDepth)
        {
            window = Window.Idle;
            return false;
        }

        var srvs = stackalloc ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
        ctx->PSGetShaderResources(0, GameDrawCapture.MaxResources, srvs);
        try
        {
            if (window == Window.Armed)
            {
                if (target == 0 || !IsLinearDepthTarget(target) || !Reads(srvs, sceneDepth))
                    return false;

                linearDepthGame = target;
                DrawLinearDepth(ctx, in args, srvs);
                window = Window.Open;
                return false;
            }

            var swapped = Swap(ctx, srvs);
            if (target != 0 && target == occlusion)
            {
                window = Window.Idle;
                CompletedStamp = frameStamp;
            }

            return swapped;
        }
        finally
        {
            for (var i = 0; i < GameDrawCapture.MaxResources; i++)
            {
                if (srvs[i] != null)
                    srvs[i]->Release();
            }
        }
    }

    public void AfterDraw(ID3D11DeviceContext* ctx)
    {
        for (var slot = 0u; slot < GameDrawCapture.MaxResources; slot++)
        {
            if ((restoreMask & (1u << (int)slot)) == 0)
                continue;

            var view = restore[slot];
            ctx->PSSetShaderResources(slot, 1, &view);
            if (view != null)
                view->Release();
            restore[slot] = null;
        }

        restoreMask = 0;
    }

    // A full-size single-channel float target, the shape of the game's linear depth.
    private bool IsLinearDepthTarget(nint resource)
    {
        D3D11_RESOURCE_DIMENSION dimension;
        ((ID3D11Resource*)resource)->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return false;

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        return desc.Format == DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT && desc.Width == mergedDepthDesc.Width && desc.Height == mergedDepthDesc.Height;
    }

    private static bool Reads(ID3D11ShaderResourceView** views, nint resource)
    {
        for (var i = 0; i < GameDrawCapture.MaxResources; i++)
        {
            if (views[i] != null && GameDrawCapture.ResourceOf(views[i]) == resource)
                return true;
        }

        return false;
    }

    // The same draw, into our linear depth, from the merged depth.
    private void DrawLinearDepth(ID3D11DeviceContext* ctx, in GameDrawCapture.DrawArgs args, ID3D11ShaderResourceView** gameSrvs)
    {
        var device = DeviceOf(ctx);
        if (device == null)
            return;

        try
        {
            if (!EnsureLinearDepth(device, linearDepthGame))
                return;

            var rtvsNow = stackalloc ID3D11RenderTargetView*[8];
            ID3D11DepthStencilView* dsvNow = null;
            ctx->OMGetRenderTargets(8, rtvsNow, &dsvNow);

            D3D11_RENDER_TARGET_VIEW_DESC gameRtvDesc;
            rtvsNow[0]->GetDesc(&gameRtvDesc);
            var ours = RtvOf(device, (nint)linearDepth, gameRtvDesc.Format);
            var swapped = stackalloc ID3D11RenderTargetView*[8];
            for (var i = 0; i < 8; i++)
                swapped[i] = rtvsNow[i];
            swapped[0] = ours;

            if (ours != null)
            {
                ctx->OMSetRenderTargets(8, swapped, dsvNow);
                for (var slot = 0u; slot < GameDrawCapture.MaxResources; slot++)
                {
                    if (gameSrvs[slot] != null && GameDrawCapture.ResourceOf(gameSrvs[slot]) == sceneDepth)
                    {
                        var merged = SrvOf(device, (nint)mergedDepth, gameSrvs[slot]);
                        ctx->PSSetShaderResources(slot, 1, &merged);
                    }
                }

                Issue(ctx, in args);

                ctx->PSSetShaderResources(0, GameDrawCapture.MaxResources, gameSrvs);
                ctx->OMSetRenderTargets(8, rtvsNow, dsvNow);
            }

            for (var i = 0; i < 8; i++)
            {
                if (rtvsNow[i] != null)
                    rtvsNow[i]->Release();
            }

            if (dsvNow != null)
                dsvNow->Release();
        }
        finally
        {
            device->Release();
        }
    }

    // The game's linear depth, normal target and depth, read through ours.
    private bool Swap(ID3D11DeviceContext* ctx, ID3D11ShaderResourceView** gameSrvs)
    {
        ID3D11Device* device = null;
        try
        {
            for (var slot = 0u; slot < GameDrawCapture.MaxResources; slot++)
            {
                if (gameSrvs[slot] == null)
                    continue;

                var resource = GameDrawCapture.ResourceOf(gameSrvs[slot]);
                var texture = resource == linearDepthGame ? (nint)linearDepth
                    : resource == normals ? (nint)mergedNormals
                    : resource == sceneDepth ? (nint)mergedDepth
                    : 0;
                if (texture == 0)
                    continue;

                if (device == null && (device = DeviceOf(ctx)) == null)
                    return restoreMask != 0;

                var ours = SrvOf(device, texture, gameSrvs[slot]);
                if (ours == null)
                    continue;

                gameSrvs[slot]->AddRef();
                restore[slot] = gameSrvs[slot];
                restoreMask |= 1u << (int)slot;
                ctx->PSSetShaderResources(slot, 1, &ours);
            }

            return restoreMask != 0;
        }
        finally
        {
            if (device != null)
                device->Release();
        }
    }

    private static void Issue(ID3D11DeviceContext* ctx, in GameDrawCapture.DrawArgs args)
    {
        switch (args.Kind)
        {
            case GameDrawCapture.DrawKind.Draw:
                ctx->Draw(args.Count, args.Start);
                break;
            case GameDrawCapture.DrawKind.DrawIndexed:
                ctx->DrawIndexed(args.Count, args.Start, args.BaseVertex);
                break;
            case GameDrawCapture.DrawKind.DrawInstanced:
                ctx->DrawInstanced(args.Count, args.Instances, args.Start, args.StartInstance);
                break;
            case GameDrawCapture.DrawKind.DrawIndexedInstanced:
                ctx->DrawIndexedInstanced(args.Count, args.Instances, args.Start, args.BaseVertex, args.StartInstance);
                break;
        }
    }

    private bool Ensure(RenderDevice device, in GameDrawCapture.TargetInfo depth, in GameDrawCapture.TargetInfo normalTarget)
    {
        D3D11_TEXTURE2D_DESC depthDesc;
        ((ID3D11Texture2D*)depth.Resource)->GetDesc(&depthDesc);
        depthDesc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        depthDesc.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        depthDesc.CPUAccessFlags = 0;
        depthDesc.MiscFlags = 0;

        D3D11_TEXTURE2D_DESC normalDesc;
        ((ID3D11Texture2D*)normalTarget.Resource)->GetDesc(&normalDesc);
        normalDesc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        normalDesc.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        normalDesc.CPUAccessFlags = 0;
        normalDesc.MiscFlags = 0;

        if (mergedDepth != null && SameShape(mergedDepthDesc, depthDesc) && mergedNormals != null && SameShape(mergedNormalsDesc, normalDesc))
            return true;

        ReleaseTextures();
        fixed (ID3D11Texture2D** p = &mergedDepth)
        {
            if (device.Device->CreateTexture2D(&depthDesc, null, p) < 0)
                return false;
        }

        fixed (ID3D11Texture2D** p = &mergedNormals)
        {
            if (device.Device->CreateTexture2D(&normalDesc, null, p) < 0)
                return false;
        }

        mergedDepthDesc = depthDesc;
        mergedNormalsDesc = normalDesc;
        return true;
    }

    private bool EnsureLinearDepth(ID3D11Device* device, nint gameTexture)
    {
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)gameTexture)->GetDesc(&desc);
        desc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        desc.BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        desc.CPUAccessFlags = 0;
        desc.MiscFlags = 0;
        if (linearDepth != null && SameShape(linearDepthDesc, desc))
            return true;

        ForgetViews((nint)linearDepth);
        ComPtrUtil.Release(ref linearDepth);
        fixed (ID3D11Texture2D** p = &linearDepth)
        {
            if (device->CreateTexture2D(&desc, null, p) < 0)
                return false;
        }

        linearDepthDesc = desc;
        return true;
    }

    private static bool SameShape(in D3D11_TEXTURE2D_DESC a, in D3D11_TEXTURE2D_DESC b)
        => a.Width == b.Width && a.Height == b.Height && a.Format == b.Format && a.MipLevels == b.MipLevels && a.ArraySize == b.ArraySize;

    private ID3D11RenderTargetView* Rtv(RenderDevice device, nint texture, DXGI_FORMAT format) => RtvOf(device.Device, texture, format);

    private ID3D11RenderTargetView* RtvOf(ID3D11Device* device, nint texture, DXGI_FORMAT format)
    {
        if (rtvs.TryGetValue((texture, format), out var cached))
            return (ID3D11RenderTargetView*)cached;

        var desc = new D3D11_RENDER_TARGET_VIEW_DESC { Format = format, ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D };
        ID3D11RenderTargetView* created = null;
        if (device->CreateRenderTargetView((ID3D11Resource*)texture, &desc, &created) < 0 || created == null)
            return null;

        rtvs[(texture, format)] = (nint)created;
        return created;
    }

    private ID3D11DepthStencilView* Dsv(RenderDevice device, DXGI_FORMAT format)
    {
        if (mergedDepthDsv != null && mergedDepthDsvFormat == format)
            return mergedDepthDsv;

        ComPtrUtil.Release(ref mergedDepthDsv);
        var desc = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = format, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
        fixed (ID3D11DepthStencilView** p = &mergedDepthDsv)
        {
            if (device.Device->CreateDepthStencilView((ID3D11Resource*)mergedDepth, &desc, p) < 0)
                return null;
        }

        mergedDepthDsvFormat = format;
        return mergedDepthDsv;
    }

    // Our texture through the view the game read its own with.
    private ID3D11ShaderResourceView* SrvOf(ID3D11Device* device, nint texture, ID3D11ShaderResourceView* like)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        like->GetDesc(&desc);
        if (srvs.TryGetValue((texture, desc.Format, desc.ViewDimension), out var cached))
            return (ID3D11ShaderResourceView*)cached;

        ID3D11ShaderResourceView* created = null;
        if (device->CreateShaderResourceView((ID3D11Resource*)texture, &desc, &created) < 0 || created == null)
            return null;

        srvs[(texture, desc.Format, desc.ViewDimension)] = (nint)created;
        return created;
    }

    private static ID3D11Device* DeviceOf(ID3D11DeviceContext* ctx)
    {
        ID3D11Device* device = null;
        ctx->GetDevice(&device);
        return device;
    }

    private static nint ViewResource(ID3D11View* view)
    {
        if (view == null)
            return 0;

        ID3D11Resource* resource = null;
        view->GetResource(&resource);
        if (resource == null)
            return 0;

        resource->Release();
        return (nint)resource;
    }

    private void ForgetViews(nint texture)
    {
        var drop = new List<(nint, DXGI_FORMAT, D3D_SRV_DIMENSION)>();
        foreach (var (key, view) in srvs)
        {
            if (key.Texture == texture)
            {
                ((IUnknown*)view)->Release();
                drop.Add(key);
            }
        }

        foreach (var key in drop)
            srvs.Remove(key);

        var dropRtv = new List<(nint, DXGI_FORMAT)>();
        foreach (var (key, view) in rtvs)
        {
            if (key.Texture == texture)
            {
                ((IUnknown*)view)->Release();
                dropRtv.Add(key);
            }
        }

        foreach (var key in dropRtv)
            rtvs.Remove(key);
    }

    private void ReleaseTextures()
    {
        ForgetViews((nint)mergedDepth);
        ForgetViews((nint)mergedNormals);
        ComPtrUtil.Release(ref mergedDepthDsv);
        ComPtrUtil.Release(ref mergedDepth);
        ComPtrUtil.Release(ref mergedNormals);
        window = Window.Idle;
    }

    public void Dispose()
    {
        ReleaseTextures();
        ForgetViews((nint)linearDepth);
        ComPtrUtil.Release(ref linearDepth);
        foreach (var view in srvs.Values)
            ((IUnknown*)view)->Release();
        srvs.Clear();
        foreach (var view in rtvs.Values)
            ((IUnknown*)view)->Release();
        rtvs.Clear();
    }
}
