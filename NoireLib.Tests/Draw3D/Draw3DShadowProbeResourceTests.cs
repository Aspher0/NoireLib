using FluentAssertions;
using NoireLib.Draw3D.Core;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.DirectX;

namespace NoireLib.Tests;

/// <summary>Anonymous resource labels connect depth writes to sampled views only within one probe.</summary>
public unsafe class Draw3DShadowProbeResourceTests
{
    [Fact]
    public void OnFrameBoundary_DepthAndReceiverViews_JoinsOnlyMatchingResourcesAndRanges()
    {
        CreateDevice(out var device, out var ctx);
        ID3D11Texture2D* first = null;
        ID3D11Texture2D* second = null;
        ID3D11Texture2D* unobserved = null;
        ID3D11ShaderResourceView* match = null;
        ID3D11ShaderResourceView* otherMip = null;
        ID3D11ShaderResourceView* otherResource = null;
        ID3D11ShaderResourceView* unseen = null;

        try
        {
            CreateTexture(device, &first);
            CreateTexture(device, &second);
            CreateTexture(device, &unobserved);
            CreateRead(device, first, 0, &match);
            CreateRead(device, first, 2, &otherMip);
            CreateRead(device, second, 0, &otherResource);
            CreateRead(device, unobserved, 0, &unseen);

            using var probe = new ShadowProbe();
            string? report = null;
            probe.Arm(new(text => report = text, default));
            probe.OnFrameBoundary();
            NoteGroup(probe, device, ctx, first, 0);
            NoteGroup(probe, device, ctx, first, 1);
            NoteGroup(probe, device, ctx, second, 1);

            var receiver = new GameDrawCapture.Record { Package = GameShaderIdentity.DirectionalShadow, Variant = 11 };
            receiver.PsSrvs[0] = (nint)match;
            receiver.PsSrvs[1] = (nint)otherMip;
            receiver.PsSrvs[2] = (nint)otherResource;
            receiver.PsSrvs[3] = (nint)unseen;
            var copy = new GameDrawCapture.Record { IsCopy = true, Package = GameShaderIdentity.DirectionalShadow, Variant = 99 };
            copy.PsSrvs[0] = (nint)match;
            probe.OnFrameBoundary(receiverRecords: [receiver, copy]);

            report.Should().NotBeNull();
            report.Should().Contain("group 1, target change, target #1 mip 0 slice 0+1");
            report.Should().Contain("group 2, target change, target #1 mip 1 slice 0+1");
            report.Should().Contain("group 3, target change, target #2 mip 1 slice 0+1");
            report.Should().Contain("bound depth target #1: DXGI_FORMAT_D16_UNORM, 16x16, mip 0+1");
            report.Should().Contain("bound depth target #1: DXGI_FORMAT_D16_UNORM, 16x16, mip 1+1");
            report.Should().Contain("pass 21/11 t0: target #1 DXGI_FORMAT_R16_UNORM mip 0+1 slice 0+1; overlaps 1 bound depth views (1 observed groups with draws)");
            report.Should().Contain("pass 21/11 t1: target #1 DXGI_FORMAT_R16_UNORM mip 2+1 slice 0+1; same texture; overlapping subresource unobserved");
            report.Should().Contain("pass 21/11 t2: target #2 DXGI_FORMAT_R16_UNORM mip 0+1 slice 0+1; same texture; overlapping subresource unobserved");
            report.Should().Contain("pass 21/11 t3: target unknown DXGI_FORMAT_R16_UNORM mip 0+1 slice 0+1; producer unobserved");
            report.Should().NotContain("pass 21/99");
            report.Should().NotMatchRegex(@"0x[0-9A-Fa-f]{6,}");
        }
        finally
        {
            ComPtrUtil.Release(ref unseen);
            ComPtrUtil.Release(ref otherResource);
            ComPtrUtil.Release(ref otherMip);
            ComPtrUtil.Release(ref match);
            ComPtrUtil.Release(ref unobserved);
            ComPtrUtil.Release(ref second);
            ComPtrUtil.Release(ref first);
            ComPtrUtil.Release(ref ctx);
            ComPtrUtil.Release(ref device);
        }
    }

    [Fact]
    public void OnFrameBoundary_ManyDepthResources_CapsAndResetsReportIds()
    {
        CreateDevice(out var device, out var ctx);
        ID3D11Texture2D* last = null;

        try
        {
            using var probe = new ShadowProbe();
            string? report = null;
            probe.Arm(new(text => report = text, default));
            probe.OnFrameBoundary();
            for (var i = 0; i < 128; i++)
            {
                ID3D11Texture2D* texture = null;
                try
                {
                    CreateTexture(device, &texture);
                    NoteDepthView(probe, device, ctx, texture, 0, draw: false);
                }
                finally
                {
                    ComPtrUtil.Release(ref texture);
                }
            }

            CreateTexture(device, &last);
            NoteGroup(probe, device, ctx, last, 0);
            probe.OnFrameBoundary();
            report.Should().Contain("bound depth target #128:");
            report.Should().NotContain("target #129");
            report.Should().Contain("group 1, target change, target unknown mip 0 slice 0+1");
            report.Should().Contain("depth target list truncated");

            report = null;
            probe.Arm(new(text => report = text, default));
            probe.OnFrameBoundary();
            NoteGroup(probe, device, ctx, last, 0);
            probe.OnFrameBoundary();
            report.Should().Contain("group 1, target change, target #1 mip 0 slice 0+1");
            report.Should().Contain("bound depth target #1:");
            report.Should().NotContain("target #128");
            report.Should().NotContain("depth target list truncated");
        }
        finally
        {
            ComPtrUtil.Release(ref last);
            ComPtrUtil.Release(ref ctx);
            ComPtrUtil.Release(ref device);
        }
    }

    private static void CreateDevice(out ID3D11Device* device, out ID3D11DeviceContext* ctx)
    {
        ID3D11Device* created = null;
        ID3D11DeviceContext* immediate = null;
        var level = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
        var hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL, 0, &level, 1, 7, &created, null, &immediate);
        if (hr < 0 || immediate == null)
        {
            ComPtrUtil.Release(ref immediate);
            ComPtrUtil.Release(ref created);
            Assert.Skip("No software Direct3D 11 device.");
        }

        device = created;
        ctx = immediate;
    }

    private static void CreateTexture(ID3D11Device* device, ID3D11Texture2D** texture)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = 16,
            Height = 16,
            MipLevels = 3,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R16_TYPELESS,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };
        Assert.True(device->CreateTexture2D(&desc, null, texture) >= 0);
    }

    private static void CreateRead(ID3D11Device* device, ID3D11Texture2D* texture, uint mip, ID3D11ShaderResourceView** view)
    {
        var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_R16_UNORM,
            ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D,
        };
        desc.Texture2D.MostDetailedMip = mip;
        desc.Texture2D.MipLevels = 1;
        Assert.True(device->CreateShaderResourceView((ID3D11Resource*)texture, &desc, view) >= 0);
    }

    private static void NoteGroup(ShadowProbe probe, ID3D11Device* device, ID3D11DeviceContext* ctx, ID3D11Texture2D* texture, uint mip)
        => NoteDepthView(probe, device, ctx, texture, mip, draw: true);

    private static void NoteDepthView(ShadowProbe probe, ID3D11Device* device, ID3D11DeviceContext* ctx, ID3D11Texture2D* texture, uint mip, bool draw)
    {
        var desc = new D3D11_DEPTH_STENCIL_VIEW_DESC
        {
            Format = DXGI_FORMAT.DXGI_FORMAT_D16_UNORM,
            ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
        };
        desc.Texture2D.MipSlice = mip;
        ID3D11DepthStencilView* view = null;
        try
        {
            Assert.True(device->CreateDepthStencilView((ID3D11Resource*)texture, &desc, &view) >= 0);
            probe.OnTargetsBound((nint)view, isMainSceneDepth: false);
            probe.OnDepthTarget(view);
            if (draw)
            {
                ctx->OMSetRenderTargets(0, null, view);
                probe.OnGameDraw();
                probe.OnGroupEnd(ctx, "target change", injectionEligible: true);
            }
        }
        finally
        {
            ctx->OMSetRenderTargets(0, null, null);
            ComPtrUtil.Release(ref view);
        }
    }
}