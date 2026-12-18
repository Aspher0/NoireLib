using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using NoireLib.Draw3D.Core;
using System;
using System.Threading;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace NoireLib.Draw3D.Assets;

/// <summary>Produces <see cref="GpuTexture"/>s through Dalamud's texture pipeline. The caller disposes every returned texture.</summary>
public static class TextureLoader
{
    /// <summary>Bridges an existing Dalamud texture wrap into a material-ready texture sharing its low-level resource.</summary>
    /// <param name="wrap">The source wrap. Can be disposed freely after this call.</param>
    /// <returns>The bridged texture, or null when the handle is not a D3D11 SRV (logged once).</returns>
    public static unsafe GpuTexture? FromWrap(IDalamudTextureWrap wrap)
    {
        ArgumentNullException.ThrowIfNull(wrap);
        NoireDraw3D.EnsureInitialized();

        var shared = wrap.CreateWrapSharingLowLevelResource();
        if (!ComPtrUtil.TryQi<ID3D11ShaderResourceView>((IUnknown*)(nint)shared.Handle.Handle, out var srv))
        {
            shared.Dispose();
            NoireLogger.LogError("TextureLoader: the wrap handle is not an ID3D11ShaderResourceView. Cannot bridge.", "[Draw3D] ");
            return null;
        }

        // The texture keeps the shared wrap alive until disposed.
        var tex = GpuTexture.FromSrv(srv.Get(), wrap.Width, wrap.Height, addRef: true, ownedWrap: shared);
        srv.Dispose();
        return tex;
    }

    /// <summary>
    /// Bridges a Dalamud texture wrap like <see cref="FromWrap"/>, first expanding a grayscale or alpha-only
    /// image to four channels. A single-channel texture otherwise samples as red.
    /// </summary>
    /// <param name="wrap">The source wrap. Can be disposed freely after this call.</param>
    /// <param name="ct">Optional cancellation token.</param>
    /// <returns>The texture, or null when the handle is not a D3D11 SRV (logged once).</returns>
    public static async Task<GpuTexture?> FromWrapAsync(IDalamudTextureWrap wrap, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wrap);
        NoireDraw3D.EnsureInitialized();

        if (!IsSingleChannel((int)ReadFormat(wrap)))
            return FromWrap(wrap);

        try
        {
            var (spec, data) = await NoireService.TextureReadbackProvider.GetRawImageAsync(wrap, leaveWrapOpen: true, cancellationToken: ct).ConfigureAwait(false);
            var rgba = ExpandToRgba(data, spec.Width, spec.Height, spec.Pitch, spec.DxgiFormat);
            if (rgba != null)
                return FromRgba(rgba, spec.Width, spec.Height);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NoireLogger.LogError(ex, "TextureLoader: a single-channel image could not be expanded. It samples as red.", "[Draw3D] ");
        }

        return FromWrap(wrap);
    }

    private static unsafe DXGI_FORMAT ReadFormat(IDalamudTextureWrap wrap)
    {
        if (!ComPtrUtil.TryQi<ID3D11ShaderResourceView>((IUnknown*)(nint)wrap.Handle.Handle, out var srv))
            return DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;

        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        srv.Get()->GetDesc(&desc);
        srv.Dispose();
        return desc.Format;
    }

    // DXGI format values, as Dalamud's raw image specification carries them.
    internal const int FormatR8G8 = (int)DXGI_FORMAT.DXGI_FORMAT_R8G8_UNORM;
    internal const int FormatR16 = (int)DXGI_FORMAT.DXGI_FORMAT_R16_UNORM;
    internal const int FormatR8 = (int)DXGI_FORMAT.DXGI_FORMAT_R8_UNORM;
    internal const int FormatA8 = (int)DXGI_FORMAT.DXGI_FORMAT_A8_UNORM;

    internal static bool IsSingleChannel(int format) => format is FormatR8 or FormatA8 or FormatR8G8 or FormatR16;

    // Gray goes to all three color channels. A second channel, or an alpha-only image, is the alpha.
    internal static byte[]? ExpandToRgba(ReadOnlySpan<byte> data, int width, int height, int pitch, int format)
    {
        var bytesPerPixel = format is FormatR8 or FormatA8 ? 1 : 2;
        if (!IsSingleChannel(format) || width <= 0 || height <= 0 || pitch < width * bytesPerPixel || data.Length < (pitch * (height - 1)) + (width * bytesPerPixel))
            return null;

        var rgba = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var row = data.Slice(y * pitch, width * bytesPerPixel);
            var o = y * width * 4;
            for (var x = 0; x < width; x++, o += 4)
            {
                byte gray, alpha = 255;
                switch (format)
                {
                    case FormatA8:
                        gray = 255;
                        alpha = row[x];
                        break;
                    case FormatR8G8:
                        gray = row[x * 2];
                        alpha = row[(x * 2) + 1];
                        break;
                    case FormatR16:
                        gray = row[(x * 2) + 1]; // little-endian high byte
                        break;
                    default:
                        gray = row[x];
                        break;
                }

                rgba[o] = gray;
                rgba[o + 1] = gray;
                rgba[o + 2] = gray;
                rgba[o + 3] = alpha;
            }
        }

        return rgba;
    }

    /// <summary>Creates a texture from raw RGBA8 pixels (synchronous, any thread).</summary>
    /// <param name="rgbaPixels">Pixel data, row-major, width*height*4 bytes.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    public static GpuTexture FromRgba(ReadOnlySpan<byte> rgbaPixels, int width, int height)
        => GpuTexture.CreateFromPixels(NoireDraw3D.RequireDevice(), rgbaPixels, width, height);

    /// <summary>Loads an image file (.png, .tex, and other well-known formats) from disk.</summary>
    /// <param name="path">Absolute file path.</param>
    /// <param name="ct">Optional cancellation token.</param>
    public static async Task<GpuTexture?> FromFileAsync(string path, CancellationToken ct = default)
    {
        NoireDraw3D.EnsureInitialized();
        using var wrap = await NoireService.TextureProvider.CreateFromImageAsync(await System.IO.File.ReadAllBytesAsync(path, ct), cancellationToken: ct).ConfigureAwait(false);
        return await FromWrapAsync(wrap, ct).ConfigureAwait(false);
    }

    /// <summary>Decodes image bytes (.png, .tex, and other well-known formats).</summary>
    /// <param name="bytes">Encoded image bytes.</param>
    /// <param name="ct">Optional cancellation token.</param>
    public static async Task<GpuTexture?> FromBytesAsync(byte[] bytes, CancellationToken ct = default)
    {
        NoireDraw3D.EnsureInitialized();
        using var wrap = await NoireService.TextureProvider.CreateFromImageAsync(bytes, cancellationToken: ct).ConfigureAwait(false);
        return await FromWrapAsync(wrap, ct).ConfigureAwait(false);
    }

    /// <summary>Loads a game icon by id.</summary>
    /// <param name="iconId">The icon id.</param>
    /// <param name="ct">Optional cancellation token.</param>
    public static async Task<GpuTexture?> FromGameIconAsync(uint iconId, CancellationToken ct = default)
    {
        NoireDraw3D.EnsureInitialized();
        using var wrap = await NoireService.TextureProvider.GetFromGameIcon(new GameIconLookup(iconId)).RentAsync(ct).ConfigureAwait(false);
        return FromWrap(wrap);
    }

    /// <summary>Loads a texture from a game path (e.g. <c>ui/uld/...</c> .tex).</summary>
    /// <param name="gamePath">The internal game path.</param>
    /// <param name="ct">Optional cancellation token.</param>
    public static async Task<GpuTexture?> FromGamePathAsync(string gamePath, CancellationToken ct = default)
    {
        NoireDraw3D.EnsureInitialized();
        using var wrap = await NoireService.TextureProvider.GetFromGame(gamePath).RentAsync(ct).ConfigureAwait(false);
        return FromWrap(wrap);
    }
}

/// <summary>Opens textures another process renders into DXGI shared handles. The keyed mutex is handled per frame.</summary>
public static unsafe class ExternalTexture
{
    /// <summary>Opens a shared texture. NT handles need ID3D11Device1.</summary>
    /// <param name="handle">The shared handle from the producing process.</param>
    /// <param name="ntHandle">Whether the handle is an NT handle (D3D11.1 sharing) or a legacy KMT handle.</param>
    /// <returns>The texture, or null on failure (logged).</returns>
    public static GpuTexture? FromSharedHandle(nint handle, bool ntHandle)
    {
        if (handle == 0)
            return null;

        var device = NoireDraw3D.RequireDevice();

        ID3D11Texture2D* texture = null;
        HRESULT hr;
        if (ntHandle)
        {
            var device1 = device.Device1;
            if (device1 == null)
            {
                NoireLogger.LogError("ExternalTexture: NT-handle sharing requires ID3D11Device1, which this device does not expose.", "[Draw3D] ");
                return null;
            }

            hr = device1->OpenSharedResource1((HANDLE)handle, __uuidof<ID3D11Texture2D>(), (void**)&texture);
        }
        else
        {
            hr = device.Device->OpenSharedResource((HANDLE)handle, __uuidof<ID3D11Texture2D>(), (void**)&texture);
        }

        if (hr < 0 || texture == null)
        {
            NoireLogger.LogError($"ExternalTexture: OpenSharedResource failed (hr=0x{(int)hr:X8}).", "[Draw3D] ");
            return null;
        }

        D3D11_TEXTURE2D_DESC desc;
        texture->GetDesc(&desc);

        // The draws read a private copy, refreshed under the producer's mutex once per frame.
        var copyDesc = desc;
        copyDesc.MiscFlags = 0;
        copyDesc.Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT;
        copyDesc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        copyDesc.CPUAccessFlags = 0;
        ID3D11Texture2D* copy = null;
        if (device.Device->CreateTexture2D(&copyDesc, null, &copy) < 0 || copy == null)
        {
            texture->Release();
            NoireLogger.LogError("ExternalTexture: the private copy of the shared resource could not be created.", "[Draw3D] ");
            return null;
        }

        ID3D11ShaderResourceView* srv = null;
        if (device.Device->CreateShaderResourceView((ID3D11Resource*)copy, null, &srv) < 0 || srv == null)
        {
            copy->Release();
            texture->Release();
            NoireLogger.LogError("ExternalTexture: CreateShaderResourceView failed on the shared resource's copy.", "[Draw3D] ");
            return null;
        }

        var result = GpuTexture.FromSharedResource((ID3D11Resource*)texture, (ID3D11Resource*)copy, srv, (int)desc.Width, (int)desc.Height);
        copy->Release();
        texture->Release(); // FromSharedResource AddRef'd both
        return result;
    }
}
