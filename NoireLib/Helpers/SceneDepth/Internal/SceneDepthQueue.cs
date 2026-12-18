using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace NoireLib.Helpers;

internal sealed class SceneDepthQueue(TimeSpan deadline) : IDisposable
{
    private readonly Lock gate = new();
    private SceneDepthRequest? current;
    private bool disposed;

    internal SceneDepthRequest? Current => Volatile.Read(ref current);

    internal Task<SceneDepthReadResult> Start(int x, int y, SceneDepthPointer? pointer, uint territory, nint hwnd,
        CancellationToken cancellation)
    {
        lock (gate)
        {
            if (disposed || cancellation.IsCancellationRequested)
                return Task.FromResult(new SceneDepthReadResult(SceneDepthReadStatus.Cancelled));
            if (current != null)
                return Task.FromResult(new SceneDepthReadResult(SceneDepthReadStatus.Busy));

            var next = new SceneDepthRequest(this, x, y, pointer, territory, hwnd, cancellation);
            Volatile.Write(ref current, next);
            next.Arm(deadline);
            return next.Completion.Task;
        }
    }

    internal void Advance(SceneDepthRequest request, Action<SceneDepthRequest> step)
    {
        lock (gate)
        {
            if (!ReferenceEquals(current, request))
                return;
            try
            {
                if (!Expired(request) && !request.Cancellation.IsCancellationRequested)
                    step(request);
            }
            catch (Exception)
            {
                request.Reject(SceneDepthReadStatus.DeviceError);
            }

            if (!ReferenceEquals(current, request))
                return;
            if (request.Cancellation.IsCancellationRequested)
                Finish(request, new(SceneDepthReadStatus.Cancelled));
            else if (Expired(request))
                Finish(request, new(SceneDepthReadStatus.TimedOut));
            else if (request.Result is { } result)
                Finish(request, result);
        }
    }

    internal void End(SceneDepthReadStatus reason)
    {
        lock (gate)
        {
            if (current != null)
                Finish(current, new(reason));
        }
    }

    internal void End(SceneDepthRequest request, SceneDepthReadStatus reason)
    {
        lock (gate)
        {
            if (ReferenceEquals(current, request))
                Finish(request, new(reason));
        }
    }

    private bool Expired(SceneDepthRequest request) => Stopwatch.GetElapsedTime(request.Started) >= deadline;

    private void Finish(SceneDepthRequest request, SceneDepthReadResult result)
    {
        Volatile.Write(ref current, null);
        request.Release();
        request.Completion.TrySetResult(result);
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (current != null)
                Finish(current, new(SceneDepthReadStatus.Cancelled));
        }
    }
}

internal sealed class SceneDepthRequest(SceneDepthQueue queue, int inputX, int inputY, SceneDepthPointer? pointer,
    uint territory, nint hwnd, CancellationToken cancellation)
{
    internal readonly TaskCompletionSource<SceneDepthReadResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly long Started = Stopwatch.GetTimestamp();
    internal readonly uint Territory = territory;
    internal readonly nint Window = hwnd;
    internal readonly int InputX = inputX, InputY = inputY;
    internal readonly SceneDepthPointer? Pointer = pointer;
    internal readonly CancellationToken Cancellation = cancellation;
    internal readonly SceneDepthReadback Reader = new();
    internal bool Copied { get; private set; }

    internal SceneDepthReadResult? Result { get; private set; }

    private Timer? timer;
    private CancellationTokenRegistration registration;
    private SceneDepthExtent extent;
    private int x, y;
    private ulong draw;
    private long timestamp;

    internal void Arm(TimeSpan deadline)
    {
        timer = new Timer(static state =>
        {
            var p = (SceneDepthRequest)state!;
            p.Timeout();
        }, this, deadline, System.Threading.Timeout.InfiniteTimeSpan);
        var r = Cancellation.UnsafeRegister(static (state, _) =>
        {
            var p = (SceneDepthRequest)state!;
            p.Cancel();
        }, this);
        if (Completion.Task.IsCompleted)
            r.Unregister();
        else
            registration = r;
    }

    private void Timeout() => queue.End(this, SceneDepthReadStatus.TimedOut);
    private void Cancel() => queue.End(this, SceneDepthReadStatus.Cancelled);

    internal void Submitted(int sampleX, int sampleY, in SceneDepthExtent sizes, ulong uiDraw, long submitted)
    {
        if (Copied || sizes.ActiveWidth <= 0 || sizes.ActiveHeight <= 0 || (uint)sampleX >= (uint)sizes.ActiveWidth || (uint)sampleY >= (uint)sizes.ActiveHeight)
        {
            Reject(SceneDepthReadStatus.DeviceError);
            return;
        }

        (x, y, extent, draw, timestamp) = (sampleX, sampleY, sizes, uiDraw, submitted);
        Copied = true;
    }

    internal void Observed(uint bits)
    {
        if (!Copied || bits > 0xFFFFFF)
        {
            Reject(SceneDepthReadStatus.DeviceError);
            return;
        }

        Result = new(SceneDepthReadStatus.Observed, new SceneDepthObservation(x, y, Pointer.HasValue, bits, extent, draw, timestamp));
    }

    internal void Reject(SceneDepthReadStatus reason) => Result = new(reason);

    internal void Release()
    {
        timer?.Dispose();
        registration.Unregister();
        Reader.Dispose();
    }
}
