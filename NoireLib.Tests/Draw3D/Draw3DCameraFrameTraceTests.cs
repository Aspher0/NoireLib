using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Diagnostics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Camera tracing keeps the upload identity of each submitted visible composite.</summary>
public sealed class Draw3DCameraFrameTraceTests
{
    [Fact]
    public void Complete_UsesExactSubmittedStampAcrossPresents()
    {
        const long start = 10;
        var trace = new CameraFrameTrace(start);
        var firstUpload = new CameraUploadStamp(1, 200, 19);
        var secondUpload = new CameraUploadStamp(1, 201, 21);

        Submit(trace, 20, firstUpload, start + 1);
        Submit(trace, 21, firstUpload, start + 2);
        Submit(trace, 22, secondUpload, start + 3);

        var frames = trace.Snapshot();
        frames[1].Composite.Upload.Should().Be(firstUpload);
        frames[1].RepeatedUpload.Should().BeTrue();
        frames[2].Composite.Upload.UploadPresent.Should().Be(21);
        frames[2].RepeatedUpload.Should().BeFalse();
    }

    [Fact]
    public void Complete_IgnoresPreviousFrameSubmissionAndDoesNotCarryUploadAcrossFallbackOrRelock()
    {
        const long start = 10;
        var trace = new CameraFrameTrace(start);
        var first = new CameraUploadStamp(1, 9, 20);
        var relocked = new CameraUploadStamp(2, 9, 23);
        Submit(trace, 20, first, start + 1);
        trace.Complete(21, start + 2, default);
        trace.NoteComposite(22, new CameraTraceComposite(122, CameraTracePath.Present, CameraTraceSource.Control, default, start + 2,
            1920, 1009, 1278, 672));
        trace.Complete(22, start + 3, default);
        Submit(trace, 23, relocked, start + 4);

        var frames = trace.Snapshot();
        frames[1].Composite.Path.Should().Be(CameraTracePath.None);
        frames[2].Composite.Source.Should().Be(CameraTraceSource.Control);
        frames[2].Composite.Upload.Should().Be(default(CameraUploadStamp));
        frames[3].RepeatedUpload.Should().BeFalse();
    }

    [Fact]
    public void Complete_PreUiSubmissionToAnotherTargetDoesNotCountAsDisplayedOrRepeated()
    {
        const long start = 10;
        var trace = new CameraFrameTrace(start);
        var upload = new CameraUploadStamp(1, 200, 19);
        trace.NoteComposite(20, new CameraTraceComposite(100, CameraTracePath.PreUi, CameraTraceSource.Gpu,
            upload, start + 1, 1920, 1009, 1278, 672));
        trace.Complete(20, start + 2, upload, preUiTargetConfirmed: false);
        Submit(trace, 21, upload, start + 3);
        Submit(trace, 22, new CameraUploadStamp(2, 200, 19), start + 4);

        var frames = trace.Snapshot();
        frames[0].Composite.Upload.Should().Be(upload);
        frames[0].OnDisplayedTarget.Should().BeFalse();
        frames[1].OnDisplayedTarget.Should().BeTrue();
        frames[1].RepeatedUpload.Should().BeFalse();
        frames[2].RepeatedUpload.Should().BeFalse();
    }

    [Fact]
    public void Complete_FirstPublishedRowsStayImmutableAndCaptureStopsAtBothBounds()
    {
        const long start = 10;
        var trace = new CameraFrameTrace(start);
        Submit(trace, 0, new CameraUploadStamp(1, 1, 0), start + 1);
        var prefix = trace.Snapshot();
        for (var i = 1; i <= CameraFrameTrace.MaximumFrames; i++)
            trace.Complete(i, start + 2, default);

        trace.Snapshot().Should().HaveCount(CameraFrameTrace.MaximumFrames);
        trace.Format(start + 3).Length.Should().BeLessThan(56_000);
        trace.IsOpen.Should().BeFalse();
        prefix.Should().ContainSingle();
        prefix[0].Composite.Upload.Sequence.Should().Be(1);

        var expires = new CameraFrameTrace(start);
        expires.Complete(42, start + Stopwatch.Frequency * 8L, default);
        expires.Snapshot().Should().BeEmpty();
    }

    private static void Submit(CameraFrameTrace trace, long present, CameraUploadStamp upload, long now)
    {
        trace.NoteComposite(present, new CameraTraceComposite(present + 100, CameraTracePath.PreUi, CameraTraceSource.Gpu,
            upload, now, 1920, 1009, 1278, 672));
        trace.Complete(present, now, upload);
    }
}
