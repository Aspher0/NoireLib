using FluentAssertions;
using NoireLib.Draw3D.Core;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.DirectX;

namespace NoireLib.Tests;

/// <summary>Shadow diagnostics sample one full frame even when armed between draws.</summary>
public class Draw3DShadowProbeTests
{
    [Fact]
    public void OnFrameBoundary_ArmedMidFrame_CapturesTheNextCompleteFrame()
    {
        using var probe = new ShadowProbe();

        probe.Arm();
        probe.Armed.Should().BeFalse("the command can arrive after the shadow passes");
        probe.OnFrameBoundary().Should().BeTrue("the tap needs to turn on capture hooks");
        probe.Armed.Should().BeTrue("the next frame is now starting");
        probe.Arm();
        probe.OnFrameBoundary().Should().BeTrue("the tap can now remove the capture-only hooks");
        probe.Armed.Should().BeFalse("exactly one full frame was collected");
        probe.OnFrameBoundary().Should().BeFalse();
        probe.Armed.Should().BeFalse();
    }

    [Fact]
    public void OnTargetsBound_MainSceneDepth_DoesNotStartAShadowGroup()
    {
        using var probe = new ShadowProbe();
        probe.Arm();
        probe.OnFrameBoundary();

        probe.OnTargetsBound(1, isMainSceneDepth: true);
        probe.OnGameDraw();
        probe.HasGroup.Should().BeFalse();

        probe.OnTargetsBound(2, isMainSceneDepth: false);
        probe.HasGroup.Should().BeFalse("a bound target may receive no geometry");
        probe.OnGameDraw();
        probe.HasGroup.Should().BeTrue();

        probe.OnTargetsBound(0, isMainSceneDepth: false);
        probe.OnGameDraw();
        probe.HasGroup.Should().BeFalse("ordinary color target draws are not shadow work");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_SkippedOrInterruptedFrame_DoesNotLeaveTheProbeArmed(bool started)
    {
        using var probe = new ShadowProbe();
        probe.Arm();
        if (started)
            probe.OnFrameBoundary();

        probe.Cancel().Should().BeTrue();
        probe.Armed.Should().BeFalse();
        probe.OnFrameBoundary().Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(0, 1, false)]
    [InlineData(1, 0, false)]
    public void Overlaps_SameTexture_MatchesOnlyTheSampledSubresource(int mip, int slice, bool overlaps)
    {
        var depth = new ShadowProbe.TextureRange(42, (uint)mip, 1, (uint)slice, 1);
        var receiver = new ShadowProbe.TextureRange(42, 0, 1, 0, 1);
        depth.Overlaps(in receiver).Should().Be(overlaps);
    }

    [Fact]
    public void Overlaps_ArrayAndUnboundedMipRange_RequiresARegisteredTextureAndKnownSlices()
    {
        var depth = new ShadowProbe.TextureRange(42, 2, 1, 3, 1);
        var receiver = new ShadowProbe.TextureRange(42, 0, uint.MaxValue, 2, 4);
        depth.Overlaps(in receiver).Should().BeTrue();
        depth.Overlaps(receiver with { Texture = 43 }).Should().BeFalse();
        depth.Overlaps(receiver with { SliceCount = 0 }).Should().BeFalse();
    }

    [Fact]
    public void SelectReadback_LocalAtlasPressure_ReservesReadbackForLateDirectConstants()
    {
        for (var i = 0; i < 128; i++)
            ShadowProbe.SelectReadback(1024, 2048, 2048, 0, 0).Should().Be(ShadowProbe.MatrixReadback.None);

        ShadowProbe.SelectReadback(64, 1024, 4096, 0, 2).Should().Be(ShadowProbe.MatrixReadback.Direct);
        ShadowProbe.SelectReadback(64, 1024, 4096, 4, 0).Should().Be(ShadowProbe.MatrixReadback.None);
        ShadowProbe.SelectReadback(1024, 1024, 4096, 4, 0).Should().Be(ShadowProbe.MatrixReadback.Atlas);
        ShadowProbe.SelectReadback(1024, 1024, 4096, 0, 2).Should().Be(ShadowProbe.MatrixReadback.None);
    }

    [Fact]
    public void IsShadowReceiver_PointLight_OnlyUsesTheNativeMaskDraw()
    {
        var draw = new GameDrawCapture.Record { Package = GameShaderIdentity.PointLighting, TargetCount = 1 };
        ShadowProbe.IsShadowReceiver(draw).Should().BeTrue();
        draw.TargetCount = 2;
        ShadowProbe.IsShadowReceiver(draw).Should().BeFalse();
        draw.Package = GameShaderIdentity.DirectionalShadow;
        ShadowProbe.IsShadowReceiver(draw).Should().BeTrue();
        draw.IsCopy = true;
        ShadowProbe.IsShadowReceiver(draw).Should().BeFalse();
    }

    [Fact]
    public unsafe void OnGroupEnd_PreviousDepthTargetUnbound_DoesNotReadTheBorrowedView()
    {
        ID3D11Device* device = null;
        ID3D11DeviceContext* ctx = null;
        var level = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
        var hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL, 0, &level, 1, 7, &device, null, &ctx);
        if (hr < 0 || ctx == null)
            Assert.Skip("No software Direct3D 11 device.");

        try
        {
            using var probe = new ShadowProbe();
            probe.Arm();
            probe.OnFrameBoundary();
            probe.OnTargetsBound(1, isMainSceneDepth: false);
            probe.OnGameDraw();
            probe.HasGroup.Should().BeTrue();

            probe.OnGroupEnd(ctx, "target change", injectionEligible: false);
            probe.HasGroup.Should().BeFalse();
        }
        finally
        {
            ComPtrUtil.Release(ref ctx);
            ComPtrUtil.Release(ref device);
        }
    }
}
