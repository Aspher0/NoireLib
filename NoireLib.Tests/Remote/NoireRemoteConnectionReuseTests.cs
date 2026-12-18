using FluentAssertions;
using NoireLib.Remote;
using System;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// A caller polling a listener reuses its connection: every call with a connection of its own left thousands of
/// sockets waiting out their close on a machine polling four game clients several times a second.
/// </summary>
[Collection("NoireRemote")]
public sealed class NoireRemoteConnectionReuseTests : NoireRemoteTestBase
{
    [NoireRemoteClass("Reuse", Thread = NoireRemoteThread.Background, Requires = NoireRemoteReadiness.None)]
    public static class ReuseProbe
    {
        [NoireRemote]
        public static int Echo(int value) => value;
    }

    public NoireRemoteConnectionReuseTests()
    {
        NoireRemoteClient.Options.RegistryDirectory = RegistryDirectory;
        NoireRemoteClient.Refresh();
        NoireRemote.Options.PublishDirectoryRecord = true;
        NoireRemote.PublishType(typeof(ReuseProbe));
        NoireRemote.Start();
        NoireRemoteClient.Refresh();
    }

    public override void Dispose()
    {
        NoireRemoteClient.Options.RegistryDirectory = NoireRemoteDirectory.DefaultDirectory();
        NoireRemoteClient.Refresh();
        base.Dispose();
    }

    [Fact]
    public async Task TwentyCallsInARowGoOverOneConnection()
    {
        for (var call = 0; call < 20; call++)
            (await NoireRemoteClient.Endpoint("Reuse").CallAsync<int>("Echo", new { value = call }, TestContext.Current.CancellationToken)).Should().Be(call);

        ConnectionsTo(NoireRemote.Port).Should().BeLessThanOrEqualTo(2);
    }

    // Each connection a caller opened to the port, whatever its state now, seen from the listener's side.
    private static int ConnectionsTo(int port)
        => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
            .Where(connection => connection.LocalEndPoint.Port == port)
            .Select(connection => connection.RemoteEndPoint.Port)
            .Distinct()
            .Count();
}
