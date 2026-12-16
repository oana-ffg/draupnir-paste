using System;
using System.Threading;

namespace Draupnir;

// Cancellation is immediate, even on a SystemEvents thread. The dispatcher
// closes views and releases the key later. Only explicit Vault activity renews it.
internal sealed class SessionBoundary(TimeProvider clock)
{
    private CancellationTokenSource generation = new();
    private long started, lastUse;
    private bool unlocked;
    private readonly object gate = new();
    internal CancellationToken Token => Volatile.Read(ref generation).Token;
    private string? generated;
    internal string? Generated
    {
        get { lock (gate) return generated; }
        set { lock (gate) { if (unlocked) generated = value; } }
    }

    internal void Invalidate()
    {
        CancellationTokenSource previous;
        lock (gate)
        {
            previous = Interlocked.Exchange(ref generation, new());
            unlocked = false;
            generated = null;
        }
        previous.Cancel();
    }

    internal void Unlock(CancellationToken token = default)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            started = lastUse = clock.GetTimestamp();
            unlocked = true;
        }
    }

    internal bool UseVault(bool renew = true)
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            if (!unlocked || clock.GetElapsedTime(lastUse, now) >= TimeSpan.FromSeconds(60) ||
                clock.GetElapsedTime(started, now) >= TimeSpan.FromMinutes(5)) return false;
            if (renew) lastUse = now;
            return true;
        }
    }
}

internal sealed class Observer(Action subscribe, Action unsubscribe)
{
    private bool active;

    internal void Start()
    {
        if (active) return;
        subscribe();
        active = true;
    }

    internal void Stop()
    {
        if (!active) return;
        unsubscribe();
        active = false;
    }
}
