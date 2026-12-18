using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using System;
using System.Diagnostics;
using System.Numerics;
using TerraFX.Interop.DirectX;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Verifies replay measurements follow the native capture through the present boundary.</summary>
[Collection("Draw3DReplayPerf")]
public sealed class Draw3DReplayPerfTests
{
    [Fact]
    public void Read_OffOrReenabled_DoesNotExposeAnOldFrame()
    {
        var meter = new ReplayPerfMeter();
        meter.NoteCaptureDraw(1, null);
        Finish(meter, 1, 1);
        meter.Read().Should().BeNull();

        meter.Enabled = true;
        meter.Read().Should().BeNull();
        meter.NoteCaptureDraw(2, null);
        Finish(meter, 2, 1);
        meter.Read().Should().BeNull();
        meter.NoteCaptureDraw(3, null);
        Finish(meter, 3, 1);
        meter.Read()!.Value.Latest.CaptureDrawCallbacks.Should().Be(1);

        meter.Enabled = false;
        meter.Enabled = true;
        meter.Read().Should().BeNull();
        Finish(meter, 4, 0);
        Finish(meter, 5, 0);
        meter.Read()!.Value.Latest.CaptureDrawCallbacks.Should().Be(0);
        meter.Read()!.Value.LastTimed.Should().BeNull();
    }

    [Fact]
    public void Read_SampledThenUntimedFrame_PreservesTimedStampAndCurrentCountersSeparately()
    {
        ReplayPerfMeter.IsSampled(15).Should().BeFalse();
        ReplayPerfMeter.IsSampled(16).Should().BeTrue();
        ReplayPerfMeter.IsSampled(17).Should().BeFalse();
        var meter = new ReplayPerfMeter { Enabled = true };
        Finish(meter, 15, 0);
        meter.NoteCaptureDraw(16, Stopwatch.Frequency / 100);
        meter.NoteCaptureDraw(16, Stopwatch.Frequency / 100);
        meter.NoteConstantCopy(16, 512);
        meter.NoteConstantCopy(16, 1024);
        Finish(meter, 16, 2);

        var snapshot = meter.Read()!.Value.Latest;
        snapshot.FrameStamp.Should().Be(16);
        snapshot.CaptureDrawCallbacks.Should().Be(2);
        snapshot.CapturedRecords.Should().Be(2);
        snapshot.CaptureDrawRenderThreadMs!.Value.Should().BeApproximately(20d, 0.1d);
        snapshot.CaptureConstantCopies.Should().Be(new Draw3DReplayCopies(2, 1536, 0));

        meter.NoteCaptureDraw(17, null);
        Finish(meter, 17, 1);
        var pair = meter.Read()!.Value;
        pair.LastTimed!.Value.FrameStamp.Should().Be(16);
        var next = pair.Latest;
        next.FrameStamp.Should().Be(17);
        next.CaptureDrawRenderThreadMs.Should().BeNull();
        next.CaptureConstantCopies.Calls.Should().Be(0);
        next.CaptureDrawCallbacks.Should().Be(1);
    }

    [Fact]
    public void NoteReplay_AbandonedAndSubmittedLists_CountsLayersAndAttemptsSeparately()
    {
        var meter = new ReplayPerfMeter { Enabled = true };
        Finish(meter, 31, 0);
        var textures = new Draw3DReplayCopies(2, 1000, 1);
        meter.NoteReplay(32, 32, null, 0, 13, false, textures, Stopwatch.Frequency / 100);
        meter.NoteReplay(32, 33, 32, 0, 22, true, textures, Stopwatch.Frequency / 100);
        meter.NoteReplay(32, 33, 32, 1, 4, true, default, Stopwatch.Frequency / 200);
        meter.NoteReplay(32, 32, 32, 2, 3, true, default, null);
        meter.NoteReplay(32, 33, 32, 2, 5, true, default, null);
        Finish(meter, 32, 13);

        var snapshot = meter.Read()!.Value.Latest;
        snapshot.Opaque.Attempts.Should().Be(2);
        snapshot.Opaque.CaptureReadAttempts.Should().Be(1);
        snapshot.Opaque.ConsumedCaptureStamp.Should().Be(32);
        snapshot.Opaque.FirstExecutionStamp.Should().Be(32);
        snapshot.Opaque.LastExecutionStamp.Should().Be(33);
        snapshot.Opaque.RecordedDraws.Should().Be(35);
        snapshot.Opaque.SubmittedDraws.Should().Be(22);
        snapshot.Opaque.RecordedCopies.Should().Be(new Draw3DReplayCopies(4, 2000, 2));
        snapshot.Opaque.SubmittedCopies.Should().Be(textures);
        snapshot.Opaque.RenderThreadMs!.Value.Should().BeApproximately(20d, 0.1d);
        snapshot.Translucent.SubmittedDraws.Should().Be(4);
        snapshot.Decal.SubmittedDraws.Should().Be(8);
        snapshot.CaptureTextureCopies.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData(false, 16)]
    [InlineData(true, 17)]
    public void PublishCompletedReplayFrame_PreOrPostBoundaryReplay_PairsWithSameNativeCapture(bool afterFrameBoundary, int executionStamp)
    {
        var meter = Draw3DDiagnostics.ReplayMeter;
        meter.Enabled = true;
        try
        {
            using var capture = new GameDrawCapture(new GameShaderIdentity());
            PrepareFrame16(capture);
            meter.NoteCaptureDraw(16, Stopwatch.Frequency / 100);

            if (afterFrameBoundary)
            {
                capture.FrameStamp++;
                meter.Read().Should().BeNull("advancing the native capture has not finished the present replay");
                meter.NoteNativeTextureCopy(17, default);
            }

            var request = capture.StampFor(afterFrameBoundary);
            ReplayPerfMeter.IsSampled(request).Should().BeTrue();
            meter.NoteReplay(request, capture.FrameStamp, request, 0, 5, true, default, Stopwatch.Frequency / 100);
            if (!afterFrameBoundary)
                capture.FrameStamp++;
            capture.PublishCompletedReplayFrame();

            var result = meter.Read()!.Value;
            result.Latest.FrameStamp.Should().Be(16);
            result.LastTimed!.Value.FrameStamp.Should().Be(16);
            result.Latest.CaptureDrawCallbacks.Should().Be(1);
            result.Latest.CaptureTextureCopies.Calls.Should().Be(0);
            result.Latest.Opaque.ConsumedCaptureStamp.Should().Be(16);
            result.Latest.Opaque.FirstExecutionStamp.Should().Be(executionStamp);
            result.Latest.Opaque.SubmittedDraws.Should().Be(5);
            result.Latest.Opaque.RenderThreadMs.Should().NotBeNull();
        }
        finally
        {
            meter.Enabled = false;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void Execute_NoGBuffer_LeavesActualConsumptionNullAndSamplesTheRequestedStamp(bool afterFrameBoundary)
    {
        var meter = Draw3DDiagnostics.ReplayMeter;
        meter.Enabled = true;
        try
        {
            using var capture = new GameDrawCapture(new GameShaderIdentity());
            using var replay = new RouteAReplay();
            PrepareFrame16(capture);
            if (afterFrameBoundary)
                capture.FrameStamp++;
            replay.Add(default);
            _ = replay.Execute(null!, null!, capture, afterFrameBoundary, Matrix4x4.Identity, new Draw3DGameLit());
            if (!afterFrameBoundary)
                capture.FrameStamp++;
            capture.PublishCompletedReplayFrame();

            replay.LastOutcome.Should().Be(RouteAReplay.Outcome.NoGBuffer);
            var outcome = meter.Read()!.Value.Latest.Opaque;
            outcome.Attempts.Should().Be(1);
            outcome.CaptureReadAttempts.Should().Be(0);
            outcome.ConsumedCaptureStamp.Should().BeNull();
            outcome.SubmittedDraws.Should().Be(0);
            outcome.FirstExecutionStamp.Should().Be(afterFrameBoundary ? 17 : 16);
            outcome.RenderThreadMs.Should().NotBeNull("both routes requested native capture stamp 16");
        }
        finally
        {
            meter.Enabled = false;
        }
    }

    [Fact]
    public void Dispose_CaptureRecreated_ResetsPublishedAndTimedStamps()
    {
        var meter = Draw3DDiagnostics.ReplayMeter;
        meter.Enabled = true;
        try
        {
            using (var capture = new GameDrawCapture(new GameShaderIdentity()))
            {
                PrepareFrame16(capture);
                meter.NoteCaptureDraw(16, 1);
                capture.FrameStamp++;
                capture.PublishCompletedReplayFrame();
                meter.Read()!.Value.LastTimed.Should().NotBeNull();
            }

            meter.Read().Should().BeNull();
            using var replacement = new GameDrawCapture(new GameShaderIdentity());
            replacement.FrameStamp.Should().Be(0);
            meter.Read().Should().BeNull();
        }
        finally
        {
            meter.Enabled = false;
        }
    }

    [Fact]
    public void NoteNativeTextureCopy_MipsAndUnknownFormat_CountsLogicalBytesAndUnknowns()
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = 8, Height = 4, MipLevels = 3, ArraySize = 2,
            Format = DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        };
        desc.SampleDesc.Count = 1;
        ReplayPerfMeter.LogicalBytes(in desc).Should().Be((32L + 8 + 2) * 2 * 8);

        var meter = new ReplayPerfMeter { Enabled = true };
        Finish(meter, 0, 0);
        meter.NoteNativeTextureCopy(1, in desc);
        desc.Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        meter.NoteNativeTextureCopy(1, in desc);
        Finish(meter, 1, 0);
        meter.Read()!.Value.Latest.CaptureTextureCopies.Should().Be(new Draw3DReplayCopies(2, 672, 1));
    }

    [Fact]
    public void PublishPresent_RepeatedMeasurementFrames_DoesNotAllocate()
    {
        var meter = new ReplayPerfMeter { Enabled = true };
        for (var i = 0; i < 32; i++)
            SimulateFrame(meter, i);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 32; i < 128; i++)
            SimulateFrame(meter, i);
        var after = GC.GetAllocatedBytesForCurrentThread();

        (after - before).Should().Be(0);
    }

    private static void PrepareFrame16(GameDrawCapture capture)
    {
        capture.FrameStamp = 15;
        capture.FrameStamp++;
        capture.PublishCompletedReplayFrame();
    }

    private static void Finish(ReplayPerfMeter meter, int frame, int records)
    {
        meter.CloseCapture(frame, records);
        meter.PublishPresent(frame);
    }

    private static void SimulateFrame(ReplayPerfMeter meter, int frame)
    {
        meter.NoteCaptureDraw(frame, null);
        meter.NoteConstantCopy(frame, 1024);
        meter.NoteReplay(frame, frame, frame, 0, 5, true, default, null);
        Finish(meter, frame, 1);
        _ = meter.Read();
    }
}

/// <summary>Serializes measurement tests that use the renderer's capture recorder.</summary>
[CollectionDefinition("Draw3DReplayPerf", DisableParallelization = true)]
public sealed class Draw3DReplayPerfCollection;
