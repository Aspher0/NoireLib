using System.Collections.Generic;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// The replay reads the game's own textures (shadow maps, LUTs) at present time, not when the game drew. Most hold
// still. The dynamic shadow map does not: the game renders a light's character shadows into it, draws that light, then
// renders the next light's into the same texture. Before the game writes to a texture that recorded draws have read
// since its last write, a copy is kept, and those draws replay with the copy: each reads the texture as the game did.
internal sealed unsafe partial class GameDrawCapture
{
    private readonly record struct PendingRead(nint Resource, Record Record, int Slot);

    // A copy and its views, reused frame after frame.
    private sealed class KeptTexture
    {
        public nint Texture;
        public readonly Dictionary<(DXGI_FORMAT Format, D3D_SRV_DIMENSION Dimension), nint> Views = new();

        public void Release()
        {
            foreach (var view in Views.Values)
                ((IUnknown*)view)->Release();
            Views.Clear();
            ReleaseUnknown(ref Texture);
        }
    }

    private sealed class KeptPool
    {
        public readonly List<KeptTexture> Textures = new();
        public int Used;
    }

    private readonly List<PendingRead> pendingReads = new();
    private readonly Dictionary<nint, int> pendingCounts = new();
    private readonly Dictionary<(uint Width, uint Height, DXGI_FORMAT Format, uint Mips, uint Array), KeptPool> keptPools = new();
    private int keptThisFrame;

    // Copies this frame kept of textures the game rewrote after recorded draws read them. Still the drawn frame's at
    // present time: it resets at the next frame's first capture event.
    public int KeptThisFrame => keptThisFrame;

    // A recorded lighting draw reads the game's textures that are neither ours nor screen-sized as they are now.
    private void NoteReads(Record record)
    {
        for (var slot = 0; slot < MaxResources; slot++)
        {
            var resource = ResourceOf((ID3D11ShaderResourceView*)record.PsSrvs[slot]);
            if (resource == 0)
                continue;

            if (!pendingCounts.TryGetValue(resource, out var count))
            {
                D3D11_RESOURCE_DIMENSION dimension;
                ((ID3D11Resource*)resource)->GetType(&dimension);
                if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
                    continue;

                D3D11_TEXTURE2D_DESC desc;
                ((ID3D11Texture2D*)resource)->GetDesc(&desc);
                var screenSized = gbufferTargetCount > 0 && desc.Width == gbufferTargets[0].Width && desc.Height == gbufferTargets[0].Height;
                if (screenSized || desc.SampleDesc.Count > 1)
                    continue;
            }

            pendingCounts[resource] = count + 1;
            pendingReads.Add(new PendingRead(resource, record, slot));
        }
    }

    // The game is about to write to these targets.
    public void OnGameTargets(ID3D11DeviceContext* ctx, uint numViews, nint ppRtvs, nint pDsv)
    {
        if (timelineOpen)
            LogBind("bind", numViews, ppRtvs, pDsv);

        var views = (ID3D11View**)ppRtvs;
        for (var i = 0; views != null && i < numViews; i++)
        {
            if (ViewResource(views[i]) is var target and not 0)
                frameTargets.Add(target);
        }

        if (pendingCounts.Count == 0)
            return;

        for (var i = 0; views != null && i < numViews; i++)
            Keep(ctx, ViewResource(views[i]));

        Keep(ctx, ViewResource((ID3D11View*)pDsv));
    }

    // The game is about to clear or copy into this texture.
    public void OnGameWrite(ID3D11DeviceContext* ctx, nint resource, GameWrite kind, nint source = 0)
    {
        if (timelineOpen)
            LogWrite(resource, kind, source);

        Keep(ctx, resource);
    }

    // The draws that read the texture since its last write keep it as they read it.
    private void Keep(ID3D11DeviceContext* ctx, nint resource)
    {
        if (resource == 0 || pendingCounts.Count == 0 || !pendingCounts.Remove(resource))
            return;

        var kept = Copy(ctx, resource);
        for (var i = pendingReads.Count - 1; i >= 0; i--)
        {
            var read = pendingReads[i];
            if (read.Resource != resource)
                continue;

            if (kept != null)
                read.Record.PsSrvsAsRead[read.Slot] = ViewOf(ctx, kept, (ID3D11ShaderResourceView*)read.Record.PsSrvs[read.Slot]);
            pendingReads.RemoveAt(i);
        }
    }

    private KeptTexture? Copy(ID3D11DeviceContext* ctx, nint resource)
    {
        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        var key = (desc.Width, desc.Height, desc.Format, desc.MipLevels, desc.ArraySize);
        if (!keptPools.TryGetValue(key, out var pool))
            keptPools[key] = pool = new KeptPool();

        if (pool.Used == pool.Textures.Count)
        {
            var copyDesc = desc;
            copyDesc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
            copyDesc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
            copyDesc.CPUAccessFlags = 0;
            copyDesc.MiscFlags &= (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_TEXTURECUBE;

            ID3D11Device* device = null;
            ctx->GetDevice(&device);
            ID3D11Texture2D* created = null;
            int hr = device != null ? device->CreateTexture2D(&copyDesc, null, &created) : -1;
            if (device != null)
                device->Release();
            if (hr < 0 || created == null)
                return null;

            pool.Textures.Add(new KeptTexture { Texture = (nint)created });
        }

        var kept = pool.Textures[pool.Used++];
        copyingOurs = true;
        ctx->CopyResource((ID3D11Resource*)kept.Texture, (ID3D11Resource*)resource);
        copyingOurs = false;
        var meter = Draw3DDiagnostics.ReplayMeter;
        if (meter.Enabled)
            meter.NoteNativeTextureCopy(FrameStamp, in desc);
        keptThisFrame++;
        return kept;
    }

    // The copy seen through the view the game read the texture with.
    private static nint ViewOf(ID3D11DeviceContext* ctx, KeptTexture kept, ID3D11ShaderResourceView* like)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        like->GetDesc(&desc);
        if (kept.Views.TryGetValue((desc.Format, desc.ViewDimension), out var view))
            return view;

        ID3D11Device* device = null;
        ctx->GetDevice(&device);
        ID3D11ShaderResourceView* created = null;
        int hr = device != null ? device->CreateShaderResourceView((ID3D11Resource*)kept.Texture, &desc, &created) : -1;
        if (device != null)
            device->Release();
        if (hr < 0 || created == null)
            return 0;

        kept.Views[(desc.Format, desc.ViewDimension)] = (nint)created;
        return (nint)created;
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

    private void BeginKeptFrame()
    {
        keptThisFrame = 0;
        pendingReads.Clear();
        pendingCounts.Clear();
        foreach (var pool in keptPools.Values)
            pool.Used = 0;
    }

    private void ReleaseKept()
    {
        pendingReads.Clear();
        pendingCounts.Clear();
        foreach (var pool in keptPools.Values)
        {
            foreach (var kept in pool.Textures)
                kept.Release();
        }

        keptPools.Clear();
    }
}
