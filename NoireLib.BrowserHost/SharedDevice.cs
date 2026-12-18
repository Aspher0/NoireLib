using System;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_RESOURCE_MISC_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.D3D_DRIVER_TYPE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace NoireLib.BrowserHost;

/// <summary>The D3D11 device the host paints with, on the game's adapter, so its shared textures open on the game's device.</summary>
public sealed unsafe class SharedDevice : IDisposable
{
    private readonly object sync = new();
    private ID3D11Device* device;
    private ID3D11DeviceContext* context;

    /// <summary>Whether the device exists.</summary>
    public bool IsAvailable => device != null;

    /// <summary>Creates the device on the adapter with that LUID, or the default adapter for 0; null when none can be made.</summary>
    public static SharedDevice? Create(long adapterLuid)
    {
        IDXGIFactory1* factory = null;
        IDXGIAdapter1* adapter = null;
        try
        {
            if (CreateDXGIFactory1(__uuidof<IDXGIFactory1>(), (void**)&factory) < 0 || factory == null)
                return null;

            if (adapterLuid != 0)
            {
                for (uint i = 0; ; i++)
                {
                    IDXGIAdapter1* candidate = null;
                    if (factory->EnumAdapters1(i, &candidate) < 0 || candidate == null)
                        break;

                    DXGI_ADAPTER_DESC1 desc;
                    candidate->GetDesc1(&desc);
                    var luid = ((long)desc.AdapterLuid.HighPart << 32) | (uint)desc.AdapterLuid.LowPart;
                    if (luid == adapterLuid)
                    {
                        adapter = candidate;
                        break;
                    }

                    candidate->Release();
                }

                if (adapter == null)
                    HostLog.Warn($"adapter {adapterLuid:X} not found, using the default one");
            }

            var levels = stackalloc D3D_FEATURE_LEVEL[2] { D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 };
            ID3D11Device* created = null;
            ID3D11DeviceContext* createdContext = null;
            var hr = D3D11CreateDevice(
                (IDXGIAdapter*)adapter,
                adapter != null ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE,
                HMODULE.NULL,
                (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                levels, 2,
                D3D11_SDK_VERSION,
                &created, null, &createdContext);
            if (hr < 0 || created == null)
            {
                HostLog.Error($"D3D11CreateDevice failed: 0x{hr:X8}");
                return null;
            }

            return new SharedDevice { device = created, context = createdContext };
        }
        finally
        {
            if (adapter != null)
                adapter->Release();
            if (factory != null)
                factory->Release();
        }
    }

    // A BGRA texture the game device can open by handle, guarded by a keyed mutex on key 0.
    internal ID3D11Texture2D* CreateSharedTexture(int width, int height, out long handle)
    {
        handle = 0;
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET),
            MiscFlags = (uint)D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX,
        };

        ID3D11Texture2D* texture = null;
        var hr = device->CreateTexture2D(&desc, null, &texture);
        if (hr < 0 || texture == null)
        {
            HostLog.Error($"shared texture {width}x{height} failed: 0x{hr:X8}");
            return null;
        }

        IDXGIResource* resource = null;
        if (((IUnknown*)texture)->QueryInterface(__uuidof<IDXGIResource>(), (void**)&resource) >= 0 && resource != null)
        {
            HANDLE shared;
            if (resource->GetSharedHandle(&shared) >= 0)
                handle = (long)shared.Value;
            resource->Release();
        }

        if (handle == 0)
        {
            texture->Release();
            HostLog.Error("shared texture has no handle");
            return null;
        }

        Clear(texture);
        return texture;
    }

    // Dark, like a screen that is off, until the page paints. Unwritten memory would read as anything.
    private void Clear(ID3D11Texture2D* texture)
    {
        ID3D11RenderTargetView* rtv = null;
        if (device->CreateRenderTargetView((ID3D11Resource*)texture, null, &rtv) < 0 || rtv == null)
            return;

        var color = stackalloc float[4] { 0.06f, 0.06f, 0.07f, 1f };
        IDXGIKeyedMutex* mutex = null;
        if (((IUnknown*)texture)->QueryInterface(__uuidof<IDXGIKeyedMutex>(), (void**)&mutex) >= 0 && mutex != null)
        {
            lock (sync)
            {
                if (mutex->AcquireSync(0, 100) >= 0)
                {
                    context->ClearRenderTargetView(rtv, color);
                    mutex->ReleaseSync(0);
                }
            }

            mutex->Release();
        }

        rtv->Release();
    }

    // A plain texture CEF's paint buffer is written into, dirty rectangle by dirty rectangle.
    internal ID3D11Texture2D* CreateViewTexture(int width, int height)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE,
        };

        ID3D11Texture2D* texture = null;
        var hr = device->CreateTexture2D(&desc, null, &texture);
        if (hr < 0)
            HostLog.Error($"view texture {width}x{height} failed: 0x{hr:X8}");
        return texture;
    }

    internal void Update(ID3D11Texture2D* texture, int x, int y, int width, int height, byte* pixels, int rowPitch)
    {
        var box = new D3D11_BOX { left = (uint)x, top = (uint)y, front = 0, right = (uint)(x + width), bottom = (uint)(y + height), back = 1 };
        lock (sync)
            context->UpdateSubresource((ID3D11Resource*)texture, 0, &box, pixels, (uint)rowPitch, 0);
    }

    // Copies under the keyed mutex so the game never samples a half-written frame.
    internal void Publish(ID3D11Texture2D* shared, ID3D11Texture2D* view)
    {
        IDXGIKeyedMutex* mutex = null;
        if (((IUnknown*)shared)->QueryInterface(__uuidof<IDXGIKeyedMutex>(), (void**)&mutex) < 0 || mutex == null)
            return;

        try
        {
            lock (sync)
            {
                if (mutex->AcquireSync(0, 16) < 0)
                    return;

                context->CopyResource((ID3D11Resource*)shared, (ID3D11Resource*)view);
                context->Flush();
                mutex->ReleaseSync(0);
            }
        }
        finally
        {
            mutex->Release();
        }
    }

    // The texture's pixels, BGRA, for a check image.
    internal byte[]? ReadBack(ID3D11Texture2D* texture, int width, int height)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };

        ID3D11Texture2D* staging = null;
        if (device->CreateTexture2D(&desc, null, &staging) < 0 || staging == null)
            return null;

        try
        {
            var pixels = new byte[width * height * 4];
            lock (sync)
            {
                context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)texture);
                D3D11_MAPPED_SUBRESOURCE mapped;
                if (context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0)
                    return null;

                fixed (byte* dst = pixels)
                {
                    for (var y = 0; y < height; y++)
                        Buffer.MemoryCopy((byte*)mapped.pData + y * mapped.RowPitch, dst + y * width * 4, width * 4, width * 4);
                }

                context->Unmap((ID3D11Resource*)staging, 0);
            }

            return pixels;
        }
        finally
        {
            staging->Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (context != null)
        {
            context->Release();
            context = null;
        }

        if (device != null)
        {
            device->Release();
            device = null;
        }
    }
}
