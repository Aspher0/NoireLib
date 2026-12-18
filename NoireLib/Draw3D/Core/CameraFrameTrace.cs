using System;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading;

namespace NoireLib.Draw3D.Core;

internal readonly record struct CameraUploadStamp(long Epoch, long Sequence, long UploadPresent);

internal enum CameraTracePath : byte
{
    None,
    PreUi,
    Present,
}

internal enum CameraTraceSource : byte
{
    None,
    Gpu,
    Control,
    RenderStruct,
}

internal readonly record struct CameraTraceComposite(long Frame, CameraTracePath Path, CameraTraceSource Source,
    CameraUploadStamp Upload, long Started, uint Width, uint Height, uint DepthWidth, uint DepthHeight,
    Vector2 JitterPixels = default, bool Rejected = false);

internal readonly record struct CameraTraceFrame(long Present, long Elapsed, long Interval, long CompositeCpu,
    CameraTraceComposite Composite, CameraUploadStamp Main, bool OnDisplayedTarget, bool RepeatedUpload);

// The render thread writes an append-only prefix; readers copy only rows already published.
internal sealed class CameraFrameTrace(long start)
{
    internal const int MaximumFrames = 480;
    private const int MaximumText = 56_000;
    private static readonly long Duration = Stopwatch.Frequency * 8L;
    private readonly CameraTraceFrame[] frames = new CameraTraceFrame[MaximumFrames];
    private readonly CameraStartupTiming startup = new();
    private int count;
    private bool closed;
    private long stagedPresent = -1;
    private CameraTraceComposite staged;
    private CameraStartupAttempt? stagedStartup;
    private long submitted;
    private CameraUploadStamp lastDisplayedUpload;

    public bool IsOpen => !Volatile.Read(ref closed);

    public bool CanRecord(long now) => Volatile.Read(ref count) < MaximumFrames && now - start < Duration;

    public CameraStartupAttempt? BeginStartupAttempt(long present, long tick, CameraTracePath path)
        => CanRecord(tick) ? startup.Begin(present, tick, path) : null;

    public CameraStartupSample[] StartupSnapshot()
    {
        var length = Volatile.Read(ref count);
        return startup.Snapshot(length == 0 ? -1 : frames[length - 1].Present);
    }

    public void NoteComposite(long present, in CameraTraceComposite sample, long finished = 0, CameraStartupAttempt? attempt = null)
    {
        staged = sample;
        submitted = finished;
        stagedStartup = attempt;
        stagedPresent = present;
        attempt?.Finish(finished);
    }

    public void Complete(long present, long now, CameraUploadStamp main, bool preUiTargetConfirmed = true)
    {
        if (count != 0 && frames[count - 1].Present >= present)
            return;

        if (!CanRecord(now))
        {
            Volatile.Write(ref closed, true);
            return;
        }

        var composite = stagedPresent == present ? staged : default;
        var onDisplayedTarget = composite.Path == CameraTracePath.Present
            || (composite.Path == CameraTracePath.PreUi && preUiTargetConfirmed);
        var hasGpu = onDisplayedTarget && composite.Source == CameraTraceSource.Gpu && composite.Upload.Sequence != 0;
        var repeated = hasGpu && composite.Upload == lastDisplayedUpload;
        if (onDisplayedTarget)
            lastDisplayedUpload = hasGpu ? composite.Upload : default;

        var elapsed = now - start;
        var interval = count == 0 ? 0 : elapsed - frames[count - 1].Elapsed;
        var cpu = composite.Started > 0 && submitted >= composite.Started ? submitted - composite.Started : 0;
        frames[count] = new CameraTraceFrame(present, elapsed, interval, cpu, composite, main, onDisplayedTarget, repeated);
        startup.Complete(present, stagedPresent == present ? stagedStartup : null, onDisplayedTarget);
        Volatile.Write(ref count, count + 1);
        if (count == MaximumFrames)
            Volatile.Write(ref closed, true);
    }

    public CameraTraceFrame[] Snapshot() => frames.AsSpan(0, Volatile.Read(ref count)).ToArray();

    public string Format(long now)
    {
        var snapshot = Snapshot();
        var repeated = 0;
        foreach (var frame in snapshot)
        {
            if (frame.RepeatedUpload)
                repeated++;
        }

        var text = new StringBuilder(512 + snapshot.Length * 100);
        text.Append(CultureInfo.InvariantCulture, $"Draw3D camera trace: {snapshot.Length} presents, {repeated} repeated GPU uploads on the displayed target; {(CanRecord(now) ? "recording" : "complete")}.");
        text.Append('\n');
        text.AppendLine("present,elapsedMs,frameBoundaryMs,compositeCpuMs,frame,path,displayedTarget,source,epoch,seq,uploadPresent,mainEpoch,mainSeq,mainUploadPresent,repeat,displayW,displayH,depthW,depthH,jitterXpx,jitterYpx,rejected");
        var ms = 1000d / Stopwatch.Frequency;
        var throughPresent = -1L;
        foreach (var frame in snapshot)
        {
            var c = frame.Composite;
            var rowStart = text.Length;
            text.Append(CultureInfo.InvariantCulture,
                $"{frame.Present},{frame.Elapsed * ms:F2},{frame.Interval * ms:F2},{frame.CompositeCpu * ms:F2},{c.Frame},{c.Path},{(frame.OnDisplayedTarget ? 1 : 0)},{c.Source},{c.Upload.Epoch},{c.Upload.Sequence},{c.Upload.UploadPresent},{frame.Main.Epoch},{frame.Main.Sequence},{frame.Main.UploadPresent},{(frame.RepeatedUpload ? 1 : 0)},{c.Width},{c.Height},{c.DepthWidth},{c.DepthHeight},{c.JitterPixels.X:F3},{c.JitterPixels.Y:F3},{(c.Rejected ? 1 : 0)}");
            if (text.Length > MaximumText - 4096)
            {
                text.Length = rowStart;
                text.Append("trace truncated");
                break;
            }

            text.Append('\n');
            throughPresent = frame.Present;
        }

        startup.AppendReport(text, ms, throughPresent);
        if (text.Length > MaximumText)
            text.Length = MaximumText;

        return text.ToString();
    }
}
