using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Im;
using NoireLib.Draw3D.Scene;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Draw3D respects the native UI boundary and samples the lit scene on the correct grid.</summary>
public class Draw3DRenderRoutingTests
{
    private sealed class PrepareFeature : ISceneFeature
    {
        public void OnPrepareFrame(Scene3D scene, in FrameContext frame)
        {
        }
    }

    [Fact]
    public void ObservePresentTarget_EmptyMainThenImmediateWork_WakesAtFirstNativeUiBind()
    {
        using var tap = Tap();
        using var scene = new Scene3D("Main");
        var commands = new ImDraw3D();
        var guarded = 0;
        var accepted = 0;
        tap.Injector = _ =>
        {
            accepted++;
            if (NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, null))
                guarded++;
            return true;
        };

        tap.ObservePresentTarget(Present, 1);
        EndFrame(tap, Present);
        accepted.Should().Be(1);
        guarded.Should().Be(0, "an empty native frame should not capture and restore the context");
        tap.PreUiCallbackSucceeded.Should().BeTrue();

        commands.DrawCircle(default, 1, default);
        tap.ObservePresentTarget(Present, 1);
        guarded.Should().Be(1, "the first submission must not wait for another target to be learned");
        tap.ObservePresentTarget(Present, 2);
        EndFrame(tap, Present);
        accepted.Should().Be(2);
        NoireDraw3D.GetPresentAction(Draw3DLayering.UnderGameUi, tap.PreUiCallbackSucceeded)
            .Should().Be(NoireDraw3D.PresentAction.AlreadyRendered);
    }

    [Fact]
    public void NeedsPreUiContext_HiddenFramePreparersAndNewWork_AreNeverSkipped()
    {
        using var tap = Tap();
        using var scene = new Scene3D("Main") { Visible = false };
        var commands = new ImDraw3D();
        var feature = new PrepareFeature();
        bool NeedsContext() => NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, null);
        static void Prepare(FrameContext _)
        {
        }

        NeedsContext().Should().BeFalse();
        scene.OnPrepareFrame += Prepare;
        NeedsContext().Should().BeTrue();
        scene.OnPrepareFrame -= Prepare;
        scene.AddFeature(feature);
        NeedsContext().Should().BeTrue();
        scene.RemoveFeature(feature);
        NeedsContext().Should().BeFalse();
        scene.CreateNode("lamp").SetLight(new SceneLight());
        NeedsContext().Should().BeTrue();
    }

    [Fact]
    public void NeedsPreUiContext_CameraFallbackViewsAndDiagnostics_KeepTheFullPath()
    {
        using var tap = Tap();
        using var scene = new Scene3D("Main");
        using var extra = new Scene3D("extra");
        using var view = new RenderView(scene, default, 10, 10);
        var commands = new ImDraw3D();

        NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, null).Should().BeFalse();
        var stale = CameraConstantCapture.IsCommitFresh(7, 8, presentTimePath: false);
        NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, stale, null).Should().BeTrue();
        NoireDraw3D.NeedsPreUiContext([scene], [view], commands, tap, null, true, null).Should().BeTrue();
        NoireDraw3D.NeedsPreUiContext([scene, extra], [], commands, tap, null, true, null).Should().BeTrue();
        NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, static _ => { }).Should().BeTrue();
        NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, new CameraFrameTrace(0), true, null).Should().BeTrue();
        tap.InjectOrdinal = 2;
        NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, null).Should().BeTrue();
        tap.InjectOrdinal = 0;
        tap.LightingCaptureEnabled = true;
        NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, null).Should().BeTrue();
    }

    private const int Back = 100;
    private const int Present = 200;

    private static RenderTargetTap Tap()
    {
        var tap = new RenderTargetTap();
        tap.SetInjection(true);
        tap.Injector = static _ => true;
        tap.FinishPresentTargets(Back);
        EndFrame(tap, Present);
        return tap;
    }

    private static void EndFrame(RenderTargetTap tap, int target, int back = Back)
    {
        tap.ObservePresentTarget(target, 0);
        tap.ObservePresentTarget(back, 0);
        tap.FinishPresentTargets(back);
    }

    [Fact]
    public void ResetCounters_PreUiMisses_ClearsFrameCount()
    {
        using var stats = new RenderStats { FramesMissedPreUi = 3 };
        stats.ResetCounters();
        stats.FramesMissedPreUi.Should().Be(0);
    }

    [Fact]
    public void GetPresentAction_MissedUnderUiPass_OnlyAdvancesOffscreenViews()
    {
        using var tap = Tap();
        tap.ObservePresentTarget(Present, 1);
        EndFrame(tap, Present);
        var calls = 0;
        tap.Injector = _ =>
        {
            calls++;
            return true;
        };
        EndFrame(tap, Present);
        calls.Should().Be(0, "the previous frame had a depth bind and this one did not");
        NoireDraw3D.GetPresentAction(Draw3DLayering.UnderGameUi, injected: false).Should().Be(NoireDraw3D.PresentAction.OffscreenOnly);
        EndFrame(tap, Present);
        calls.Should().Be(1, "the next frame can use the learned depthless bind");
    }

    [Fact]
    public void GetPresentAction_ExplicitOverlay_CompositesOnlyOnce()
    {
        NoireDraw3D.GetPresentAction(Draw3DLayering.OverEverything, false).Should().Be(NoireDraw3D.PresentAction.Composite);
        NoireDraw3D.GetPresentAction(Draw3DLayering.UnderGameUi, true).Should().Be(NoireDraw3D.PresentAction.AlreadyRendered);
        NoireDraw3D.GetPresentAction(Draw3DLayering.OverEverything, true).Should().Be(NoireDraw3D.PresentAction.AlreadyRendered);
    }

    [Fact]
    public void ObservePresentTarget_RejectedCallback_DoesNotRetryOverTheUi()
    {
        using var tap = Tap();
        var calls = 0;
        tap.Injector = _ =>
        {
            calls++;
            return false;
        };
        tap.ObservePresentTarget(Present, 1);
        tap.ObservePresentTarget(Present, 2);
        EndFrame(tap, Present);
        calls.Should().Be(1);
        tap.InjectionDescription.Should().Contain("rejected");
    }

    [Fact]
    public void ObservePresentTarget_NewTexture_IgnoresPreviousBindOrdinal()
    {
        using var tap = Tap();
        const int Next = 201;
        tap.ObservePresentTarget(Present, 0);
        EndFrame(tap, Next);
        tap.PresentBuffer.Should().Be((nint)Next);
        var calls = 0;
        tap.Injector = _ =>
        {
            calls++;
            return true;
        };
        tap.ObservePresentTarget(Next, 0);
        calls.Should().Be(0);
        tap.ObservePresentTarget(Next, 1);
        EndFrame(tap, Next);
        calls.Should().Be(1);
        tap.InjectionDescription.Should().Contain("FirstDepthBind at bind 2");
    }

    [Fact]
    public void FinishPresentTargets_MaskSnapshot_RequiresTheSameTextureAndASuccessfulCallback()
    {
        using var tap = Tap();
        tap.ObservePresentTarget(Present, 1);
        EndFrame(tap, Present);
        tap.PreUiCallbackSucceeded.Should().BeTrue();

        tap.Injector = static _ => false;
        tap.ObservePresentTarget(Present, 1);
        EndFrame(tap, Present);
        tap.PreUiCallbackSucceeded.Should().BeFalse();

        tap.Injector = static _ => true;
        tap.ObservePresentTarget(Present, 1);
        EndFrame(tap, 301);
        tap.PreUiCallbackSucceeded.Should().BeFalse("the pre-UI snapshot belongs to another texture");
    }

    [Fact]
    public void FinishPresentTargets_NoSwapChainBind_DiscardsStaleTarget()
    {
        using var tap = Tap();
        tap.ObservePresentTarget(300, 0);
        tap.FinishPresentTargets(Back);
        tap.PresentBuffer.Should().Be((nint)0);
    }

    [Fact]
    public void FinishPresentTargets_FullBackbufferCache_LearnsNewTextures()
    {
        using var tap = Tap();
        for (var i = 1; i <= 12; i++)
            tap.FinishPresentTargets(Back + i);
        EndFrame(tap, 301, Back + 12);
        tap.PresentBuffer.Should().Be((nint)301);
    }

    [Fact]
    public void ResetPresentTargets_Resize_DropsCachedBackbuffersAndPendingTargets()
    {
        using var tap = Tap();
        tap.ObservePresentTarget(Present, 1);
        tap.ObservePresentTarget(Back, 0);
        tap.ResetPresentTargets();
        tap.PresentBuffer.Should().Be((nint)0);
        tap.PresentBufferBindsLastFrame.Should().Be(0);

        // A pointer from the old chain can now belong to a completely unrelated target.
        tap.ObservePresentTarget(400, 0);
        tap.ObservePresentTarget(Back, 0);
        tap.FinishPresentTargets(Back + 1);
        tap.PresentBuffer.Should().Be((nint)0);
        EndFrame(tap, 301, Back + 1);
        tap.PresentBuffer.Should().Be((nint)301);
    }

    [Fact]
    public void CanAdjustTone_AliasedOrMismatchedOutput_RejectsLatePass()
    {
        var toneMap = Pass(0xFF, 1920, 1080, 1600, 900);
        toneMap.Post = GameDrawCapture.PostStage.ToneMap;
        var adjust = Pass(0xFF, 1920, 1080, 1600, 900);
        adjust.Post = GameDrawCapture.PostStage.ToneAdjust;
        RouteAReplay.CanAdjustTone(toneMap, adjust).Should().BeFalse();
        adjust.Targets[0] = adjust.Targets[0] with { Resource = 2 };
        RouteAReplay.CanAdjustTone(toneMap, adjust).Should().BeTrue();
        adjust.TargetCount = 2;
        adjust.Targets[1] = toneMap.Targets[0];
        RouteAReplay.CanAdjustTone(toneMap, adjust).Should().BeFalse();
        adjust.TargetCount = 1;
        adjust.Viewport.Width = 1920;
        adjust.Viewport.Height = 1080;
        RouteAReplay.CanAdjustTone(toneMap, adjust).Should().BeFalse();
        adjust.Viewport = toneMap.Viewport;
        adjust.Targets[0] = adjust.Targets[0] with { Width = 2560 };
        RouteAReplay.CanAdjustTone(toneMap, adjust).Should().BeFalse();
    }

    [Fact]
    public void ObservePresentTarget_StableChain_RespectsFirstDepthAndExplicitOverride()
    {
        using var tap = Tap();
        var calls = 0;
        tap.Injector = _ =>
        {
            calls++;
            return true;
        };
        tap.ObservePresentTarget(Present, 0);
        tap.ObservePresentTarget(Present, 1);
        tap.ObservePresentTarget(Present, 2);
        EndFrame(tap, Present);
        calls.Should().Be(1);
        tap.InjectionDescription.Should().Contain("FirstDepthBind at bind 2");
        tap.InjectOrdinal = 3;
        tap.ObservePresentTarget(Present, 1);
        tap.ObservePresentTarget(Present, 0);
        EndFrame(tap, Present);
        calls.Should().Be(2);
        tap.InjectionDescription.Should().Contain("ForcedOrdinal at bind 3");
    }

    [Theory]
    [InlineData(DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT)]
    [InlineData(DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB)]
    [InlineData(DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 2u)]
    public unsafe void ToneAdjustView_DisplayFormatChanged_UsesCompatibleToneMapView(DXGI_FORMAT displayFormat, DXGI_FORMAT replayFormat,
        DXGI_FORMAT expected, uint arraySize = 1)
    {
        ID3D11Device* device = null;
        ID3D11DeviceContext* context = null;
        var level = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
        var hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL, 0, &level, 1, 7, &device, null, &context);
        if (hr < 0 || device == null)
            Assert.Skip("No software Direct3D 11 device.");

        ID3D11Texture2D* display = null;
        ID3D11ShaderResourceView* original = null;
        var toneMap = new RouteAReplay.Stand();
        try
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = 4,
                Height = 4,
                MipLevels = 1,
                ArraySize = arraySize,
                Format = displayFormat,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };
            ((int)device->CreateTexture2D(&desc, null, &display)).Should().BeGreaterThanOrEqualTo(0);
            ((int)device->CreateShaderResourceView((ID3D11Resource*)display, null, &original)).Should().BeGreaterThanOrEqualTo(0);

            ID3D11Texture2D* replayed = null;
            desc.Format = replayFormat;
            desc.ArraySize = 1;
            ((int)device->CreateTexture2D(&desc, null, &replayed)).Should().BeGreaterThanOrEqualTo(0);
            toneMap.Texture = replayed;
            toneMap.Desc = desc;

            var input = RouteAReplay.ToneAdjustView(device, toneMap, original);
            if (expected == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN)
            {
                ((nint)input).Should().Be((nint)0, "an incompatible view dimension must skip ToneAdjust");
                return;
            }

            ((nint)input).Should().NotBe((nint)0, "ToneAdjust would sample black from a null t0");
            D3D11_SHADER_RESOURCE_VIEW_DESC view;
            input->GetDesc(&view);
            view.Format.Should().Be(expected);
            GameDrawCapture.ResourceOf(input).Should().Be((nint)replayed);
            ((nint)RouteAReplay.ToneAdjustView(device, toneMap, original)).Should().Be((nint)input, "the view is cached across frames");
        }
        finally
        {
            toneMap.Release();
            ComPtrUtil.Release(ref original);
            ComPtrUtil.Release(ref display);
            ComPtrUtil.Release(ref context);
            ComPtrUtil.Release(ref device);
        }
    }

    private static GameDrawCapture.Record Pass(byte package, uint width, uint height, float viewWidth, float viewHeight)
    {
        var record = new GameDrawCapture.Record
        {
            Package = package,
            TargetCount = 1,
            Viewport = new D3D11_VIEWPORT { Width = viewWidth, Height = viewHeight, MaxDepth = 1f },
        };
        record.Targets[0] = new GameDrawCapture.TargetInfo(1, default, width, height);
        return record;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void SelectSceneViewport_ReducedShadowPass_UsesFullSceneViewport(int divisor)
    {
        var shadow = Pass(GameShaderIdentity.DirectionalShadow, 1920u / (uint)divisor, 1080u / (uint)divisor, 1600f / divisor, 900f / divisor);
        var lit = Pass(GameShaderIdentity.BgComposite, 1920, 1080, 1600, 900);
        var viewport = RouteAReplay.SelectSceneViewport([shadow, lit], 1920, 1080);
        viewport.Width.Should().Be(1600f);
        viewport.Height.Should().Be(900f);
    }

    [Fact]
    public void SelectSceneViewport_DynamicResolution_PrefersLitComposite()
    {
        var light = Pass(GameShaderIdentity.PointLighting, 1920, 1080, 420, 300);
        var lit = Pass(GameShaderIdentity.BgComposite, 1920, 1080, 1280, 720);
        var other = Pass(GameShaderIdentity.BgComposite, 1920, 1080, 1920, 1080);
        other.Variant = 1;
        var viewport = RouteAReplay.SelectSceneViewport([light, lit, other], 1920, 1080);
        viewport.Width.Should().Be(1280f);
        viewport.Height.Should().Be(720f);
    }

    [Fact]
    public void SelectSceneViewport_NoValidScenePass_UsesAllocationSize()
    {
        var copy = Pass(GameShaderIdentity.BgComposite, 1920, 1080, 800, 450);
        copy.IsCopy = true;
        var post = Pass(0xFF, 1920, 1080, 1600, 900);
        post.Post = GameDrawCapture.PostStage.ToneMap;
        var invalid = Pass(GameShaderIdentity.BgComposite, 1920, 1080, float.PositiveInfinity, 900);
        var half = Pass(GameShaderIdentity.ShadowMask, 960, 540, 960, 540);
        var viewport = RouteAReplay.SelectSceneViewport([copy, post, invalid, half], 1920, 1080);
        viewport.Width.Should().Be(1920f);
        viewport.Height.Should().Be(1080f);
        viewport.MaxDepth.Should().Be(1f);
    }
}
