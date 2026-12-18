using FluentAssertions;
using NoireLib.Remote;
using System;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// One connection carries many requests: an answer says keep-alive, the next request comes on the same socket, and the
/// listener closes it once idle for its keep-alive timeout, or at once when the caller or the options ask.
/// </summary>
[Collection("NoireRemote")]
public sealed class NoireRemoteKeepAliveTests : IDisposable
{
    private NoireRemoteServer? server;

    public void Dispose() => server?.Dispose();

    [Fact]
    public async Task TwoRequestsShareOneConnection()
    {
        Start(TimeSpan.FromSeconds(15));
        using var socket = await ConnectAsync();
        var stream = socket.GetStream();

        var first = await AskAsync(stream, closing: false);
        var second = await AskAsync(stream, closing: false);

        first.Should().StartWith("HTTP/1.1 200").And.Contain("Connection: keep-alive");
        second.Should().StartWith("HTTP/1.1 200").And.Contain("Connection: keep-alive");
    }

    // A caller from before the keep-alive asks to close: its connection still ends with its answer.
    [Fact]
    public async Task ACallerAskingToCloseHasItsConnectionClosed()
    {
        Start(TimeSpan.FromSeconds(15));
        using var socket = await ConnectAsync();
        var stream = socket.GetStream();

        var answer = await AskAsync(stream, closing: true);

        answer.Should().Contain("Connection: close");
        (await ClosedAsync(stream)).Should().BeTrue();
    }

    [Fact]
    public async Task AnIdleConnectionIsClosedAfterTheKeepAliveTimeout()
    {
        Start(TimeSpan.FromMilliseconds(300));
        using var socket = await ConnectAsync();
        var stream = socket.GetStream();

        await AskAsync(stream, closing: false);
        await Task.Delay(800, TestContext.Current.CancellationToken);

        (await ClosedAsync(stream)).Should().BeTrue();
    }

    [Fact]
    public async Task NoKeepAliveTimeoutClosesEveryConnectionAfterItsAnswer()
    {
        Start(TimeSpan.Zero);
        using var socket = await ConnectAsync();
        var stream = socket.GetStream();

        var answer = await AskAsync(stream, closing: false);

        answer.Should().Contain("Connection: close");
        (await ClosedAsync(stream)).Should().BeTrue();
    }

    private void Start(TimeSpan keepAlive)
    {
        server = new NoireRemoteServer(new NoireRemoteStandaloneHost(), new NoireRemoteOptions
        {
            AutoStart = false,
            PublishDirectoryRecord = false,
            EnableLogging = false,
            KeepAliveTimeout = keepAlive,
        });
        server.Start();
    }

    private async Task<TcpClient> ConnectAsync()
    {
        var socket = new TcpClient();
        await socket.ConnectAsync("127.0.0.1", server!.Port, TestContext.Current.CancellationToken);
        return socket;
    }

    // Sends a ping and reads its whole answer: the headers and the body their length announces.
    private async Task<string> AskAsync(NetworkStream stream, bool closing)
    {
        var request = "GET " + NoireRemotePaths.Prefix + NoireRemotePaths.Ping + " HTTP/1.1\r\n"
            + "Host: 127.0.0.1:" + server!.Port + "\r\n"
            + "Authorization: Bearer " + server.Token + "\r\n"
            + (closing ? "Connection: close\r\n" : "")
            + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), TestContext.Current.CancellationToken);

        var received = new StringBuilder();
        var buffer = new byte[4096];
        var headerEnd = -1;
        var length = 0;

        while (headerEnd < 0 || received.Length < headerEnd + 4 + length)
        {
            var read = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken);
            read.Should().BePositive("the answer must arrive whole");
            received.Append(Encoding.ASCII.GetString(buffer, 0, read));

            if (headerEnd < 0 && (headerEnd = received.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
            {
                var head = received.ToString(0, headerEnd);
                var marker = head.IndexOf("Content-Length: ", StringComparison.OrdinalIgnoreCase);
                var end = head.IndexOf("\r\n", marker, StringComparison.Ordinal);
                length = int.Parse(head[(marker + 16)..(end < 0 ? head.Length : end)], CultureInfo.InvariantCulture);
            }
        }

        return received.ToString();
    }

    private static async Task<bool> ClosedAsync(NetworkStream stream)
    {
        try
        {
            var read = await stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            return read == 0;
        }
        catch (System.IO.IOException)
        {
            return true;
        }
    }
}
