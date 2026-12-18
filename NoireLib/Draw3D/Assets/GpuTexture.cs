using NoireLib.Draw3D.Core;
using System;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Assets;

/// <summary>
/// A texture usable by Draw3D materials.<br/>
/// The creator disposes it. Disposal is safe from any thread. The GPU objects are released on the render thread next frame.
/// </summary>
public sealed unsafe class GpuTexture : IDisposable
{
    private ComPtr<ID3D11ShaderResourceView> srv;
    private ComPtr<ID3D11Resource> resource;
    private ComPtr<ID3D11Resource> shared;
    private ComPtr<IDXGIKeyedMutex> keyedMutex;
    private IDisposable? ownedWrap;
    private volatile bool disposed;

    /// <summary>Texture width in pixels (0 when unknown).</summary>
    public int Width { get; }

    /// <summary>Texture height in pixels (0 when unknown).</summary>
    public int Height { get; }

    /// <summary>Whether the texture is disposed. Draws referencing it are skipped and counted.</summary>
    public bool IsDisposed => disposed;

    internal ID3D11ShaderResourceView* Srv => disposed ? null : srv.Get();

    internal nint SrvPointer => disposed ? 0 : (nint)srv.Get();

    internal bool HasKeyedMutex => !disposed && keyedMutex.Get() != null;

    private GpuTexture(int width, int height)
    {
        Width = width;
        Height = height;
    }

    // With addRef the SRV is borrowed.
    internal static GpuTexture FromSrv(ID3D11ShaderResourceView* srvPtr, int width, int height, bool addRef, IDisposable? ownedWrap = null)
    {
        var tex = new GpuTexture(width, height) { ownedWrap = ownedWrap };
        if (addRef)
            srvPtr->AddRef();
        tex.srv.Attach(srvPtr);
        return tex;
    }

    // Any thread.
    internal static GpuTexture CreateFromPixels(RenderDevice device, ReadOnlySpan<byte> rgbaPixels, int width, int height)
    {
        if (rgbaPixels.Length < width * height * 4)
            throw new ArgumentException("Pixel buffer is smaller than width*height*4.", nameof(rgbaPixels));

        var tex = new GpuTexture(width, height);
        fixed (byte* pixels = rgbaPixels)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = pixels, SysMemPitch = (uint)(width * 4) };

            ID3D11Texture2D* raw = null;
            if (device.Device->CreateTexture2D(&desc, &init, &raw) < 0 || raw == null)
                throw new InvalidOperationException("Draw3D: CreateTexture2D failed.");

            tex.resource.Attach((ID3D11Resource*)raw);
            ID3D11ShaderResourceView* srvRaw = null;
            if (device.Device->CreateShaderResourceView(tex.resource.Get(), null, &srvRaw) < 0 || srvRaw == null)
            {
                tex.resource.Dispose();
                throw new InvalidOperationException("Draw3D: CreateShaderResourceView failed.");
            }

            tex.srv.Attach(srvRaw);
        }

        return tex;
    }

    // Draws read the private copy; the shared resource is only touched under its mutex, by Refresh.
    internal static GpuTexture FromSharedResource(ID3D11Resource* sharedResource, ID3D11Resource* copyResource, ID3D11ShaderResourceView* copySrv, int width, int height)
    {
        var tex = new GpuTexture(width, height);
        sharedResource->AddRef();
        tex.shared.Attach(sharedResource);
        copyResource->AddRef();
        tex.resource.Attach(copyResource);
        tex.srv.Attach(copySrv);

        if (ComPtrUtil.TryQi<IDXGIKeyedMutex>((IUnknown*)sharedResource, out var mutex))
            tex.keyedMutex = mutex;

        return tex;
    }

    // Render thread. Takes the producer's latest frame when the mutex is free within a moment; otherwise the copy
    // from the frame before stays, and nothing blinks.
    internal void Refresh(ID3D11DeviceContext* ctx)
    {
        var m = keyedMutex.Get();
        if (disposed || m == null)
            return;

        if (m->AcquireSync(0, 2) < 0)
            return;

        ctx->CopyResource(resource.Get(), shared.Get());
        m->ReleaseSync(0);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;

        // An in-progress frame can never bind a freed view.
        var srvCopy = srv;
        var resCopy = resource;
        var sharedCopy = shared;
        var mutexCopy = keyedMutex;
        var wrapCopy = ownedWrap;
        srv = default;
        resource = default;
        shared = default;
        keyedMutex = default;
        ownedWrap = null;

        NoireDraw3D.EnqueueRelease(() =>
        {
            srvCopy.Dispose();
            resCopy.Dispose();
            sharedCopy.Dispose();
            mutexCopy.Dispose();
            wrapCopy?.Dispose();
        });
    }
}
