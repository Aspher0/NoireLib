using FluentAssertions;
using NoireLib.Helpers;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Checks request isolation and the provenance of stored scene depth.</summary>
public sealed class SceneDepthHelperTests
{
    [Fact]
    public async Task ReadAtCursorAsync_WithoutGame_HasNoObservation()
    {
        var result = await SceneDepthHelper.ReadAtCursorAsync(TestContext.Current.CancellationToken);
        result.Status.Should().Be(SceneDepthReadStatus.Unavailable);
        result.Observation.Should().BeNull();
    }

    [Fact]
    public async Task ReadTexelAsync_Cancelled_ReturnsNoData()
    {
        var result = await SceneDepthHelper.ReadTexelAsync(2, 7, new CancellationToken(true));
        result.Status.Should().Be(SceneDepthReadStatus.Cancelled);
        result.Observation.Should().BeNull();
    }

    [Fact]
    public async Task Start_AlreadyPending_RejectsWithoutLosingFirstSample()
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromSeconds(60));
        var original = queue.Start(3, 5, default, 1, 123, TestContext.Current.CancellationToken);
        var second = queue.Start(9, 8, default, 1, 123, TestContext.Current.CancellationToken);
        (await second).Status.Should().Be(SceneDepthReadStatus.Busy);
        var first = queue.Current!;
        queue.Advance(first, p => p.Submitted(3, 5, new(12, 10, 12, 10, 12, 10, 12, 10), 47, 1000));
        queue.Advance(first, p => p.Observed(0x736A31));
        var result = await original;
        result.Status.Should().Be(SceneDepthReadStatus.Observed);
        result.Observation!.RawD24.Should().Be(0x736A31);
        result.Observation.SubmissionUiDraw.Should().Be(47);
        result.Observation.SubmissionTimestamp.Should().Be(1000);
        result.Observation.Texel.Should().Be((3, 5));
        result.Observation.FromPhysicalCursor.Should().BeFalse();
    }

    [Fact]
    public async Task Advance_ExpiredTicket_CannotPublishIntoNextRequest()
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromSeconds(60));
        var task = queue.Start(1, 2, default, 1, 123, TestContext.Current.CancellationToken);
        var previous = queue.Current!;
        queue.End(SceneDepthReadStatus.SourceChanged);
        (await task).Status.Should().Be(SceneDepthReadStatus.SourceChanged);
        var next = queue.Start(4, 5, default, 2, 123, TestContext.Current.CancellationToken);
        var touched = false;
        queue.Advance(previous, _ => touched = true);
        touched.Should().BeFalse();
        next.IsCompleted.Should().BeFalse();
        queue.Dispose();
        (await next).Status.Should().Be(SceneDepthReadStatus.Cancelled);
    }

    [Fact]
    public async Task Start_HiddenUi_NoDrawIsNeededForDeadline()
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromMilliseconds(30));
        var task = queue.Start(0, 0, default, 1, 123, TestContext.Current.CancellationToken);
        var result = await task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        result.Status.Should().Be(SceneDepthReadStatus.TimedOut);
        result.Observation.Should().BeNull();
        queue.Current.Should().BeNull();
    }

    [Fact]
    public async Task Advance_MapWithoutCopy_FailsClosed()
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromSeconds(60));
        var task = queue.Start(0, 0, default, 1, 123, TestContext.Current.CancellationToken);
        queue.Advance(queue.Current!, p => p.Observed(0));
        (await task).Status.Should().Be(SceneDepthReadStatus.DeviceError);
    }

    [Fact]
    public async Task Cancel_DuringPendingRead_ReleasesAndCannotPublish()
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromSeconds(60));
        using var cancel = new CancellationTokenSource();
        var task = queue.Start(2, 3, default, 1, 123, cancel.Token);
        var old = queue.Current!;
        cancel.Cancel();
        (await task).Status.Should().Be(SceneDepthReadStatus.Cancelled);
        queue.Advance(old, _ => throw new InvalidOperationException());
        queue.Current.Should().BeNull();
    }

    [Theory]
    [InlineData(0u, 0d)]
    [InlineData(0xFFFFFFu, 1d)]
    public async Task Observed_Endpoint_RemainsRawDepth(uint d24, double expected)
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromSeconds(60));
        var task = queue.Start(0, 0, default, 1, 123, TestContext.Current.CancellationToken);
        var request = queue.Current!;
        queue.Advance(request, p => p.Submitted(0, 0, new(1, 1, 1, 1, 1, 1, 1, 1), 81, 900));
        queue.Advance(request, p => p.Observed(d24));
        var observation = (await task).Observation!;
        observation.RawD24.Should().Be(d24);
        observation.NormalizedDepth.Should().Be(expected);
    }

    [Fact]
    public async Task End_PreviousTimeout_DoesNotCancelNewRequest()
    {
        using var queue = new SceneDepthQueue(TimeSpan.FromSeconds(60));
        var a = queue.Start(7, 7, default, 1, 123, TestContext.Current.CancellationToken);
        var previous = queue.Current!;
        queue.End(previous, SceneDepthReadStatus.TimedOut);
        (await a).Status.Should().Be(SceneDepthReadStatus.TimedOut);
        var b = queue.Start(7, 7, default, 1, 123, TestContext.Current.CancellationToken);
        queue.End(previous, SceneDepthReadStatus.Cancelled);
        b.IsCompleted.Should().BeFalse();
    }

}
