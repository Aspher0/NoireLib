using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Game-light capture follows work that could use the game's lighting instead of the default settings alone.</summary>
public class Draw3DGameLightingDemandTests
{
    private sealed class PrepareFeature : ISceneFeature
    {
        public void OnPrepareFrame(Scene3D scene, in FrameContext frame)
        {
        }
    }

    [Fact]
    public void RequiresCapture_DefaultLightingAndNoContent_StaysIdle()
    {
        using var scene = new Scene3D("empty");
        scene.CreateNode("transform-only");
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeFalse();
    }

    [Fact]
    public void RequiresCapture_FreshLightAndNoPreviousReplay_Prewarms()
    {
        using var scene = new Scene3D("light");
        var node = scene.CreateNode("parent");
        node.CreateChild("lamp").SetLight(new SceneLight());
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeTrue();
        node.Visible = false;
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeFalse();
    }

    [Fact]
    public void RequiresCapture_PrepareCallbackOnHiddenScene_StillAllowsImmediateWork()
    {
        using var scene = new Scene3D("prepare") { Visible = false };
        static void Prepare(FrameContext _)
        {
        }


        scene.OnPrepareFrame += Prepare;
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeTrue();
        scene.OnPrepareFrame -= Prepare;
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeFalse();
    }

    [Fact]
    public void RequiresCapture_PrepareFeatureWithoutNodes_PrewarmsUntilRemoved()
    {
        using var scene = new Scene3D("feature");
        var feature = new PrepareFeature();
        scene.AddFeature(feature);
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeTrue();
        scene.RemoveFeature(feature);
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeFalse();
    }

    [Theory]
    [InlineData(MaterialDomain.Lit, BlendMode.Opaque, LightingSource.GameReplay, true)]
    [InlineData(MaterialDomain.Lit, BlendMode.Opaque, LightingSource.GameGBuffer, true)]
    [InlineData(MaterialDomain.Lit, BlendMode.Opaque, LightingSource.Own, false)]
    [InlineData(MaterialDomain.GroundDecal, BlendMode.Premultiplied, LightingSource.GameReplay, true)]
    [InlineData(MaterialDomain.GroundDecal, BlendMode.Additive, LightingSource.GameReplay, false)]
    [InlineData(MaterialDomain.Unlit, BlendMode.Opaque, null, false)]
    public void UsesGameLighting_MaterialChoseItsSource_RespectsTheDrawRoute(MaterialDomain domain, BlendMode blend, LightingSource? source, bool required)
    {
        var material = new MaterialData { Domain = domain, Blend = blend, Lighting = source };
        GameLightingDemand.UsesGameLighting(in material).Should().Be(required);
    }

    [Fact]
    public void SuspendCapture_PreviousGeometryExpired_OnlyKeepsNewFrameRecords()
    {
        using var capture = new GameDrawCapture(new GameShaderIdentity());
        capture.OnGBufferBind(0, 0, 0);
        capture.OnCopy(destination: 1, source: 2);
        capture.Records.Length.Should().Be(1);

        capture.FrameStamp++;
        capture.SuspendCapture();
        capture.RecordsFor(afterFrameBoundary: true).Length.Should().Be(0);
        capture.RecordsLastFrame.Should().Be(1);

        capture.OnCopy(destination: 3, source: 4);
        capture.Records.Length.Should().Be(0, "waking capture must wait for a fresh G-buffer bind");
        capture.OnGBufferBind(0, 0, 0);
        capture.OnCopy(destination: 5, source: 6);
        capture.Records.Length.Should().Be(1);
        capture.Records[0].CopyDestination.Should().Be((nint)5);
    }

    [Fact]
    public void KeepRecording_GraceExpires_WakesOnFreshDemand()
    {
        var idleFrames = 0;
        GameLightingDemand.KeepRecording(ref idleFrames, false, false, graceFrames: 3).Should().BeFalse();
        GameLightingDemand.KeepRecording(ref idleFrames, false, true, graceFrames: 3).Should().BeTrue();
        for (var i = 0; i < 3; i++)
            GameLightingDemand.KeepRecording(ref idleFrames, true, false, graceFrames: 3).Should().BeTrue();
        GameLightingDemand.KeepRecording(ref idleFrames, true, false, graceFrames: 3).Should().BeFalse();
        GameLightingDemand.KeepRecording(ref idleFrames, false, true, graceFrames: 3).Should().BeTrue();
        idleFrames.Should().Be(0);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public void RequiresCapture_PendingWorkWithoutRetainedNodes_WakesCapture(bool replay, bool im, bool lights, bool probe)
    {
        GameLightingDemand.RequiresCapture([], true, replay, im, lights, probe).Should().BeTrue();
        GameLightingDemand.RequiresCapture([], false, replay, im, lights, probe).Should().BeFalse();
    }
}
