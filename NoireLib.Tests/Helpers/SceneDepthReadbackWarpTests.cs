using FluentAssertions;
using NoireLib.Helpers;
using System;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Exercises the original depth resource readback against offscreen D3D11 WARP textures.</summary>
public sealed unsafe class SceneDepthReadbackWarpTests
{
    private static readonly SceneDepthExtent Extent = new(3, 2, 4, 2, 3, 2, 3, 2);

    [Theory]
    [InlineData(DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS)]
    [InlineData(DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT)]
    public void TryMap_SourceClearedAfterCopy_ReturnsSelectedOriginalD24(DXGI_FORMAT format)
    {
        using var gpu = new Surface(format);
        using var read = new SceneDepthReadback();
        gpu.Queue(read, out _).Should().BeTrue();
        gpu.Context->ClearDepthStencilView(gpu.View, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 1, 0);

        gpu.Read(read).Should().Be(0x736A31u);
        gpu.Queue(read, out _).Should().BeTrue();
        gpu.Read(read).Should().Be(0xFFFFFFu);
    }

    [Fact]
    public void TryMap_OriginalReplacedAtSameSize_RejectsPreviousResult()
    {
        using var gpu = new Surface();
        using var read = new SceneDepthReadback();
        gpu.Queue(read, out _).Should().BeTrue();
        using ComPtr<ID3D11Texture2D> replacement = default;
        D3D11_TEXTURE2D_DESC desc;
        gpu.Texture->GetDesc(&desc);
        ((int)gpu.Device->CreateTexture2D(&desc, null, replacement.GetAddressOf())).Should().BeGreaterThanOrEqualTo(0);

        read.TryMapTexture(1, (IUnknown*)gpu.Context, replacement.Get(), Extent, out uint raw, out var status).Should().BeFalse();
        status.Should().Be(SceneDepthReadStatus.SourceChanged);
        raw.Should().Be(0);
        read.TryMap(out _, out status).Should().BeFalse();
        status.Should().Be(SceneDepthReadStatus.Unavailable);
    }

    [Fact]
    public void TrySubmit_LatePointerVeto_LeavesNoPendingCopy()
    {
        using var gpu = new Surface();
        using var read = new SceneDepthReadback();
        gpu.Queue(read, out var status, static () => false).Should().BeFalse();
        status.Should().Be(SceneDepthReadStatus.PointerUnavailable);
        read.TryMap(out _, out status).Should().BeFalse();
        status.Should().Be(SceneDepthReadStatus.Unavailable);
    }

    [Fact]
    public void TrySubmit_SingleThreadedDevice_RejectsBeforeSubmission()
    {
        using var gpu = new Surface(flags: (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_SINGLETHREADED);
        using var read = new SceneDepthReadback();
        gpu.Queue(read, out var status).Should().BeFalse();
        status.Should().Be(SceneDepthReadStatus.Unsupported);
    }

    private sealed class Surface : IDisposable
    {
        private ComPtr<ID3D11Device> device;
        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11Texture2D> texture;
        private ComPtr<ID3D11DepthStencilView> view;

        internal ID3D11Device* Device => device.Get();
        internal ID3D11DeviceContext* Context => context.Get();
        internal ID3D11Texture2D* Texture => texture.Get();
        internal ID3D11DepthStencilView* View => view.Get();

        internal Surface(DXGI_FORMAT format = DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS, uint flags = 0)
        {
            try
            {
                const uint sdkVersion = 7;
                ((int)DirectX.D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, default, flags, null, 0,
                    sdkVersion, device.GetAddressOf(), null, context.GetAddressOf())).Should().BeGreaterThanOrEqualTo(0);
                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = 4,
                    Height = 2,
                    MipLevels = 1,
                    ArraySize = 1,
                    SampleDesc = new() { Count = 1 },
                    Format = format,
                    BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL,
                };
                uint* bits = stackalloc uint[8] { 1, 2, 3, 4, 5, 6, 0xAD736A31, 8 };
                var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = bits, SysMemPitch = 16, SysMemSlicePitch = 32 };
                ((int)Device->CreateTexture2D(&desc, &initial, texture.GetAddressOf())).Should().BeGreaterThanOrEqualTo(0);
                var ds = new D3D11_DEPTH_STENCIL_VIEW_DESC
                {
                    Format = DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT,
                    ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
                };
                ((int)Device->CreateDepthStencilView((ID3D11Resource*)Texture, &ds, view.GetAddressOf())).Should().BeGreaterThanOrEqualTo(0);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal bool Queue(SceneDepthReadback read, out SceneDepthReadStatus status, Func<bool>? stillValid = null)
            => read.TrySubmitTexture(1, (IUnknown*)Context, Texture, Extent, 2, 1, out status, stillValid);

        internal uint Read(SceneDepthReadback read)
        {
            // An offscreen context has no Present to advance its pending work.
            Context->Flush();
            for (int i = 0; i < 8; i++)
            {
                if (read.TryMapTexture(1, (IUnknown*)Context, Texture, Extent, out uint raw, out var status))
                {
                    status.Should().Be(SceneDepthReadStatus.Observed);
                    return raw;
                }
                status.Should().Be(SceneDepthReadStatus.Busy);
                raw.Should().Be(0);
                Thread.Sleep(2);
            }
            throw new TimeoutException("WARP did not complete the depth copy within the poll budget.");
        }

        public void Dispose()
        {
            view.Dispose();
            texture.Dispose();
            context.Dispose();
            device.Dispose();
        }
    }
}
