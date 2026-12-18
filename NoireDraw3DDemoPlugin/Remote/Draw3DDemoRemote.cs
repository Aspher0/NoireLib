using NoireLib.Draw3D;
using NoireLib.Remote;
using System;
using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NoireDraw3DDemoPlugin.Remote;

internal sealed partial class Draw3DDemoRemote(Func<Draw3DDemoSnapshot> readSnapshot, Draw3DDemoRemote.StartCapture startCapture,
    Func<string>? readCameraTrace = null) : IDisposable
{
    internal const string Endpoint = "Draw3DDemoV1";
    internal const int ReportLimit = 64 * 1024;
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MinCaptureInterval = TimeSpan.FromSeconds(2);
    private readonly object gate = new();
    private CaptureRequest? request;
    private bool disposed;
    private long? lastRequest;

    internal delegate bool StartCapture(Draw3DDemoCapture capture, Action<string?> complete, CancellationToken cancellationToken);

    internal static void Configure(NoireRemoteOptions options)
    {
        options.BindAddress = IPAddress.Loopback;
        options.Port = 0;
        options.EnableRemote = false;
        options.EnableDualStack = false;
        options.RemoteSecret = null;
        options.AnnounceOnNetwork = false;
        options.EnableConsole = false;
        options.EnableRemoteConsole = false;
        options.EnableFiles = false;
        options.AllowFleetControl = false;
        options.PublishDirectoryRecord = true;
        options.PublishCharacterIdentity = false;
        options.LogScope = NoireRemoteLogScope.None;
        options.PublishTraffic = false;
        options.PublishTrafficFrames = false;
        options.SendExceptionType = false;
        options.SendStackTraces = false;
    }

    [NoireRemote(Access = NoireRemoteAccess.Local, Transports = NoireRemoteTransport.Http, Thread = NoireRemoteThread.Framework, Requires = NoireRemoteReadiness.None, Description = "Read the Showcase camera and Draw3D counters.")]
    public Draw3DDemoSnapshot Snapshot => readSnapshot();

    [NoireRemote(Access = NoireRemoteAccess.Local, Transports = NoireRemoteTransport.Http, Thread = NoireRemoteThread.Framework, Requires = NoireRemoteReadiness.None, Description = "Read the bounded first-spawn camera trace without starting a capture.")]
    public string CameraTrace => readCameraTrace?.Invoke() ?? string.Empty;

    [NoireRemote(Access = NoireRemoteAccess.Local, Transports = NoireRemoteTransport.Http, Thread = NoireRemoteThread.Framework, Requires = NoireRemoteReadiness.None, TimeoutSeconds = 6, Description = "Record one full frame of shadow groups. May briefly stall rendering.")]
    public Task<Draw3DDemoReport> ShadowProbe(CancellationToken cancellationToken)
        => Capture(Draw3DDemoCapture.ShadowProbe, cancellationToken);

    [NoireRemote(Access = NoireRemoteAccess.Local, Transports = NoireRemoteTransport.Http, Thread = NoireRemoteThread.Framework, Requires = NoireRemoteReadiness.None, TimeoutSeconds = 6, Description = "Record one frame of render-target binds.")]
    public Task<Draw3DDemoReport> RtLog(CancellationToken cancellationToken)
        => Capture(Draw3DDemoCapture.RtLog, cancellationToken);

    [NoireRemote(Access = NoireRemoteAccess.Local, Transports = NoireRemoteTransport.Http, Thread = NoireRemoteThread.Framework, Requires = NoireRemoteReadiness.None, TimeoutSeconds = 6, Description = "Record one Game Replay lighting trace without image dumps.")]
    public Task<Draw3DDemoReport> GameLight(CancellationToken cancellationToken)
        => Capture(Draw3DDemoCapture.GameLight, cancellationToken);

    internal void OnFrame(long frameId)
    {
        var current = Volatile.Read(ref request);
        if (current == null || current.Token.IsCancellationRequested || Interlocked.Exchange(ref current.Started, 1) != 0)
            return;

        current.ArmedFrameId = frameId;
        try
        {
            if (!startCapture(current.Kind, current.Complete, current.Token))
                current.Complete(null);
        }
        catch (Exception ex)
        {
            NoireLib.NoireLogger.LogError(ex, "Draw3D remote capture could not start.");
            current.Complete(null);
        }
    }

    private async Task<Draw3DDemoReport> Capture(Draw3DDemoCapture kind, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        if (!readSnapshot().ShowcaseSpawned)
            return new Draw3DDemoReport(id, kind, "Unavailable", null, null, false);

        CaptureRequest current;
        lock (gate)
        {
            if (disposed)
                return new Draw3DDemoReport(id, kind, "Unavailable", null, null, false);

            if (request != null || lastRequest is { } last && Stopwatch.GetElapsedTime(last) < MinCaptureInterval)
                return new Draw3DDemoReport(id, kind, "Busy", null, null, false);

            lastRequest = Stopwatch.GetTimestamp();
            current = new CaptureRequest(kind, cancellationToken);
            Volatile.Write(ref request, current);
        }

        try
        {
            var report = await current.Result.Task.WaitAsync(current.Token).ConfigureAwait(false);
            if (report == null)
                return new Draw3DDemoReport(id, kind, "Unavailable", current.FrameId, null, false);

            var text = AddressPattern().Replace(report, "[address]");
            var capped = text.Length > ReportLimit;
            if (capped)
            {
                const string gap = "\n[report truncated]\n";
                var head = (ReportLimit - gap.Length) * 2 / 3;
                var tail = ReportLimit - gap.Length - head;
                text = text[..head] + gap + text[^tail..];
            }

            return new Draw3DDemoReport(id, kind, "Completed", current.FrameId, text, capped);
        }
        catch (OperationCanceledException)
        {
            return new Draw3DDemoReport(id, kind, cancellationToken.IsCancellationRequested ? "Cancelled" : "TimedOut", current.FrameId, null, false);
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(request, current))
                    Volatile.Write(ref request, null);
                current.Cancellation.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            request?.Cancellation.Cancel();
        }
    }

    [GeneratedRegex(@"\b0x[0-9a-f]{6,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddressPattern();

    private sealed class CaptureRequest
    {
        internal readonly CancellationTokenSource Cancellation;
        internal readonly CancellationToken Token;
        internal readonly TaskCompletionSource<string?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Draw3DDemoCapture Kind;
        internal int Started;
        internal long ArmedFrameId;

        internal CaptureRequest(Draw3DDemoCapture kind, CancellationToken caller)
        {
            Kind = kind;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(caller);
            Token = Cancellation.Token;
            Cancellation.CancelAfter(CaptureTimeout);
        }

        internal long? FrameId => ArmedFrameId == 0 ? null : ArmedFrameId;

        internal void Complete(string? report) => Result.TrySetResult(report);
    }
}

internal enum Draw3DDemoCapture
{
    ShadowProbe,
    RtLog,
    GameLight,
}

internal sealed record Draw3DDemoReport(Guid Id, Draw3DDemoCapture Kind, string Status, long? ArmedFrameId, string? Text, bool Truncated);

internal sealed record Draw3DDemoSnapshot(bool ShowcaseSpawned, string Lighting, string ImmediateLighting, bool GameLightingEnabled, Draw3DDemoCamera? Camera, Draw3DStats Renderer, Draw3DDemoShadows Shadows)
{
    public Draw3DReplayMeasurements? ReplayPerformance { get; init; }
}

internal sealed record Draw3DDemoShadows(int Entered, int Drawn, int Skipped, int NearField, int Meshes);

internal sealed record Draw3DDemoCamera(long FrameId, Vector3 Eye, Vector3 Forward, Vector2 Viewport, bool Fallback)
{
    internal static Draw3DDemoCamera? Read(in FrameContext frame)
        => frame.TryScreenToRay(frame.ViewportSize * 0.5f, out _, out var forward)
           && Vector3.Dot(forward, forward) is > 0.999f and < 1.001f
           && float.IsFinite(frame.EyePos.X) && float.IsFinite(frame.EyePos.Y) && float.IsFinite(frame.EyePos.Z)
            ? new Draw3DDemoCamera(frame.FrameId, frame.EyePos, forward, frame.ViewportSize, frame.UsedFallbackCamera)
            : null;
}
