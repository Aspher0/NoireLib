using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;

namespace NoireLib.Helpers;

/// <summary>Reads a stored texel of the game's scene depth texture without identifying its writer.</summary>
public static class SceneDepthHelper
{
    private static readonly Lock Gate = new();
    private const string DisposeKey = "NoireLib_Internal_SceneDepthHelper";
    private static Runtime? runtime;

    /// <summary>Reads the same-index native D24 texel for the physical game cursor captured on this framework-thread call.</summary>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The historical observation or failure reason.</returns>
    public static Task<SceneDepthReadResult> ReadAtCursorAsync(CancellationToken cancellationToken = default)
        => Start(true, 0, 0, cancellationToken);

    /// <summary>Reads a native scene depth texture index without using the pointer or a screen mapping.</summary>
    /// <param name="x">Zero-based native column.</param>
    /// <param name="y">Zero-based native row.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The historical observation or failure reason.</returns>
    public static Task<SceneDepthReadResult> ReadTexelAsync(int x, int y, CancellationToken cancellationToken = default)
        => Start(false, x, y, cancellationToken);

    private static Task<SceneDepthReadResult> Start(bool cursor, int x, int y, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Failed(SceneDepthReadStatus.Cancelled);
        if (!NoireService.IsInitialized() || !NoireService.Framework.IsInFrameworkUpdateThread ||
            NoireService.Framework.IsFrameworkUnloading || !InGame())
            return Failed(SceneDepthReadStatus.Unavailable);
        if (x < 0 || y < 0)
            return Failed(SceneDepthReadStatus.InvalidTexel);

        lock (Gate)
        {
            var owner = NoireService.PluginInterface;
            if (runtime == null || !ReferenceEquals(owner, runtime.Owner))
            {
                var next = new Runtime(owner);
                if (!NoireLibMain.RegisterOnDispose(DisposeKey, next.Close))
                    return Failed(SceneDepthReadStatus.Unavailable);
                next.Attach();
                runtime = next;
            }

            return runtime.Begin(cursor, x, y, token);
        }
    }

    private static Task<SceneDepthReadResult> Failed(SceneDepthReadStatus reason) => Task.FromResult(new SceneDepthReadResult(reason));

    private static bool InGame() => NoireService.ClientState.IsLoggedIn &&
        !NoireService.Condition[ConditionFlag.BetweenAreas] && !NoireService.Condition[ConditionFlag.BetweenAreas51];

    private sealed class Runtime(IDalamudPluginInterface owner)
    {
        internal readonly IDalamudPluginInterface Owner = owner;
        private readonly SceneDepthQueue queue = new(TimeSpan.FromMilliseconds(250));
        private Action<SceneDepthRequest>? advance;
        private bool closed;

        internal void Attach()
        {
            advance = Advance;
            Owner.UiBuilder.Draw += Draw;
            Owner.UiBuilder.ResizeBuffers += Invalidate;
            NoireService.ClientState.TerritoryChanged += ChangeTerritory;
            NoireService.ClientState.Logout += Logout;
        }

        internal Task<SceneDepthReadResult> Begin(bool cursor, int x, int y, CancellationToken token)
        {
            if (closed)
                return Failed(SceneDepthReadStatus.Cancelled);
            if (queue.Current != null)
                return Failed(SceneDepthReadStatus.Busy);
            var hwnd = Owner.UiBuilder.WindowHandlePtr;
            if (hwnd == 0)
                return Failed(SceneDepthReadStatus.Unavailable);
            SceneDepthPointer? pointer = null;
            if (cursor)
            {
                if (!SceneDepthCursor.TrySample(hwnd, out var initial))
                    return Failed(SceneDepthReadStatus.PointerUnavailable);
                pointer = initial;
            }

            return queue.Start(x, y, pointer, NoireService.ClientState.TerritoryType, hwnd, token);
        }

        private void Draw()
        {
            if (queue.Current is { } p)
                queue.Advance(p, advance!);
        }

        private void Advance(SceneDepthRequest request)
        {
            if (!InGame() || request.Territory != NoireService.ClientState.TerritoryType ||
                request.Window != Owner.UiBuilder.WindowHandlePtr)
            {
                request.Reject(SceneDepthReadStatus.SourceChanged);
                return;
            }

            if (request.Copied)
            {
                if (request.Reader.TryMap(out var bits, out var outcome))
                    request.Observed(bits);
                else if (outcome != SceneDepthReadStatus.Busy)
                    request.Reject(outcome);
                return;
            }

            Submit(request);
        }

        private void Submit(SceneDepthRequest request)
        {
            if (!SceneDepthReadback.TryDescribe(request.Window, out var extent, out var status))
            {
                request.Reject(status);
                return;
            }

            int x = request.InputX, y = request.InputY;
            if (request.Pointer is { } original && !SceneDepthCursor.TryMap(request.Window, in original, in extent, out x, out y))
            {
                request.Reject(SceneDepthReadStatus.MappingMismatch);
                return;
            }

            var lateStatus = SceneDepthReadStatus.PointerUnavailable;
            bool StillValid()
            {
                if (request.Cancellation.IsCancellationRequested || Stopwatch.GetElapsedTime(request.Started).TotalMilliseconds >= 250 ||
                    !InGame() || request.Territory != NoireService.ClientState.TerritoryType || request.Window != Owner.UiBuilder.WindowHandlePtr)
                {
                    lateStatus = SceneDepthReadStatus.SourceChanged;
                    return false;
                }
                return request.Pointer is not { } expected ||
                    (SceneDepthCursor.TryMap(request.Window, in expected, in extent, out var px, out var py) && x == px && y == py);
            }

            if (!request.Reader.TrySubmit(request.Window, in extent, x, y, out status, StillValid))
            {
                request.Reject(status == SceneDepthReadStatus.PointerUnavailable ? lateStatus : status);
                return;
            }

            request.Submitted(x, y, in extent, Owner.UiBuilder.FrameCount, Stopwatch.GetTimestamp());
        }

        private void ChangeTerritory(uint territory) => Invalidate();
        private void Logout(int type, int code) => Invalidate();
        private void Invalidate()
        {
            lock (Gate)
                queue.End(SceneDepthReadStatus.SourceChanged);
        }

        internal void Close()
        {
            lock (Gate)
            {
                if (closed)
                    return;
                closed = true;
                Owner.UiBuilder.Draw -= Draw;
                Owner.UiBuilder.ResizeBuffers -= Invalidate;
                NoireService.ClientState.TerritoryChanged -= ChangeTerritory;
                NoireService.ClientState.Logout -= Logout;
                queue.Dispose();
                NoireLibMain.UnregisterOnDispose(DisposeKey);
            }
        }
    }
}
