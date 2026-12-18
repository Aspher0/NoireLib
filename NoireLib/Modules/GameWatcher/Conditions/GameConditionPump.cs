using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;

namespace NoireLib.GameWatcher;

// The shared tick pump behind waits: while at least one waiter is active, it evaluates them once per framework tick,
// and detaches entirely when the last waiter completes - waits are demand-activated like everything else. All
// completions run inline on the framework thread.
internal static class GameConditionPump
{
    private static readonly GameConditionWaiters Shared = new();
    private static readonly object AttachGate = new();
    private static bool attached;

    // The waiter runs once per framework tick with the UTC time and returns true when its wait completed, which
    // removes it.
    public static void Register(Func<DateTimeOffset, bool> waiter)
    {
        Shared.Register(waiter);

        lock (AttachGate)
        {
            if (!attached && NoireService.IsInitialized())
            {
                NoireService.Framework.Update += OnUpdate;
                attached = true;
            }
        }
    }

    public static int ActiveWaiterCount => Shared.Count;

    private static void OnUpdate(IFramework framework)
    {
        lock (AttachGate)
        {
            if (Shared.Count == 0)
            {
                NoireService.Framework.Update -= OnUpdate;
                attached = false;
                return;
            }
        }

        Shared.Pump(DateTimeOffset.UtcNow);
    }
}

// The waiters of the pump. Evaluating them once a frame allocates nothing: the copy they run from and the list of
// completed ones are kept between frames.
internal sealed class GameConditionWaiters
{
    private readonly object gate = new();
    private readonly List<Func<DateTimeOffset, bool>> waiters = [];
    private readonly List<Func<DateTimeOffset, bool>> snapshot = [];
    private readonly List<Func<DateTimeOffset, bool>> completed = [];

    public int Count
    {
        get
        {
            lock (gate)
                return waiters.Count;
        }
    }

    public void Register(Func<DateTimeOffset, bool> waiter)
    {
        ArgumentNullException.ThrowIfNull(waiter);

        lock (gate)
            waiters.Add(waiter);
    }

    // Runs every waiter once. A waiter completing a task can resume its continuation inline and register another
    // waiter, so the waiters run from a copy and the completed ones are removed afterwards. Framework thread only.
    public void Pump(DateTimeOffset now)
    {
        lock (gate)
        {
            snapshot.Clear();
            snapshot.AddRange(waiters);
        }

        try
        {
            foreach (var waiter in snapshot)
            {
                bool done;

                try
                {
                    done = waiter(now);
                }
                catch (Exception ex)
                {
                    NoireLogger.LogError<NoireGameWatcher>(ex, "A game-condition waiter threw and was removed.");
                    done = true;
                }

                if (done)
                    completed.Add(waiter);
            }

            if (completed.Count == 0)
                return;

            lock (gate)
            {
                foreach (var waiter in completed)
                    waiters.Remove(waiter);
            }
        }
        finally
        {
            // The waiters are let go of until the next frame copies them again.
            snapshot.Clear();
            completed.Clear();
        }
    }
}
