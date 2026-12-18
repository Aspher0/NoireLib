using System;
using System.Diagnostics;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using GameDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using GameTargets = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;
using Win32 = TerraFX.Interop.Windows.Windows;

namespace NoireLib.Helpers;

internal sealed unsafe class SceneDepthReadback : IDisposable
{
    private const int StillDrawing = unchecked((int)0x887A000A);
    private const ulong MaxStagingBytes = 64UL * 1024 * 1024;
    private const int MaxPolls = 8;
    private const int MaxMilliseconds = 250;

    private ComPtr<ID3D11Texture2D> original;
    private ComPtr<IUnknown> presentation;
    private ComPtr<ID3D11Texture2D> staging;
    private ComPtr<ID3D11DeviceContext> context;
    private SceneDepthExtent extent;
    private nint window;
    private int x, y, polls;
    private long started;
    private bool disposed;

    internal static bool TryDescribe(nint hwnd, out SceneDepthExtent extent, out SceneDepthReadStatus status)
    {
        bool success = TryAcquire(hwnd, out var texture, out var swap, out extent, out status);
        swap.Dispose();
        texture.Dispose();
        return success;
    }

    internal bool TrySubmit(nint hwnd, in SceneDepthExtent extent, int x, int y, out SceneDepthReadStatus status, Func<bool>? stillValid = null)
    {
        if (!CanSubmit(out status))
            return false;

        bool acquired = TryAcquire(hwnd, out var texture, out var swap, out var current, out status);
        try
        {
            if (!acquired)
                return false;
            if (current != extent)
                return Reject(SceneDepthReadStatus.MappingMismatch, out status);

            return TrySubmitTexture(hwnd, swap.Get(), texture.Get(), in extent, x, y, out status, stillValid);
        }
        finally
        {
            swap.Dispose();
            texture.Dispose();
        }
    }

    internal bool TryMap(out uint d24, out SceneDepthReadStatus status)
    {
        d24 = 0;
        if (!CanMap(out status))
            return false;

        bool acquired = TryAcquire(window, out var texture, out var swap, out var current, out status);
        try
        {
            if (!acquired)
                return Finish(status == SceneDepthReadStatus.DeviceError ? status : SceneDepthReadStatus.SourceChanged, out status);

            return TryMapTexture(window, swap.Get(), texture.Get(), in current, out d24, out status);
        }
        finally
        {
            swap.Dispose();
            texture.Dispose();
        }
    }

    private static bool TryAcquire(nint hwnd, out ComPtr<ID3D11Texture2D> texture, out ComPtr<IUnknown> swap,
        out SceneDepthExtent current, out SceneDepthReadStatus status)
    {
        texture = default;
        swap = default;
        current = default;
        if (hwnd == 0)
            return Reject(SceneDepthReadStatus.Unavailable, out status);

        var kernel = GameDevice.Instance();
        var targets = GameTargets.Instance();
        if (kernel == null || kernel->SwapChain == null || targets == null)
            return Reject(SceneDepthReadStatus.Unavailable, out status);
        if ((nint)kernel->hWnd != hwnd)
            return Reject(SceneDepthReadStatus.SourceChanged, out status);

        var chain = kernel->SwapChain;
        var depth = targets->DepthStencil;
        if (depth == null || depth->D3D11Texture2D == null || chain->DXGISwapChain == null ||
            chain->BackBuffer == null || chain->BackBuffer->D3D11Texture2D == null)
            return Reject(SceneDepthReadStatus.Unavailable, out status);

        RECT client;
        uint process;
        if (!Win32.GetClientRect((HWND)hwnd, &client) ||
            Win32.GetWindowThreadProcessId((HWND)hwnd, &process) == 0 || process != (uint)Environment.ProcessId)
            return Reject(SceneDepthReadStatus.Unavailable, out status);

        var dxgi = (IDXGISwapChain*)chain->DXGISwapChain;
        DXGI_SWAP_CHAIN_DESC swapDesc;
        if (dxgi->GetDesc(&swapDesc) < 0)
            return Reject(SceneDepthReadStatus.DeviceError, out status);
        if ((nint)swapDesc.OutputWindow != hwnd)
            return Reject(SceneDepthReadStatus.SourceChanged, out status);

        var back = (ID3D11Texture2D*)chain->BackBuffer->D3D11Texture2D;
        var src = (ID3D11Texture2D*)depth->D3D11Texture2D;
        D3D11_TEXTURE2D_DESC backDesc, srcDesc;
        back->GetDesc(&backDesc);
        src->GetDesc(&srcDesc);
        if (chain->Width != backDesc.Width || chain->Height != backDesc.Height ||
            (depth->AllocatedWidth != 0 && depth->AllocatedWidth != srcDesc.Width) ||
            (depth->AllocatedHeight != 0 && depth->AllocatedHeight != srcDesc.Height))
            return Reject(SceneDepthReadStatus.MappingMismatch, out status);

        var sizes = new SceneDepthExtent((int)depth->ActualWidth, (int)depth->ActualHeight,
            (int)srcDesc.Width, (int)srcDesc.Height, (int)chain->Width, (int)chain->Height,
            client.right - client.left, client.bottom - client.top);
        if (!Validate(in srcDesc, in sizes, out status))
            return false;

        using ComPtr<ID3D11Device> srcDevice = default;
        using ComPtr<ID3D11Device> backDevice = default;
        src->GetDevice(srcDevice.GetAddressOf());
        back->GetDevice(backDevice.GetAddressOf());
        if (srcDevice.Get() == null || srcDevice.Get() != backDevice.Get())
            return Reject(SceneDepthReadStatus.SourceChanged, out status);
        using ComPtr<ID3D11Device> chainDevice = default;
        if (dxgi->GetDevice(Win32.__uuidof<ID3D11Device>(), (void**)chainDevice.GetAddressOf()) < 0 ||
            chainDevice.Get() != srcDevice.Get())
            return Reject(SceneDepthReadStatus.SourceChanged, out status);

        if (dxgi->QueryInterface(Win32.__uuidof<IUnknown>(), (void**)swap.GetAddressOf()) < 0 || swap.Get() == null)
            return Reject(SceneDepthReadStatus.DeviceError, out status);

        src->AddRef();
        texture.Attach(src);
        current = sizes;
        status = SceneDepthReadStatus.Busy;
        return true;
    }

    private static bool Validate(in D3D11_TEXTURE2D_DESC desc, in SceneDepthExtent sizes, out SceneDepthReadStatus status)
    {
        if (sizes.ActiveWidth <= 0 || sizes.ActiveHeight <= 0 || sizes.BackWidth <= 0 || sizes.BackHeight <= 0 ||
            sizes.ClientWidth <= 0 || sizes.ClientHeight <= 0 || sizes.AllocatedWidth <= 0 || sizes.AllocatedHeight <= 0 ||
            sizes.ActiveWidth > sizes.AllocatedWidth || sizes.ActiveHeight > sizes.AllocatedHeight ||
            desc.Width != (uint)sizes.AllocatedWidth || desc.Height != (uint)sizes.AllocatedHeight)
            return Reject(SceneDepthReadStatus.MappingMismatch, out status);
        if ((ulong)desc.Width * desc.Height > MaxStagingBytes / sizeof(uint) ||
            desc.Usage != D3D11_USAGE.D3D11_USAGE_DEFAULT || desc.MiscFlags != 0 || desc.MipLevels != 1 || desc.ArraySize != 1 ||
            desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0 ||
            (desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL) == 0 ||
            desc.Format is not (DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT))
            return Reject(SceneDepthReadStatus.Unsupported, out status);

        status = SceneDepthReadStatus.Busy;
        return true;
    }

    internal bool TrySubmitTexture(nint hwnd, IUnknown* swap, ID3D11Texture2D* source, in SceneDepthExtent sizes,
        int x, int y, out SceneDepthReadStatus status, Func<bool>? stillValid = null)
    {
        if (!CanSubmit(out status))
            return false;
        if (source == null || swap == null || hwnd == 0)
            return Reject(SceneDepthReadStatus.Unavailable, out status);
        if (x < 0 || y < 0 || x >= sizes.ActiveWidth || y >= sizes.ActiveHeight)
            return Reject(SceneDepthReadStatus.InvalidTexel, out status);

        D3D11_TEXTURE2D_DESC desc;
        source->GetDesc(&desc);
        if (!Validate(in desc, in sizes, out status))
            return false;

        using ComPtr<ID3D11Device> device = default;
        source->GetDevice(device.GetAddressOf());
        if (device.Get() == null)
            return Reject(SceneDepthReadStatus.DeviceError, out status);
        if (device.Get()->GetFeatureLevel() < D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 ||
            (device.Get()->GetCreationFlags() & (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_SINGLETHREADED) != 0)
            return Reject(SceneDepthReadStatus.Unsupported, out status);
        if (device.Get()->GetDeviceRemovedReason() < 0)
            return Reject(SceneDepthReadStatus.DeviceError, out status);

        using ComPtr<ID3D11DeviceContext> ctx = default;
        device.Get()->GetImmediateContext(ctx.GetAddressOf());
        if (ctx.Get() == null || ctx.Get()->GetType() != D3D11_DEVICE_CONTEXT_TYPE.D3D11_DEVICE_CONTEXT_IMMEDIATE)
            return Reject(SceneDepthReadStatus.DeviceError, out status);

        var dst = desc;
        dst.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        dst.Format = DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS;
        dst.BindFlags = 0;
        dst.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        dst.MiscFlags = 0;
        using ComPtr<ID3D11Texture2D> copy = default;
        if (device.Get()->CreateTexture2D(&dst, null, copy.GetAddressOf()) < 0 || copy.Get() == null)
            return Reject(SceneDepthReadStatus.DeviceError, out status);

        if (stillValid != null && !stillValid())
            return Reject(SceneDepthReadStatus.PointerUnavailable, out status);
        if (!CanSubmit(out status))
            return false;

        ctx.Get()->CopyResource((ID3D11Resource*)copy.Get(), (ID3D11Resource*)source);
        // Keep both identities alive so equal pointer values cannot refer to recycled objects on the next callback.
        source->AddRef();
        original.Attach(source);
        swap->AddRef();
        presentation.Attach(swap);
        staging.Attach(copy.Detach());
        context.Attach(ctx.Detach());
        window = hwnd;
        extent = sizes;
        this.x = x;
        this.y = y;
        polls = 0;
        started = Stopwatch.GetTimestamp();
        status = SceneDepthReadStatus.Busy;
        return true;
    }

    internal bool TryMapTexture(nint hwnd, IUnknown* swap, ID3D11Texture2D* source, in SceneDepthExtent current,
        out uint d24, out SceneDepthReadStatus status)
    {
        d24 = 0;
        if (!CanMap(out status))
            return false;
        if (hwnd != window || swap != presentation.Get() || source != original.Get() || current != extent)
            return Finish(SceneDepthReadStatus.SourceChanged, out status);
        if (++polls > MaxPolls)
            return Finish(SceneDepthReadStatus.TimedOut, out status);

        D3D11_MAPPED_SUBRESOURCE mapped;
        int hr = context.Get()->Map((ID3D11Resource*)staging.Get(), 0, D3D11_MAP.D3D11_MAP_READ,
            (uint)D3D11_MAP_FLAG.D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
        if (hr == StillDrawing)
            return Reject(SceneDepthReadStatus.Busy, out status);
        if (hr < 0)
            return Finish(SceneDepthReadStatus.DeviceError, out status);
        try
        {
            if (mapped.pData == null || mapped.RowPitch < (uint)extent.AllocatedWidth * sizeof(uint))
                return Reject(SceneDepthReadStatus.DeviceError, out status);

            nuint offset = (nuint)(uint)y * mapped.RowPitch + (nuint)(uint)x * sizeof(uint);
            d24 = *(uint*)((byte*)mapped.pData + offset) & 0x00FFFFFFu;
            status = SceneDepthReadStatus.Observed;
            return true;
        }
        finally
        {
            context.Get()->Unmap((ID3D11Resource*)staging.Get(), 0);
            Release();
        }
    }

    private bool CanSubmit(out SceneDepthReadStatus status)
    {
        status = disposed ? SceneDepthReadStatus.Cancelled : SceneDepthReadStatus.Busy;
        return !disposed && staging.Get() == null;
    }

    private bool CanMap(out SceneDepthReadStatus status)
    {
        if (disposed || staging.Get() == null)
            return Reject(disposed ? SceneDepthReadStatus.Cancelled : SceneDepthReadStatus.Unavailable, out status);
        if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > MaxMilliseconds)
            return Finish(SceneDepthReadStatus.TimedOut, out status);

        status = SceneDepthReadStatus.Busy;
        return true;
    }

    private bool Finish(SceneDepthReadStatus result, out SceneDepthReadStatus status)
    {
        Release();
        return Reject(result, out status);
    }

    private static bool Reject(SceneDepthReadStatus result, out SceneDepthReadStatus status)
    {
        status = result;
        return false;
    }

    private void Release()
    {
        context.Dispose();
        context = default;
        staging.Dispose();
        staging = default;
        original.Dispose();
        original = default;
        presentation.Dispose();
        presentation = default;
    }

    public void Dispose()
    {
        disposed = true;
        Release();
    }
}
