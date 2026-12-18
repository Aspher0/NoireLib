using System;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// Copies of the game's first two G-buffer targets as its geometry pass ends: the surface normal with the shading model,
// and the material scalars. Game-lit decals light the game's surface under them through these.
internal sealed unsafe class GBufferSnapshot : IDisposable
{
    private readonly Target normalId = new();
    private readonly Target material = new();

    public ID3D11ShaderResourceView* NormalIdSrv => normalId.Srv;

    public ID3D11ShaderResourceView* MaterialSrv => material.Srv;

    // The present counter of the frame the copies were last taken in.
    public long TakenFrame { get; private set; } = -1;

    // Render thread, inside the tap, with the G-buffer targets still bound.
    public bool Take(RenderDevice device, ID3D11DeviceContext* ctx, long frame)
    {
        var rtvs = stackalloc ID3D11RenderTargetView*[2];
        ctx->OMGetRenderTargets(2, rtvs, null);
        try
        {
            if (!normalId.Copy(device, ctx, rtvs[0]) || !material.Copy(device, ctx, rtvs[1]))
                return false;

            TakenFrame = frame;
            return true;
        }
        finally
        {
            for (var i = 0; i < 2; i++)
            {
                if (rtvs[i] != null)
                    rtvs[i]->Release();
            }
        }
    }

    public void Dispose()
    {
        normalId.Dispose();
        material.Dispose();
        TakenFrame = -1;
    }

    private sealed class Target : IDisposable
    {
        private ID3D11Texture2D* texture;
        private ID3D11ShaderResourceView* srv;
        private D3D11_TEXTURE2D_DESC desc;
        private DXGI_FORMAT viewFormat;

        public ID3D11ShaderResourceView* Srv => srv;

        public bool Copy(RenderDevice device, ID3D11DeviceContext* ctx, ID3D11RenderTargetView* rtv)
        {
            if (rtv == null)
                return false;

            ID3D11Resource* resource = null;
            rtv->GetResource(&resource);
            if (resource == null)
                return false;

            try
            {
                D3D11_RENDER_TARGET_VIEW_DESC rtvDesc;
                rtv->GetDesc(&rtvDesc);
                D3D11_TEXTURE2D_DESC gameDesc;
                ((ID3D11Texture2D*)resource)->GetDesc(&gameDesc);
                if (!Ensure(device, in gameDesc, rtvDesc.Format))
                    return false;

                ctx->CopyResource((ID3D11Resource*)texture, resource);
                return true;
            }
            finally
            {
                resource->Release();
            }
        }

        private bool Ensure(RenderDevice device, in D3D11_TEXTURE2D_DESC gameDesc, DXGI_FORMAT format)
        {
            if (texture != null && desc.Width == gameDesc.Width && desc.Height == gameDesc.Height && desc.Format == gameDesc.Format && viewFormat == format)
                return true;

            Dispose();
            desc = new D3D11_TEXTURE2D_DESC
            {
                Width = gameDesc.Width,
                Height = gameDesc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = gameDesc.Format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };

            fixed (D3D11_TEXTURE2D_DESC* p = &desc)
            fixed (ID3D11Texture2D** t = &texture)
            {
                if (device.Device->CreateTexture2D(p, null, t) < 0)
                    return false;
            }

            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = format,
                ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D,
            };
            srvDesc.Texture2D.MipLevels = 1;
            fixed (ID3D11ShaderResourceView** s = &srv)
            {
                if (device.Device->CreateShaderResourceView((ID3D11Resource*)texture, &srvDesc, s) < 0)
                {
                    Dispose();
                    return false;
                }
            }

            viewFormat = format;
            return true;
        }

        public void Dispose()
        {
            ComPtrUtil.Release(ref srv);
            ComPtrUtil.Release(ref texture);
            desc = default;
            viewFormat = default;
        }
    }
}
