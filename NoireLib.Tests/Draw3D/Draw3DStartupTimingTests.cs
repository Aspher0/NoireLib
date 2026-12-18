using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Text;
using System.Threading;
using Xunit;

namespace NoireLib.Tests;

/// <summary>One-shot CPU timing is bounded and keeps its non-overlapping intervals.</summary>
public sealed class Draw3DStartupTimingTests
{
    [Fact]
    public void Complete_DisjointPhases_SumToSubmittedCpuTime()
    {
        var trace = new CameraFrameTrace(100);
        var attempt = trace.BeginStartupAttempt(7, 100, CameraTracePath.PreUi)!;

        attempt.Advance(CameraStartupPhase.Targets, 110);
        attempt.Advance(CameraStartupPhase.Views, 130);
        attempt.Advance(CameraStartupPhase.Collect, 135);
        attempt.Advance(CameraStartupPhase.ReplayOpaque, 142);
        attempt.Advance(CameraStartupPhase.ReplayTranslucent, 150);
        attempt.Advance(CameraStartupPhase.ReplayDecals, 161);
        attempt.Advance(CameraStartupPhase.Scene, 174);
        attempt.Advance(CameraStartupPhase.Composite, 189);
        Submit(trace, 7, attempt, 100, 206, target: true);

        var captured = trace.StartupSnapshot();
        var phases = captured.Should().ContainSingle().Subject;
        phases.Submitted.Should().BeTrue();
        phases.OnDisplayedTarget.Should().BeTrue();
        phases.PhaseTicks.Should().Equal(10, 20, 5, 7, 8, 11, 13, 15, 17);
        trace.Snapshot()[0].CompositeCpu.Should().Be(106);
        trace.Format(206).Should().Contain("# StartupCpu").And.Contain("ReplayDecals");
    }

    [Fact]
    public void BeginStartupAttempt_AtTwoConfirmedOrFourAttempts_StopsRecording()
    {
        var trace = new CameraFrameTrace(10);
        var missed = trace.BeginStartupAttempt(1, 10, CameraTracePath.PreUi)!;
        Submit(trace, 1, missed, 10, 20, target: false);
        var empty = trace.BeginStartupAttempt(2, 20, CameraTracePath.PreUi)!;
        empty.Advance(CameraStartupPhase.Targets, 25);
        trace.Complete(2, 30, default);
        for (var p = 3; p <= 4; p++)
        {
            var a = trace.BeginStartupAttempt(p, 30, CameraTracePath.PreUi)!;
            Submit(trace, p, a, 30, 40, target: true);
        }

        trace.BeginStartupAttempt(5, 40, CameraTracePath.PreUi).Should().BeNull();
        var rows = trace.StartupSnapshot();
        rows.Should().HaveCount(4);
        rows[0].OnDisplayedTarget.Should().BeFalse();
        rows[1].Submitted.Should().BeFalse();
        rows[1].PhaseTicks[0].Should().Be(5);
        rows[2].OnDisplayedTarget.Should().BeTrue();
        rows[3].OnDisplayedTarget.Should().BeTrue();

        var early = new CameraFrameTrace(10);
        for (var p = 1; p <= 2; p++)
        {
            var a = early.BeginStartupAttempt(p, 10, CameraTracePath.PreUi)!;
            Submit(early, p, a, 10, 20, target: true);
        }

        early.BeginStartupAttempt(3, 20, CameraTracePath.PreUi).Should().BeNull();

        var missedOnly = new CameraFrameTrace(10);
        for (var p = 1; p <= 4; p++)
        {
            var a = missedOnly.BeginStartupAttempt(p, 10, CameraTracePath.PreUi)!;
            Submit(missedOnly, p, a, 10, 20, target: false);
        }

        missedOnly.BeginStartupAttempt(5, 20, CameraTracePath.PreUi).Should().BeNull();
        missedOnly.StartupSnapshot().Should().OnlyContain(a => !a.OnDisplayedTarget);
    }

    [Fact]
    public void Complete_AfterTraceExpiry_OmitsStartupAndCameraRows()
    {
        const long start = 10;
        var trace = new CameraFrameTrace(start);
        var attempt = trace.BeginStartupAttempt(7, start + 1, CameraTracePath.PreUi)!;

        Submit(trace, 7, attempt, start + 1, start + System.Diagnostics.Stopwatch.Frequency * 8L, target: true);

        trace.Snapshot().Should().BeEmpty();
        trace.StartupSnapshot().Should().BeEmpty();
        trace.Format(start + System.Diagnostics.Stopwatch.Frequency * 8L).Should().NotContain("# StartupCpu");
    }

    [Fact]
    public void AppendReport_WithEarlierCameraSnapshot_OmitsNewerStartupAttempts()
    {
        var timing = new CameraStartupTiming();
        var a = timing.Begin(10, 100, CameraTracePath.PreUi)!;
        a.Finish(110);
        timing.Complete(10, a, onDisplayedTarget: true);
        var b = timing.Begin(11, 120, CameraTracePath.PreUi)!;
        b.Finish(130);
        timing.Complete(11, b, onDisplayedTarget: true);

        var text = new StringBuilder();
        timing.AppendReport(text, 1, throughPresent: 10);

        text.ToString().Should().Contain("# StartupCpu,10,").And.NotContain("# StartupCpu,11,");
    }

    [Fact]
    public void ObserveShader_DisarmedOrOtherThread_DoesNotRecordAndBudgetIsPerTrace()
    {
        CameraStartupAttempt.ObservesShader.Should().BeFalse();
        using (new CameraStartupShaderScope(null))
            CameraStartupAttempt.ObservesShader.Should().BeFalse();

        var trace = new CameraFrameTrace(100);
        for (var p = 1; p <= 2; p++)
        {
            var a = trace.BeginStartupAttempt(p, 110, CameraTracePath.PreUi)!;
            using (new CameraStartupShaderScope(a))
            {
                if (p == 1)
                {
                    var otherThreadSawScope = false;
                    var thread = new Thread(() => otherThreadSawScope = CameraStartupAttempt.ObservesShader);
                    thread.Start();
                    thread.Join();
                    otherThreadSawScope.Should().BeFalse();
                }

                for (var i = 0; i < 13; i++)
                {
                    if (CameraStartupAttempt.TryObserveShader("custom:do-not-report-this-name") is { } sample)
                    {
                        sample.BeginVertex();
                        sample.BeginPixel();
                        sample.BeginObjects();
                        sample.Finish(success: true);
                    }
                }
            }

            CameraStartupAttempt.ObservesShader.Should().BeFalse();
            Submit(trace, p, a, 110, 125, target: true);
        }

        trace.StartupSnapshot()[0].ShaderCount.Should().Be(13);
        trace.StartupSnapshot()[1].ShaderCount.Should().Be(3);
        trace.Format(125).Should().Contain("Custom").And.Contain("compileIncludeTailMs").And.NotContain("do-not-report-this-name");
    }

    [Theory]
    [InlineData("Lit|-|I|O|G", "Lit|-|I|O|G")]
    [InlineData("GroundDecal|T|-|-|G", "GroundDecal|T|-|-|G")]
    [InlineData("GroundDecal_Replay_T", "GroundDecal_Replay_T")]
    [InlineData("custom:literal-private+builtin", null)]
    [InlineData("Lit|-|I|O|private", null)]
    [InlineData("C:\\private\\path", null)]
    public void BuiltInVariant_KnownNamesOnly_DoesNotReportCustomIdentity(string name, string? expected)
        => CameraStartupAttempt.BuiltInVariant(name).Should().Be(expected);

    private static void Submit(CameraFrameTrace trace, long frame, CameraStartupAttempt attempt, long start, long finish, bool target)
    {
        var upload = new CameraUploadStamp(1, frame, frame);
        var composite = new CameraTraceComposite(frame, CameraTracePath.PreUi, CameraTraceSource.Gpu,
            upload, start, 1920, 1009, 1920, 1009);
        trace.NoteComposite(frame, in composite, finish, attempt);
        trace.Complete(frame, finish, upload, preUiTargetConfirmed: target);
    }
}
