using System;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// Reads GPU resources back to the CPU through a staging copy. Each read waits for the GPU: for one-off learning and
// reports, never per frame.
internal static unsafe class GpuReadback
{
    // The first count floats of a buffer, or null.
    public static float[]? Floats(ID3D11Device* device, ID3D11DeviceContext* ctx, nint buffer, int count)
    {
        if (buffer == 0 || device == null || ctx == null)
            return null;

        D3D11_BUFFER_DESC desc;
        ((ID3D11Buffer*)buffer)->GetDesc(&desc);
        if (desc.ByteWidth < count * sizeof(float))
            return null;

        var staging = new D3D11_BUFFER_DESC
        {
            ByteWidth = desc.ByteWidth,
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };

        ID3D11Buffer* copy = null;
        if (device->CreateBuffer(&staging, null, &copy) < 0 || copy == null)
            return null;

        try
        {
            ctx->CopyResource((ID3D11Resource*)copy, (ID3D11Resource*)buffer);
            D3D11_MAPPED_SUBRESOURCE mapped;
            if (ctx->Map((ID3D11Resource*)copy, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0)
                return null;

            var floats = new float[count];
            new ReadOnlySpan<float>(mapped.pData, count).CopyTo(floats);
            ctx->Unmap((ID3D11Resource*)copy, 0);
            return floats;
        }
        finally
        {
            copy->Release();
        }
    }

    // The top level of each of a cube texture's six faces as rgba in 0 to 1, as a shader samples it (no alpha reads 1),
    // Direct3D face order, row by row. Eight-bit and float formats only.
    public static float[]? CubeColours(ID3D11Device* device, ID3D11DeviceContext* ctx, ID3D11ShaderResourceView* view, out int width, out int height, out string failure)
    {
        width = 0;
        height = 0;
        failure = string.Empty;
        if (view == null || device == null || ctx == null)
        {
            failure = "no view";
            return null;
        }

        D3D11_SHADER_RESOURCE_VIEW_DESC viewDesc;
        view->GetDesc(&viewDesc);
        var resource = GameDrawCapture.ResourceOf(view);
        D3D11_RESOURCE_DIMENSION dimension;
        ((ID3D11Resource*)resource)->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
        {
            failure = "not a texture";
            return null;
        }

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        var format = viewDesc.Format == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN ? desc.Format : viewDesc.Format;
        var texelBytes = TexelBytes(format);
        if (texelBytes == 0)
        {
            failure = $"format {format} not read";
            return null;
        }

        if (desc.ArraySize < 6)
        {
            failure = $"{desc.ArraySize} faces";
            return null;
        }

        var staging = new D3D11_TEXTURE2D_DESC
        {
            Width = desc.Width,
            Height = desc.Height,
            MipLevels = 1,
            ArraySize = 6,
            Format = desc.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };

        ID3D11Texture2D* copy = null;
        if (device->CreateTexture2D(&staging, null, &copy) < 0 || copy == null)
        {
            failure = "no staging copy";
            return null;
        }

        try
        {
            width = (int)desc.Width;
            height = (int)desc.Height;
            var colours = new float[6 * width * height * 4];
            for (var face = 0u; face < 6; face++)
                ctx->CopySubresourceRegion((ID3D11Resource*)copy, face, 0, 0, 0, (ID3D11Resource*)resource, face * desc.MipLevels, null);

            for (var face = 0u; face < 6; face++)
            {
                D3D11_MAPPED_SUBRESOURCE mapped;
                if (ctx->Map((ID3D11Resource*)copy, face, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0)
                {
                    failure = "map failed";
                    return null;
                }

                for (var y = 0; y < height; y++)
                {
                    var row = (byte*)mapped.pData + (y * mapped.RowPitch);
                    for (var x = 0; x < width; x++)
                    {
                        var at = (((int)face * height + y) * width + x) * 4;
                        Decode(format, row + (x * texelBytes), out colours[at], out colours[at + 1], out colours[at + 2], out colours[at + 3]);
                    }
                }

                ctx->Unmap((ID3D11Resource*)copy, face);
            }

            return colours;
        }
        finally
        {
            copy->Release();
        }
    }

    private static int TexelBytes(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB or DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS
            or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS
            or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM_SRGB => 4,
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT => 8,
        DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT => 16,
        _ => 0,
    };

    private static void Decode(DXGI_FORMAT format, byte* texel, out float r, out float g, out float b, out float a)
    {
        switch (format)
        {
            case DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS:
                b = texel[0] / 255f;
                g = texel[1] / 255f;
                r = texel[2] / 255f;
                a = texel[3] / 255f;
                break;
            case DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8X8_UNORM_SRGB:
                b = texel[0] / 255f;
                g = texel[1] / 255f;
                r = texel[2] / 255f;
                a = 1f;
                break;
            case DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT:
                r = (float)((Half*)texel)[0];
                g = (float)((Half*)texel)[1];
                b = (float)((Half*)texel)[2];
                a = (float)((Half*)texel)[3];
                break;
            case DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT:
                r = ((float*)texel)[0];
                g = ((float*)texel)[1];
                b = ((float*)texel)[2];
                a = ((float*)texel)[3];
                break;
            default:
                r = texel[0] / 255f;
                g = texel[1] / 255f;
                b = texel[2] / 255f;
                a = texel[3] / 255f;
                break;
        }
    }
}
