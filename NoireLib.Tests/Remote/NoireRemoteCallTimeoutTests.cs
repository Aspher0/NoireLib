using FluentAssertions;
using NoireLib.Remote;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// A call's own timeout: the listener runs the member for it and the caller waits for it, whatever
/// <see cref="NoireRemoteClientOptions.CallTimeout"/> says.
/// </summary>
[Collection("NoireRemote")]
public sealed class NoireRemoteCallTimeoutTests : NoireRemoteTestBase
{
    [NoireRemoteClass("Slow", Thread = NoireRemoteThread.Background, Requires = NoireRemoteReadiness.None)]
    public static class SlowProbe
    {
        [NoireRemote]
        public static async Task<int> Wait(int milliseconds, CancellationToken cancellationToken)
        {
            await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
            return milliseconds;
        }
    }

    public NoireRemoteCallTimeoutTests()
    {
        NoireRemoteClient.Options.RegistryDirectory = RegistryDirectory;
        NoireRemoteClient.Options.CallTimeout = TimeSpan.FromMilliseconds(300);
        NoireRemoteClient.Refresh();
        NoireRemote.Options.PublishDirectoryRecord = true;
        NoireRemote.PublishType(typeof(SlowProbe));
        NoireRemote.Start();
        NoireRemoteClient.Refresh();
    }

    public override void Dispose()
    {
        NoireRemoteClient.Options.RegistryDirectory = NoireRemoteDirectory.DefaultDirectory();
        NoireRemoteClient.Options.CallTimeout = TimeSpan.FromSeconds(10);
        NoireRemoteClient.Refresh();
        base.Dispose();
    }

    // DofusMC: a fight action waits for its humanized pause up to 30 s, and the caller's default cut it at 12 s.
    [Fact]
    public async Task ACallLongerThanTheDefaultEndsWithinItsOwnTimeout()
    {
        var waited = await NoireRemoteClient.Endpoint("Slow").CallAsync<int>("Wait", new { milliseconds = 900 }, TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);

        waited.Should().Be(900);
    }

    [Fact]
    public async Task TheSameCallWithoutItsOwnTimeoutFails()
    {
        var call = async () => await NoireRemoteClient.Endpoint("Slow").CallAsync<int>("Wait", new { milliseconds = 900 }, TestContext.Current.CancellationToken);

        await call.Should().ThrowAsync<NoireRemoteException>();
    }

    [Fact]
    public async Task AShortTimeoutCutsTheCall()
    {
        NoireRemoteClient.Options.CallTimeout = TimeSpan.FromSeconds(10);
        var call = async () => await NoireRemoteClient.Endpoint("Slow").CallAsync<int>("Wait", new { milliseconds = 3000 }, TimeSpan.FromMilliseconds(200),
            TestContext.Current.CancellationToken);

        await call.Should().ThrowAsync<NoireRemoteException>();
    }
}
