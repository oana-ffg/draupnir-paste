using System;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Pastes and copies, one at a time, over one clipboard host. DesktopIO adds the Windows parts:
// image conversion, notices and the drawer.
internal sealed class PasteFlow(ClipboardHost clipboard, TimeProvider time, Action keysStuck)
{
    private static readonly TimeSpan SnapshotBudget = TimeSpan.FromSeconds(1);
    private readonly SemaphoreSlim gate = new(1, 1);

    // A paste from the drawer. It takes ownership of payload. Null: the target runs as
    // administrator, and the clip was copied instead because the clipboard had not changed since
    // the paste began. Otherwise the outcome of the paste.
    //
    // Refusals (PasteRefusedException) leave the clipboard as it was and copy nothing, so a newer
    // copy is never replaced: Unrestorable asks for a confirmation bound to the clipboard it
    // describes (pass its Sequence as consent to paste anyway); every other reason lets the drawer
    // offer an explicit Copy.
    internal async Task<PasteOutcome?> PasteAsync(IPasteTarget? target, ClipboardData payload, bool sensitive, uint? consent, uint expected,
        Func<Task> dismiss, CancellationToken stop)
    {
        bool handedOver = false;
        ClipboardSnapshot? prior = null;
        try
        {
            await gate.WaitAsync(stop);
            try
            {
                if (target == null) throw new PasteRefusedException(PasteRefusal.NoTarget, "There is no window to paste into.");
                prior = await SnapshotAsync(expected, stop);
                bool elevated = target.Elevated();
                if (prior.Unrestorable is { } reason)
                {
                    // A destructive paste can be single-use. It never authorizes a fallback copy.
                    if (elevated) throw ClipboardHost.UnsafeFallback();
                    if (consent != prior.Sequence)
                        throw new PasteRefusedException(PasteRefusal.Unrestorable, reason) { Sequence = prior.Sequence };
                }
                await dismiss();
                if (elevated)
                {
                    if (!target.Elevated())
                        throw new PasteRefusedException(PasteRefusal.TargetChanged, "The target window changed during paste preparation.");
                    await clipboard.CopyAsync(payload, sensitive, prior.Sequence, stop);
                    return null;
                }
                handedOver = true;
                return await new PasteSession(clipboard, PasteTimings.Default, time, keysStuck)
                    .RunAsync(prior, payload, sensitive, target, activate: true, DateTimeOffset.MaxValue, stop);
            }
            finally { gate.Release(); }
        }
        finally
        {
            if (!handedOver)
            {
                prior?.Data.Wipe();
                payload.Wipe();
            }
        }
    }

    // An agent paste-once into the target, which must already be in front; it is never activated.
    // Every agent paste is offered as sensitive content, whatever the core's classification: it is
    // never served to a request before the keystroke, never kept in clipboard history and never
    // left on the clipboard. Takes ownership of payload.
    internal async Task<PasteOutcome> AgentPasteAsync(IPasteTarget target, ClipboardData payload, uint expected, DateTimeOffset deadline, CancellationToken token)
    {
        bool handedOver = false;
        ClipboardSnapshot? prior = null;
        try
        {
            await gate.WaitAsync(token);
            try
            {
                prior = await SnapshotAsync(expected, token);
                if (prior.Unrestorable is { } reason) throw new PasteRefusedException(PasteRefusal.Unrestorable, reason);
                var timings = PasteTimings.Default.Within(deadline - time.GetUtcNow());
                handedOver = true;
                return await new PasteSession(clipboard, timings, time, keysStuck)
                    .RunAsync(prior, payload, sensitive: true, target, activate: false, deadline, token);
            }
            finally { gate.Release(); }
        }
        finally
        {
            if (!handedOver)
            {
                prior?.Data.Wipe();
                payload.Wipe();
            }
        }
    }

    // An explicit Copy. Preparation can take seconds, so check the caller both before it
    // starts and after it returns, even if a decoder completed despite cancellation.
    internal async Task CopyAsync(Func<CancellationToken, Task<ClipboardData>> prepare, bool concealed,
        CancellationToken stop, DateTimeOffset? expires = null)
    {
        stop.ThrowIfCancellationRequested();
        if (time.GetUtcNow() >= expires) throw ClipboardHost.CopyExpired();
        var payload = await prepare(stop);
        try
        {
            await gate.WaitAsync(stop);
            try { await clipboard.CopyAsync(payload, concealed, null, stop, expires); }
            finally { gate.Release(); }
        }
        finally { payload.Wipe(); }
    }

    // Wait at most timeout for a running paste or copy to finish. False: it is still running.
    internal bool Drain(TimeSpan timeout) => gate.Wait(timeout);

    private async Task<ClipboardSnapshot> SnapshotAsync(uint expected, CancellationToken token)
    {
        try { return await clipboard.SnapshotAsync(SnapshotBudget, token, expected); }
        catch (ClipboardBusyException ex) { throw new PasteRefusedException(PasteRefusal.ClipboardBusy, ex.Message); }
    }
}
