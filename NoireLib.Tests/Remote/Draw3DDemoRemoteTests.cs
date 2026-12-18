using FluentAssertions;
using NoireDraw3DDemoPlugin.Remote;
using NoireLib.Draw3D;
using NoireLib.Remote;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace NoireLib.Tests;

[Collection("NoireRemote")]
public sealed class Draw3DDemoRemoteTests
{
    [Fact]
    public void DemoOwnsItsVersionedSurface()
    {
        using var remote = new Draw3DDemoRemote(Spawned, (_, _, _) => false);
        using var server = new NoireRemoteServer(new FrameworkHost(), LocalOptions());
        using var publication = server.Publish(remote, Draw3DDemoRemote.Endpoint);

        var members = server.GetEndpoint("Draw3DDemoV1")!.Members;
        members.Select(m => m.Name).Should().BeEquivalentTo("Snapshot", "CameraTrace", "ShadowProbe", "RtLog", "GameLight");
        members.Should().OnlyContain(m => m.Access == NoireRemoteAccess.Local && m.Transports == NoireRemoteTransport.Http
            && m.Thread == NoireRemoteThread.Framework);
        members.Single(m => m.Name == "Snapshot").ReadOnly.Should().BeTrue();
        members.Single(m => m.Name == "CameraTrace").ReadOnly.Should().BeTrue();
        members.Where(m => m.Name is not ("Snapshot" or "CameraTrace")).Should().OnlyContain(m => !m.ReadOnly);
    }

    [Fact]
    public void DemoOptionsCloseEveryOptionalExposure()
    {
        var options = new NoireRemoteOptions
        {
            BindAddress = IPAddress.Any, Port = 47821, EnableRemote = true, EnableDualStack = true, RemoteSecret = "unused",
            AnnounceOnNetwork = true, EnableConsole = true, EnableRemoteConsole = true, EnableFiles = true,
            AllowFleetControl = true, PublishCharacterIdentity = true, LogScope = NoireRemoteLogScope.Everything,
            PublishTraffic = true, PublishTrafficFrames = true, SendStackTraces = true,
        };
        Draw3DDemoRemote.Configure(options);

        options.BindAddress.Should().Be(IPAddress.Loopback);
        options.Port.Should().Be(0);
        options.RemoteSecret.Should().BeNull();
        options.LogScope.Should().Be(NoireRemoteLogScope.None);
        (options.EnableRemote || options.EnableDualStack || options.AnnounceOnNetwork || options.EnableConsole || options.EnableRemoteConsole
            || options.EnableFiles || options.PublishCharacterIdentity || options.AllowFleetControl || options.PublishTraffic
            || options.PublishTrafficFrames || options.SendStackTraces).Should().BeFalse();
    }

    [Fact]
    public async Task LoopbackListenerRequiresItsOwnTokenAndHasNoGenericCommand()
    {
        var token = TestContext.Current.CancellationToken;
        using var remote = new Draw3DDemoRemote(Spawned, (_, _, _) => false, () => "camera trace");
        using var testListener = new NoireRemoteServer(new FrameworkHost(), LocalOptions());
        using var server = new NoireRemoteServer(new FrameworkHost(), LocalOptions());
        using var publication = server.Publish(remote, Draw3DDemoRemote.Endpoint);
        testListener.Start();
        server.Start();
        server.Port.Should().BeGreaterThan(0).And.NotBe(testListener.Port);

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{server.Port}"),
        };
        var route = "/noire/v1/Draw3DDemoV1/Snapshot";

        using var missing = await client.GetAsync(route, token);
        missing.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        const string traceRoute = "/noire/v1/Draw3DDemoV1/CameraTrace";
        using var missingTrace = await client.GetAsync(traceRoute, token);
        missingTrace.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", testListener.Token);
        using var mismatched = await client.GetAsync(route, token);
        mismatched.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);

        using var ok = await client.GetAsync(route, token);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = NoireRemoteJson.Read<NoireRemoteEnvelope>(await ok.Content.ReadAsStringAsync(token))!;
        var snapshot = body.ResultAs<Draw3DDemoSnapshot>()!;
        snapshot.ShowcaseSpawned.Should().BeTrue();
        snapshot.Camera!.Forward.Should().Be(Vector3.UnitX);
        snapshot.Camera.FrameId.Should().Be(42);
        snapshot.Shadows.Drawn.Should().Be(2);

        using var trace = await client.GetAsync(traceRoute, token);
        trace.StatusCode.Should().Be(HttpStatusCode.OK);
        var traceBody = NoireRemoteJson.Read<NoireRemoteEnvelope>(await trace.Content.ReadAsStringAsync(token))!;
        traceBody.ResultAs<string>().Should().Be("camera trace");

        using var extra = new StringContent("{\"args\":{\"command\":\"/anything\"}}", Encoding.UTF8, "application/json");
        using var rejected = await client.PostAsync("/noire/v1/Draw3DDemoV1/RunPluginCommand", extra, token);
        var refusal = NoireRemoteJson.Read<NoireRemoteEnvelope>(await rejected.Content.ReadAsStringAsync(token))!;
        refusal.Error!.Code.Should().Be(NoireRemoteErrorCodes.UnknownMember);
    }

    [Fact]
    public async Task AuthenticatedProbeReturnsTheObservationFromItsFrame()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var remote = new Draw3DDemoRemote(Spawned, (kind, finish, _) =>
        {
            finish(kind == Draw3DDemoCapture.GameLight ? "replay trace" : null);
            return true;
        });
        using var server = new NoireRemoteServer(new FrameworkHost(), LocalOptions());
        using var publication = server.Publish(remote, Draw3DDemoRemote.Endpoint);
        server.Start();

        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);
        using var input = new StringContent("{\"args\":{}}", Encoding.UTF8, "application/json");
        var response = client.PostAsync($"http://127.0.0.1:{server.Port}/noire/v1/Draw3DDemoV1/GameLight", input, cancellation);
        while (!response.IsCompleted)
        {
            remote.OnFrame(55);
            await Task.WhenAny(response, Task.Delay(10, cancellation));
            cancellation.ThrowIfCancellationRequested();
        }

        using var ok = await response;
        var body = NoireRemoteJson.Read<NoireRemoteEnvelope>(await ok.Content.ReadAsStringAsync(cancellation))!;
        var report = body.ResultAs<Draw3DDemoReport>()!;
        report.Status.Should().Be("Completed");
        report.Text.Should().Be("replay trace");
        report.ArmedFrameId.Should().Be(55);
    }

    [Fact]
    public void CameraUsesTheActualRenderFrameEyeAndPixelCenterRay()
    {
        var eye = new Vector3(3, 5, 7);
        var view = Matrix4x4.CreateLookAtLeftHanded(eye, eye + Vector3.UnitX, Vector3.UnitY);
        Matrix4x4 projection = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0.1f, 0);
        var vp = view * projection;
        Matrix4x4.Invert(vp, out var inv).Should().BeTrue();
        var viewport = new Vector2(1920, 1009);
        var frame = new FrameContext(vp, inv, view, projection, eye, 0f, viewport, Vector2.One,
            reversedZ: true, nearPlane: 0.1f, hasDepth: true, usedFallbackCamera: true, frameId: 99);

        var snapshot = Draw3DDemoCamera.Read(in frame)!;
        snapshot.Eye.Should().Be(eye);
        Vector3.Distance(snapshot.Forward, Vector3.UnitX).Should().BeLessThan(0.001f);
        snapshot.Viewport.Should().Be(viewport);
        snapshot.Fallback.Should().BeTrue();
        snapshot.FrameId.Should().Be(99);
    }

    [Fact]
    public async Task RequestStartsOnNextFrameAndCannotReturnAnotherRequestsTrace()
    {
        Action<string?>? complete = null;
        var count = 0;
        using var remote = new Draw3DDemoRemote(Spawned, (kind, finish, _) =>
        {
            kind.Should().Be(Draw3DDemoCapture.ShadowProbe);
            count++;
            complete = finish;
            return true;
        });

        var trace = remote.ShadowProbe(TestContext.Current.CancellationToken);
        trace.IsCompleted.Should().BeFalse();
        count.Should().Be(0);
        remote.OnFrame(44);
        remote.OnFrame(45);
        count.Should().Be(1);

        var other = await remote.GameLight(TestContext.Current.CancellationToken);
        other.Status.Should().Be("Busy");
        other.Text.Should().BeNull();
        complete!("shadow 0x7FEF123AB " + string.Concat(Enumerable.Repeat("0xDEBEEF ", Draw3DDemoRemote.ReportLimit / 4)) + "\nreceiver tail");
        var result = await trace;

        result.Id.Should().NotBe(other.Id);
        result.Kind.Should().Be(Draw3DDemoCapture.ShadowProbe);
        result.ArmedFrameId.Should().Be(44);
        result.Status.Should().Be("Completed");
        result.Text.Should().StartWith("shadow [address]").And.EndWith("receiver tail").And.NotContain("0x7FEF123AB").And.NotContain("0xDEBEEF");
        result.Text!.Length.Should().BeLessThanOrEqualTo(Draw3DDemoRemote.ReportLimit);
        result.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task CancelledRequestCannotArmWhenShowcaseResumes()
    {
        var attempts = 0;
        using var remote = new Draw3DDemoRemote(Spawned, (_, _, _) => { attempts++; return true; });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var trace = remote.RtLog(cancel.Token);
        cancel.Cancel();
        var result = await trace;
        remote.OnFrame(99);
        result.Status.Should().Be("Cancelled");
        result.Text.Should().BeNull();
        attempts.Should().Be(0);
    }

    [Fact]
    public async Task UnspawnedCameraAndProbesAreUnavailable()
    {
        using var remote = new Draw3DDemoRemote(() => Spawned() with { ShowcaseSpawned = false, Camera = null }, (_, _, _) => throw new InvalidOperationException());
        var result = await remote.RtLog(TestContext.Current.CancellationToken);
        remote.OnFrame(99);
        remote.Snapshot.Camera.Should().BeNull();
        result.Status.Should().Be("Unavailable");
        result.Text.Should().BeNull();
    }

    [Fact]
    public void ShadowReportReceiverIsExclusiveAndFinishesWithItsOwnFrame()
    {
        using var probe = new NoireLib.Draw3D.Core.ShadowProbe();
        string? actual = null;
        var request = new NoireLib.Draw3D.Core.Draw3DReportRequest(text => actual = text, TestContext.Current.CancellationToken);

        probe.Arm(request).Should().BeTrue();
        probe.Arm().Should().BeFalse();
        probe.OnFrameBoundary().Should().BeTrue();
        actual.Should().BeNull();
        probe.OnFrameBoundary("frame-only").Should().BeTrue();
        actual.Should().Contain("complete frame").And.Contain("frame-only");
        probe.OnFrameBoundary().Should().BeFalse();
    }

    [Fact]
    public void FaultedShadowCaptureIsNotReportedAsComplete()
    {
        using var probe = new NoireLib.Draw3D.Core.ShadowProbe();
        string? actual = "not called";
        probe.Arm(new NoireLib.Draw3D.Core.Draw3DReportRequest(text => actual = text, TestContext.Current.CancellationToken));
        probe.OnFrameBoundary();
        probe.OnFault(new InvalidOperationException("synthetic probe read failure"));
        probe.OnFrameBoundary();
        actual.Should().BeNull();
    }

    private static Draw3DDemoSnapshot Spawned()
        => new(true, "GameReplay", "Default", true, new Draw3DDemoCamera(42, Vector3.Zero, Vector3.UnitX, new Vector2(1920, 1009), false),
            default, new Draw3DDemoShadows(4, 2, 2, 1, 7));

    private static NoireRemoteOptions LocalOptions()
    {
        var options = new NoireRemoteOptions { AutoStart = false, EnableLogging = false };
        Draw3DDemoRemote.Configure(options);
        options.PublishDirectoryRecord = false;
        return options;
    }

    private sealed class FrameworkHost : NoireRemoteStandaloneHost
    {
        public override NoireRemoteThread DefaultThread => NoireRemoteThread.Framework;
        public override bool HasHostThread => true;
    }
}
