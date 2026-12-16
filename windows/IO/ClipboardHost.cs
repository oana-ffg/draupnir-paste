using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Another app kept the clipboard open for longer than the operation could wait.
internal sealed class ClipboardBusyException() : IOException("Another app is holding the clipboard. Try again.");

// A clipboard write failed. Emptied: the clipboard had already been emptied, so what was on it
// before is gone from it.
internal sealed class ClipboardWriteException(bool emptied, Exception inner) : IOException(inner.Message, inner)
{
    internal bool Emptied { get; } = emptied;
}

// Everything this app puts on the clipboard goes through here: paste offers with delayed
// rendering, restores, copies, and concealed copies that clear themselves after 60 seconds. All
// clipboard work runs on the clipboard thread, and each transaction (check, then write, then roll
// back on failure) happens within one opening of the clipboard.
//
// Acting on a placement requires the exact generation. Cleanup requires the same live placement
// and window. Each successful EmptyClipboard retires our previous placement, even on the same HWND.
// An unexpected conversion or a format added without emptying must not strand protected bytes.
//
// Cleanup that another app blocks (it holds the clipboard open) is not given up: it stays pending,
// shown as a problem, and retried until it is done, superseded or the host shuts down.
internal sealed class ClipboardHost : IDisposable
{
    internal const string CleanupProblem = "clipboard-cleanup", RestoreProblem = "clipboard-restore";
    private const long SnapshotBudget = 64 * 1024 * 1024;
    private static readonly TimeSpan OpenRetry = TimeSpan.FromMilliseconds(20), CopyBudget = TimeSpan.FromSeconds(1),
        SnapshotTime = TimeSpan.FromSeconds(1), FirstCleanupRetry = TimeSpan.FromMilliseconds(250), LastCleanupRetry = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan ConcealedLife = TimeSpan.FromSeconds(60);
    private readonly IClipboardSystem system;
    private readonly Problems problems;
    private readonly TimeProvider time;
    private readonly Action<Exception> failed;
    private readonly Func<bool> excluded;
    private readonly CancellationTokenSource stop = new();
    private readonly ClipboardProtection protection;
    // Queueing a cleanup cannot itself depend on PostMessage succeeding. Any thread can
    // register one, but only the clipboard thread can execute it, with the clipboard open.
    private readonly List<(Func<bool> Retry, Placed? Placement)> pending = [];
    private int reportedCloseFailure;
    // Only the last write of this opening can gain synthesized formats at close.
    // A read-only opening must never revalidate an earlier placement.
    private (Placed Placement, HashSet<uint> Formats)? written;
    private bool retrying, drained;
    private volatile bool closing;
    private long session;
    private long Session => Interlocked.Read(ref session);

    // failed receives clipboard failures nothing else reports, on any thread.
    internal ClipboardHost(IClipboardSystem system, Problems problems, TimeProvider time, Action<Exception> failed, Func<bool> excluded)
    {
        this.system = system;
        this.problems = problems;
        this.time = time;
        this.failed = failed;
        this.excluded = excluded;
        protection = new(system.Register);
    }

    internal uint Sequence => system.Sequence;

    // Optional operation trace used by the disposable Windows runner. No clipboard bytes.
    internal Action<string, Placed>? Trace { get; init; }

    // Raised on the clipboard thread after the clipboard changed.
    internal event Action? Changed
    {
        add => system.Changed += value;
        remove => system.Changed -= value;
    }

    // Run body with the clipboard open, retrying for at most budget while another app holds it.
    // Body does not start once token is cancelled.
    internal async Task<T> LockedAsync<T>(Func<T> body, TimeSpan budget, CancellationToken token)
    {
        var start = time.GetTimestamp();
        while (true)
        {
            var (opened, value) = await system.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (budget > TimeSpan.Zero && time.GetElapsedTime(start) >= budget) throw new ClipboardBusyException();
                if (!system.TryOpen()) return (false, default(T)!);
                try
                {
                    token.ThrowIfCancellationRequested();
                    return (true, body());
                }
                finally { Close(); }
            }, token);
            if (opened) return value;
            if (time.GetElapsedTime(start) >= budget) throw new ClipboardBusyException();
            await Task.Delay(OpenRetry, token);
        }
    }

    private void Close()
    {
        var last = written;
        uint before = last?.Placement.Generation ?? 0;
        written = null;
        if (!system.Close())
        {
            failed(new Win32Exception("Windows did not release the clipboard."));
            return;
        }
        if (last == null) return;
        var (placement, formats) = last.Value;
        uint observed = system.Sequence;
        if (placement.Generation == before && Held(placement))
            ConfirmConversions(placement, formats, observed);
        Trace?.Invoke($"CloseClipboard before={before} after={observed} delta={unchecked(observed - before)}", placement);
    }

    private void ConfirmConversions(Placed placement, HashSet<uint> formats, uint observed)
    {
        // CloseClipboard itself can advance the sequence once per synthesized
        // format. Only accept that exact change, on the same live placement.
        // Another writer may even add a format without taking ownership.
        int supplied = formats.Count;
        ClipboardFormats.AddConversions(formats);
        try
        {
            if (unchecked(observed - placement.Generation) == formats.Count - supplied &&
                formats.SetEquals(system.FormatIds()) && Held(placement) && system.Sequence == observed)
            {
                placement.Generation = observed;
                return;
            }
            if (Held(placement)) ReportChange(placement);
        }
        catch (Win32Exception ex)
        {
            // The format list can grow between CountClipboardFormats and
            // GetUpdatedClipboardFormats. Warn only if our item was amended.
            const int ErrorInsufficientBuffer = 122;
            if (ex.NativeErrorCode == ErrorInsufficientBuffer && Held(placement)) ReportChange(placement);
            else placement.Unverified = true;
            if (ex.NativeErrorCode != ErrorInsufficientBuffer) failed(ex);
        }
    }

    private void ReportChange(Placed placed)
    {
        if (placed.Unverified) return;
        placed.Unverified = true;
        problems.Report(RestoreProblem, CoreCode.Error,
            "The clipboard changed while Draupnir still owned it. Check the clipboard before pasting again.",
            problems.Dismiss(RestoreProblem));
    }

    // Clipboard thread. A placement still on the clipboard exactly as we left it.
    private bool Ours(Placed placed) => Held(placed) && !placed.Unverified && system.Sequence == placed.Generation;

    // Clipboard thread. Our window still owns the placement, though another app may have added to it.
    private bool Held(Placed placed) => system.Owner == placed && !placed.Gone && system.Owned;

    // Replace the clipboard with formats owned by next. Clipboard thread, clipboard open. The
    // only way we regain ownership is through this write. Retire our exact predecessor
    // on success. Foreign replacements are detected by the live owner check, without
    // depending on the timing of WM_DESTROYCLIPBOARD.
    private void Write(IEnumerable<(uint Format, byte[]? Data)> formats, Placed? next, Action? check = null,
        Offer? settling = null)
    {
        var supplied = new HashSet<uint>();
        check?.Invoke();
        var previous = system.Owner as Placed;
        try { system.Empty(); }
        catch (Win32Exception ex) { throw new ClipboardWriteException(emptied: false, ex); }
        // The shutdown thread can lose its post while Set is still copying
        // bytes. Publish the successor before retiring the old placement.
        if (settling != null) settling.Partial = next;
        system.Owner = next;
        previous?.Retire();
        try
        {
            foreach (var (format, data) in formats)
            {
                check?.Invoke();
                system.Set(format, data);
                supplied.Add(format);
            }
            // Cancellation or expiry inside the last SetClipboardData still has to roll back
            // under this open. Settlement itself is deliberately uncancellable.
            check?.Invoke();
        }
        catch (Exception ex) { throw new ClipboardWriteException(emptied: true, ex); }
        finally
        {
            // The in-open value is needed immediately for rollback. Close checks
            // the final placement even if the body exits through an exception.
            if (next != null) next.Generation = system.Sequence;
            written = next == null ? null : (next, supplied);
        }
    }

    // Markers that keep a transient or concealed clip out of Windows clipboard history, Cloud
    // Clipboard and other clipboard tools. They go on before any content.
    private List<(uint, byte[]?)> Markers(bool offer)
    {
        var markers = new List<(uint, byte[]?)>
        {
            (protection.Exclude, new byte[4]), (protection.History, new byte[4]), (protection.Cloud, new byte[4])
        };
        if (offer) markers.Add((protection.Injected, BitConverter.GetBytes(1)));
        return markers;
    }

    // A restore is not a new copy: the markers keep it out of clipboard history and other tools.
    private IEnumerable<(uint, byte[]?)> Restoring(ClipboardSnapshot prior) => prior.Data.Formats.Count == 0
        ? []
        : Markers(offer: false).Concat(prior.Data.Formats.Select(entry => (entry.Format, (byte[]?)entry.Data)));

    // A stopped queue rejects work before it starts. Once Empty succeeds, Write wraps
    // failures for rollback. Settlement has its own failure path and must still run at quit.
    private async Task<T> OpenForPasteAsync<T>(Func<T> body, TimeSpan budget, CancellationToken token)
    {
        try
        {
            return await LockedAsync(() =>
            {
                CheckRunning();
                return body();
            }, budget, token);
        }
        catch (ClipboardBusyException ex) { throw new PasteRefusedException(PasteRefusal.ClipboardBusy, ex.Message); }
        catch (ClipboardStoppedException ex) { throw new PasteRefusedException(PasteRefusal.Cancelled, ex.Message); }
    }

    private void CheckRunning()
    {
        if (closing) throw new PasteRefusedException(PasteRefusal.Cancelled, "Draupnir is closing.");
    }

    // The clipboard before a paste, read under one opening that also settles any pending cleanup
    // first. Sequence is the clipboard's sequence number after reading, which a paste checks
    // again under the opening that writes the offer.
    internal async Task<ClipboardSnapshot> SnapshotAsync(TimeSpan budget, CancellationToken token, uint? expected = null)
    {
        var (snapshot, restored) = await OpenForPasteAsync(() =>
        {
            if (expected is { } sequence && sequence != system.Sequence) throw ClipboardChanged();
            if (!ResolvePending()) throw new ClipboardBusyException();
            return (Snapshot(), written?.Placement);
        }, budget, token);
        // Resolving a pending restore can make this a write opening. Use only its
        // verified generation, never a fresh sample of an unlocked clipboard.
        return restored == null ? snapshot : snapshot with { Sequence = restored.Generation };
    }

    // Clipboard thread, clipboard open. Protection and provenance are decided before any content is
    // read. Another app's concealed, transient or history-excluded copy cannot be put back with its
    // protection (a password manager clears it on its own timer only while it owns it), so it is
    // unrestorable; so is a copy that has no format Draupnir can copy, or one too large or slow to
    // read. Our own restores and copies carry our markers and are restorable; a concealed copy of
    // ours keeps its expiry.
    private ClipboardSnapshot Snapshot()
    {
        var clock = Stopwatch.StartNew();
        var own = system.Owned && system.Owner is Placed placed && Ours(placed) ? placed : null;
        var listed = system.Formats();
        var data = new ClipboardData([]);
        ClipboardSnapshot Unrestorable(string reason)
        {
            data.Wipe();
            return new(data, reason, system.Sequence, system.OwnerWindow);
        }
        if (own is Copied { Expires: not null } timed && timed.Session != Session)
            return Unrestorable("A concealed copy from before a session lock is awaiting cleanup.");
        if (own is Offer) return Unrestorable("Draupnir's previous paste is still on the clipboard.");
        bool Available(uint format) => listed.Any(entry => entry.Format == format);
        if (own == null && (excluded() || protection.Protected(Available, system.Read)))
            return Unrestorable("The clipboard holds a copy another app (such as a password manager) keeps private, which Draupnir cannot put back with that protection.");
        var copy = ClipboardFormats.Plan(listed).Where(format => !protection.Marker(format)).ToList();
        if (listed.Count > 0 && copy.Count == 0)
            return Unrestorable("The clipboard holds only formats that Draupnir cannot copy, so it could not be put back after pasting.");
        long total = 0;
        foreach (uint format in copy)
        {
            if (clock.Elapsed > SnapshotTime) return Unrestorable("The clipboard took too long to read.");
            var read = system.Read(format, SnapshotBudget - total);
            switch (read.Status)
            {
                case ReadStatus.Empty:
                    // An empty placeholder, such as Office's "Embed Source": nothing to put back.
                    continue;
                case ReadStatus.TooLarge:
                    return Unrestorable("The clipboard holds more than Draupnir can put back after pasting.");
                case ReadStatus.Unreadable:
                    var name = listed.FirstOrDefault(entry => entry.Format == format).Name;
                    return Unrestorable($"The clipboard holds something that cannot be put back ({name ?? $"clipboard format {format}"}).");
            }
            total += read.Data!.Length;
            data.Formats.Add((format, read.Data));
            if (clock.Elapsed > SnapshotTime) return Unrestorable("The clipboard took too long to read, so it could not be put back after pasting.");
        }
        if (listed.Count != 0 && data.Formats.Count == 0)
            return Unrestorable("The clipboard has no readable content to put back.");
        return new(data, null, system.Sequence, system.OwnerWindow, (own as Copied)?.Expires);
    }

    // The paste offer for a snapshot and payload. It takes ownership of both: they are wiped once
    // the paste ends (Release) and any clipboard cleanup it needs has finished.
    internal Offer Prepare(ClipboardSnapshot prior, ClipboardData payload, bool sensitive) =>
        new(this, prior, payload, sensitive);

    // Offer the payload with delayed rendering, under one opening that first checks the request is
    // still wanted and that the clipboard is still the snapshot. A failed write is rolled back to
    // the snapshot before the clipboard is released.
    internal Task PublishAsync(Offer offer, DateTimeOffset deadline, CancellationToken token) => OpenForPasteAsync(() =>
    {
        if (time.GetUtcNow() >= deadline) throw new PasteRefusedException(PasteRefusal.Expired, "The request deadline passed before the paste.");
        if (system.Sequence != offer.Prior.Sequence || system.OwnerWindow != offer.Prior.OwnerWindow)
        {
            Trace?.Invoke($"Publish rejected prior={offer.Prior.Sequence} owner={offer.Prior.OwnerWindow:X}", offer);
            throw ClipboardChanged();
        }
        var formats = Markers(offer: true).Concat(offer.Payload.Formats.Select(entry => (entry.Format, (byte[]?)null)));
        try { Write(formats, offer); }
        catch (ClipboardWriteException ex)
        {
            failed(ex);
            offer.Invalidated = true;
            var cleanup = ex.Emptied ? RollBack(offer) : SettleResult.Done;
            throw new PasteRefusedException(PasteRefusal.WriteFailed, "Draupnir could not write to the clipboard. Nothing was pasted.").After(cleanup);
        }
        return true;
    }, CopyBudget, token);

    private static PasteRefusedException ClipboardChanged() =>
        new(PasteRefusal.ClipboardChanged, "The clipboard changed during preparation. Nothing was pasted or copied.");

    // Clipboard thread, clipboard open: put the snapshot back after a partial publication.
    private SettleResult RollBack(Offer offer) =>
        SettleOrDefer(offer, offer.Prior.Unrestorable == null ? Settlement.Restore : Settlement.Clear);

    // Arm the offer on the clipboard thread, where requests for it are answered, so a request is
    // handled wholly before or wholly after arming. False: the offer is no longer ours, or a
    // request for it came before arming.
    internal Task<bool> ArmAsync(Offer offer, CancellationToken token) => system.InvokeAsync(() =>
    {
        bool arm = !offer.Invalidated && Ours(offer);
        if (arm) offer.Armed = true;
        Trace?.Invoke($"Arm accepted={arm} samePlacement={system.Owner == offer}", offer);
        return arm;
    }, token);

    // Any thread: whether the offer is still the clipboard, unchanged since our last write or render.
    internal bool Current(Offer offer)
    {
        bool current = !offer.Invalidated && !offer.Gone && !offer.Unverified && system.Owned && system.Sequence == offer.Generation;
        if (!current) Trace?.Invoke("Current rejected", offer);
        return current;
    }

    // Replace the offer as settlement says if it is still on the clipboard. A clipboard held by
    // another app for longer than budget leaves the cleanup pending: it is retried until done.
    internal async Task<SettleResult> SettleAsync(Offer offer, Settlement settlement, TimeSpan budget)
    {
        offer.Invalidated = true;
        try { return await LockedAsync(() => SettleOrDefer(offer, settlement), budget, CancellationToken.None); }
        catch (ClipboardBusyException) { return DeferSettle(offer, settlement); }
        catch (Win32Exception ex)
        {
            failed(ex);
            return DeferSettle(offer, settlement);
        }
        catch (ClipboardStoppedException ex)
        {
            failed(ex);
            problems.Report(RestoreProblem, CoreCode.Error,
                "The clipboard window closed before cleanup. Check the clipboard.", problems.Dismiss(RestoreProblem));
            return SettleResult.Failed;
        }
    }

    // Clipboard thread, clipboard open.
    private SettleResult SettleOrDefer(Offer offer, Settlement settlement)
    {
        var result = Settle(offer, settlement);
        return result == SettleResult.Pending ? DeferSettle(offer, settlement) : result;
    }

    // The window cannot service retries or expiry timers once destruction starts.
    // Clipboard thread, clipboard open. Only an ordinary snapshot can outlive it.
    private void SettleOnClose(Offer offer)
    {
        var settlement = offer.Prior is { Unrestorable: null, ConcealedUntil: null }
            ? Settlement.Restore : Settlement.Clear;
        Settle(offer, settlement);
        FinishOnClose(offer);
    }

    // Render-all can also arrive for an offer already queued for retry, or after
    // a foreign write. A disappearing window cannot service that queue.
    private void FinishOnClose(Offer offer)
    {
        lock (pending)
        {
            if (pending.RemoveAll(entry => entry.Placement == offer) != 0 && pending.Count == 0)
                problems.Clear(CleanupProblem);
            if (Abandon(offer)) ReportCloseFailure();
        }
    }

    // Warning only. Losing the window can leave rendered data with no owner.
    // A foreign EmptyClipboard with no HWND also leaves no owner, but no formats.
    private bool MayRemain(Placed placement) => !placement.Gone &&
        (system.Owned || (system.OwnerWindow == 0 && !system.DefinitelyEmpty));

    private bool Abandon(Placed? placement)
    {
        // A failed revoke post targets the session, not a particular placement.
        // The live placement is checked independently in the final drain.
        if (placement == null) return false;
        if (placement is not Offer offer) return MayRemain(placement);
        if (offer.Result != null) return false;
        offer.Invalidated = true;
        bool remaining = MayRemain(offer.Partial ?? offer);
        return offer.RecordSettlement(remaining ? SettleResult.Failed : SettleResult.Superseded) == SettleResult.Failed;
    }

    private void ReportCloseFailure(Exception? cause = null)
    {
        const string message = "Draupnir could not restore or clear the clipboard while closing. Check the clipboard before pasting.";
        problems.Report(RestoreProblem, CoreCode.Error, message, problems.Dismiss(RestoreProblem));
        CleanupFailure(cause ?? new IOException(message));
    }

    // The final restore, retry and fallback clear comprise one shutdown incident.
    private void CleanupFailure(Exception error)
    {
        if (!stop.IsCancellationRequested || Interlocked.Exchange(ref reportedCloseFailure, 1) == 0) failed(error);
    }

    // Retain available buffers for a later attempt. A released offer can only be cleared.
    private SettleResult DeferSettle(Offer offer, Settlement settlement)
    {
        Defer(() => Settle(offer, settlement) != SettleResult.Pending, offer);
        // A concurrent drain can finish the offer during registration.
        return offer.Result ?? SettleResult.Pending;
    }

    // Clipboard thread, clipboard open. Once this runs, the offer serves no more requests.
    private SettleResult Settle(Offer offer, Settlement settlement)
    {
        using var buffers = offer.UseBuffers();
        if (!buffers.Active) return ClearReleased(offer);
        offer.Invalidated = true;
        var placement = offer.Partial ?? offer;
        var result = SettleResult.Superseded;
        if (Held(placement))
        {
            Trace?.Invoke($"Settle {settlement}", placement);
            if (system.Sequence != placement.Generation) ReportChange(placement);
            result = Replace(offer, settlement);
        }
        if (result == SettleResult.Superseded) Trace?.Invoke("Settle superseded", placement);
        return offer.RecordSettlement(result);
    }

    // The caller can release a rendered offer before cleanup, e.g. if the
    // queue stops. Neither restoring nor keeping is possible after a wipe.
    private SettleResult ClearReleased(Offer offer)
    {
        if (offer.Result is { } done) return done;
        offer.Invalidated = true;
        return offer.RecordSettlement(ClearPlacement(offer.Partial ?? offer));
    }

    // Clipboard thread, clipboard open: write the settlement, retrying once; a sensitive offer
    // that cannot be replaced is cleared instead. Pending: even clearing failed.
    private SettleResult Replace(Offer offer, Settlement settlement)
    {
        // Clearing an expired timed copy counts as a successful restore. Only the original
        // destructive choice needs a distinct outcome for the drawer.
        var success = settlement == Settlement.Clear ? SettleResult.Cleared : SettleResult.Done;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (settlement == Settlement.Restore && offer.Prior.ConcealedUntil is { } until &&
                (offer.Revoked || until <= time.GetUtcNow())) settlement = Settlement.Clear;
            // EmptyClipboard destroys the previous owner even on a retry. Each attempt needs
            // a fresh placement so a later clear or concealed-copy expiry still recognizes it.
            var (formats, next) = settlement switch
            {
                Settlement.Restore => (Restoring(offer.Prior), Placement(offer)),
                Settlement.Keep => (offer.Payload.Formats.Select(entry => (entry.Format, (byte[]?)entry.Data)), new Copied(null, offer.Session)),
                _ => (Enumerable.Empty<(uint, byte[]?)>(), (Placed?)null)
            };
            try
            {
                Write(formats, next, settling: offer);
                if (next is Copied { Expires: { } expires } copy) _ = ExpireAsync(copy, expires);
                return success;
            }
            catch (ClipboardWriteException ex)
            {
                CleanupFailure(ex);
            }
        }
        try
        {
            Write([], null);
            if (settlement == Settlement.Clear) return success;
            problems.Report(RestoreProblem, CoreCode.Error,
                "Draupnir could not put your previous clipboard back after the write failed, so it emptied the clipboard.",
                problems.Dismiss(RestoreProblem));
            return SettleResult.Failed;
        }
        catch (ClipboardWriteException ex)
        {
            CleanupFailure(ex);
            return SettleResult.Pending;
        }
    }

    // How a restored snapshot is owned: our own concealed copy comes back with its remaining time.
    private static Placed Placement(Offer offer) => offer.Prior.ConcealedUntil is { } expires
        ? new Copied(expires, offer.Session) : new Restored(offer.Session);

    internal static PasteRefusedException UnsafeFallback() =>
        new(PasteRefusal.Elevated, "The target runs as administrator and the clipboard cannot be restored. Nothing was copied.");

    internal static PasteRefusedException CopyExpired() =>
        new(PasteRefusal.Expired, "The copy expired before it could be placed on the clipboard.");

    // Explicit Copy replaces the clipboard without asking its owner to render anything.
    // Only the automatic fallback (expected supplied) requires a restorable snapshot.
    internal Task CopyAsync(ClipboardData data, bool concealed, uint? expected, CancellationToken token,
        DateTimeOffset? expires = null) => OpenForPasteAsync(() =>
    {
        var clearAt = expires;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            CheckRunning();
            if (time.GetUtcNow() >= clearAt) throw CopyExpired();
        }
        Check();
        Offer? fallback = null;
        if (expected is { } sequence)
        {
            if (system.Sequence != sequence)
                throw new PasteRefusedException(PasteRefusal.ClipboardChanged, "The clipboard changed, so Draupnir did not replace it.");
            var prior = Snapshot();
            if (prior.Unrestorable != null) throw UnsafeFallback();
            fallback = Prepare(prior, new ClipboardData([]), concealed);
        }

        if (concealed)
        {
            var ordinaryLimit = time.GetUtcNow() + ConcealedLife;
            if (clearAt == null || clearAt > ordinaryLimit) clearAt = ordinaryLimit;
        }
        var copy = new Copied(clearAt, Session);
        try
        {
            var formats = data.Formats.Select(entry => (entry.Format, (byte[]?)entry.Data));
            Write(concealed ? Markers(offer: false).Concat(formats) : formats, copy, Check);
            if (clearAt is { } until) _ = ExpireAsync(copy, until);
        }
        catch (ClipboardWriteException ex)
        {
            var cleanup = ex.Emptied ? UndoCopy(copy, fallback) : SettleResult.Done;
            if (ex.InnerException is PasteRefusedException refused) throw refused.After(cleanup);
            if (ex.InnerException is OperationCanceledException && cleanup == SettleResult.Done)
                throw new OperationCanceledException("The copy was cancelled.", ex, token);
            failed(ex);
            throw new PasteRefusedException(PasteRefusal.WriteFailed, "Draupnir could not copy the clip.", cleanup);
        }
        finally { fallback?.Release(); }
        return true;
    }, CopyBudget, token);

    // Clipboard thread, still under the write open. The failed placement owns any partial data.
    private SettleResult UndoCopy(Copied copy, Offer? fallback)
    {
        if (fallback != null)
        {
            fallback.Partial = copy;
            return RollBack(fallback);
        }

        bool cleared = ClearIfHeld(copy);
        if (!cleared) Defer(() => ClearIfHeld(copy), copy);
        problems.Report(RestoreProblem, CoreCode.Error, cleared
            ? "Copy stopped after replacing the previous clipboard. The clipboard was cleared."
            : "Copy stopped after replacing the previous clipboard. Check the clipboard before pasting.",
            problems.Dismiss(RestoreProblem));
        return cleared ? SettleResult.Done : SettleResult.Pending;
    }

    // Session lock/suspend: invalidate delayed requests immediately on the window thread.
    // Retry an occupied clipboard only for this placement, never a later copy.
    internal async Task RevokeAsync()
    {
        // Revoke synchronously, even if posting fails or an older cleanup runs first.
        long atLock = Interlocked.Increment(ref session);
        try { await system.InvokeAsync(() => Revoke(atLock, open: false), stop.Token); }
        catch (Exception ex) when (closing && ex is ClipboardStoppedException or OperationCanceledException)
        {
            // Dispose owns the final cleanup and reports any failure itself.
        }
        catch (Win32Exception ex)
        {
            failed(ex);
            Defer(() => Revoke(atLock, open: true));
        }
    }

    private bool Revoke(long atLock, bool open)
    {
        if (system.Owner is not Placed current || current.Session >= atLock || !Held(current)) return true;
        if (current is not (Offer or Copied { Expires: not null })) return true;

        bool Clear() => current is Offer active
            ? Settle(active, active.Prior.Unrestorable == null ? Settlement.Restore : Settlement.Clear) != SettleResult.Pending
            : ClearIfHeld((Copied)current);
        if (open) return Clear();
        if (system.TryOpen())
        {
            try { if (Clear()) return true; }
            finally { Close(); }
        }
        if (current is Offer waiting) DeferSettle(waiting, waiting.Prior.Unrestorable == null ? Settlement.Restore : Settlement.Clear);
        else Defer(Clear, current);
        return false;
    }

    // Clear a concealed copy at its expiry if it is still ours, retrying while another app holds
    // the clipboard.
    private async Task ExpireAsync(Copied copy, DateTimeOffset expires)
    {
        try
        {
            var left = expires - time.GetUtcNow();
            if (left > TimeSpan.Zero) await Task.Delay(left, time, stop.Token);
            bool cleared;
            try { cleared = await LockedAsync(() => ClearIfHeld(copy), CopyBudget, stop.Token); }
            catch (ClipboardBusyException) { cleared = false; }
            catch (Win32Exception ex) { failed(ex); cleared = false; }
            if (!cleared) Defer(() => ClearIfHeld(copy), copy);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down: Dispose clears a concealed copy that is still ours.
        }
        catch (ClipboardStoppedException) when (closing)
        {
            // The window closed while the timer fired; Dispose cleared the copy.
        }
        catch (Exception ex) { failed(ex); }
    }

    // Clipboard thread, clipboard open. True once the copy is gone, by us or by anyone else.
    private bool ClearIfHeld(Copied copy) => ClearPlacement(copy) != SettleResult.Pending;

    private SettleResult ClearPlacement(Placed placement)
    {
        if (!Held(placement)) return SettleResult.Superseded;
        if (system.Sequence != placement.Generation) ReportChange(placement);
        try
        {
            Write([], null);
            return SettleResult.Cleared;
        }
        catch (ClipboardWriteException ex)
        {
            CleanupFailure(ex);
            return SettleResult.Pending;
        }
    }

    private void Defer(Func<bool> cleanup, Placed? placement = null)
    {
        lock (pending)
        {
            // A failed post can return after the final drain.
            if (drained)
            {
                if (Abandon(placement)) ReportCloseFailure();
                return;
            }
            if (placement is Offer offer && !offer.TryHold())
            {
                if (offer.Result != null || pending.Exists(entry => entry.Placement == offer)) return;
                cleanup = () => ClearReleased(offer) != SettleResult.Pending;
            }
            pending.Add((cleanup, placement));
            problems.Report(CleanupProblem, CoreCode.Busy,
                "Draupnir could not yet restore or clear the clipboard. It will keep trying. Check the clipboard before pasting.");
            if (retrying || stop.IsCancellationRequested) return;
            retrying = true;
        }
        _ = RetryAsync();
    }

    // Clipboard thread, clipboard open. Only the active retry loop can retire itself.
    private bool ResolvePending(bool fromRetry = false)
    {
        lock (pending)
        {
            pending.RemoveAll(entry => entry.Retry());
            if (pending.Count != 0) return false;
            if (fromRetry) retrying = false;
            problems.Clear(CleanupProblem);
            return true;
        }
    }

    private async Task RetryAsync()
    {
        var delay = FirstCleanupRetry;
        try
        {
            while (true)
            {
                await Task.Delay(delay, time, stop.Token);
                bool done;
                try
                {
                    done = await LockedAsync(() => ResolvePending(fromRetry: true), TimeSpan.Zero, stop.Token);
                }
                catch (ClipboardBusyException) { done = false; }
                catch (Win32Exception ex) { failed(ex); done = false; }
                if (done) return;
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, LastCleanupRetry.Ticks));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down: Dispose makes the last attempt.
        }
        catch (Exception ex)
        {
            failed(ex);
            lock (pending)
            {
                if (!drained)
                    problems.Report(CleanupProblem, CoreCode.Error,
                        "Draupnir stopped trying to put back or clear the clipboard after a paste or a concealed copy. Check the clipboard.",
                        problems.Dismiss(CleanupProblem));
            }
        }
    }

    public async Task WaitClosedAsync(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (system.InUse && clock.Elapsed < timeout) await Task.Delay(OpenRetry);
    }

    // Withdraw offers synchronously, before waiting for the pipe or capture to drain.
    internal void BeginShutdown() => closing = true;

    private async Task FinalCleanupAsync(CancellationToken token)
    {
        Exception? error = null;
        bool done = false;
        try
        {
            done = await LockedAsync(() =>
            {
                // An unresolved retry already tried the placement that is still ours.
                if (!ResolvePending()) return false;
                if (system.Owner is Copied { Expires: not null } copy) return ClearIfHeld(copy);
                if (system.Owner is Offer offer) SettleOnClose(offer);
                return true;
            }, TimeSpan.FromSeconds(2), token);
        }
        catch (Exception ex) { error = ex; }

        // Even a failed open (or dead window) must release every deferred hold.
        // Ownership and Gone are readable without the window thread.
        lock (pending)
        {
            drained = true;
            // An explicit concealed copy can replace a deferred offer before its retry.
            bool unresolved = !done && system.Owner is Placed live &&
                live is Offer or Copied { Expires: not null } && MayRemain(live);
            foreach (var (_, placement) in pending)
                unresolved |= Abandon(placement);
            pending.Clear();
            problems.Clear(CleanupProblem);
            if (unresolved) ReportCloseFailure(error);
            else if (error != null && error is not ClipboardBusyException) CleanupFailure(error);
        }
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        BeginShutdown();
        stop.Cancel();
        // Observe drain failures on the worker, even if the UI has stopped waiting.
        using var limit = new CancellationTokenSource();
        var token = limit.Token;
        var drain = Task.Run(async () =>
        {
            try { await FinalCleanupAsync(token); }
            catch (Exception ex) { failed(ex); }
        });
        try
        {
            if (!drain.Wait(TimeSpan.FromSeconds(3)))
            {
                // Cancellation can immediately wake the drain with a less useful error.
                try { ReportCloseFailure(new TimeoutException("The final clipboard cleanup timed out.")); }
                finally { limit.Cancel(); }
            }
        }
        finally { system.Dispose(); }
    }

    // Something this app put on the clipboard.
    internal abstract class Placed(long session) : IClipboardOwner
    {
        internal long Session { get; } = session;
        private volatile bool gone;
        private volatile uint generation;

        // The sequence number after our last write or render.
        internal uint Generation
        {
            get => generation;
            set => generation = value;
        }

        // An unexpected zero delta can leave Generation unchanged. Never adopt the
        // placement or repeat a dismissed warning once verification failed.
        internal volatile bool Unverified;
        internal bool Gone => gone;
        public virtual void Render(uint format) { }
        public virtual void RenderAll() { }
        internal void Retire() => gone = true;
    }

    // A snapshot put back after a paste.
    private sealed class Restored(long session) : Placed(session);

    // An explicit copy; a concealed one expires.
    private sealed class Copied(DateTimeOffset? expires, long session) : Placed(session)
    {
        internal DateTimeOffset? Expires => expires;
    }

    // A paste offer: markers now, the content only when an app asks for it.
    internal sealed class Offer : Placed
    {
        private readonly ClipboardHost host;
        private readonly TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object wipe = new();
        private volatile bool invalidated;
        private bool held, released;
        private int users;

        // The most recent replacement begun by this settlement, including
        // a partial write in progress when the shutdown thread checks it.
        internal volatile Placed? Partial;
        internal bool Revoked => host.closing || Session != host.Session;

        internal Offer(ClipboardHost host, ClipboardSnapshot prior, ClipboardData payload, bool sensitive)
            : base(host.Session)
        {
            this.host = host;
            Prior = prior;
            Payload = payload;
            Sensitive = sensitive;
        }

        internal ClipboardSnapshot Prior { get; }
        internal ClipboardData Payload { get; }
        // Sensitive content is never served to a request that came before arming.
        internal bool Sensitive { get; }
        // Clipboard thread only.
        internal bool Armed { get; set; }
        // A request came before arming.
        internal bool ReadEarly { get; private set; }
        // Final settlement is also read by failed posts and the shutdown drain.
        internal SettleResult? Result
        {
            get { lock (wipe) return field; }
            private set;
        }

        internal bool Invalidated
        {
            get => invalidated || Revoked;
            set => invalidated = value;
        }

        // The first successful render after arming is a timing hint. A hosted window can
        // use another process to read the clipboard, and any reader can open it without a HWND.
        private (long Start, TimeSpan Limit)? deliveryWait;

        internal async Task<bool> WaitForDeliveryAsync(TimeSpan timeout)
        {
            lock (delivered)
            {
                if (delivered.Task.IsCompleted) return true;
                deliveryWait = (host.time.GetTimestamp(), timeout);
            }
            await Task.WhenAny(delivered.Task, Task.Delay(timeout, host.time));
            lock (delivered)
            {
                // A render already inside Set wins. Otherwise withdraw before waiting for
                // the clipboard to close, even if the reader holds it throughout cleanup.
                if (delivered.Task.IsCompleted) return true;
                invalidated = true;
                return false;
            }
        }

        // The state is read once, at entry: a request that began unarmed is answered as unarmed.
        public override void Render(uint format)
        {
            bool armed = Armed;
            using var buffers = UseBuffers();
            if (!buffers.Active) return;
            host.Trace?.Invoke($"WM_RENDERFORMAT requested={format}", this);
            if (Invalidated || !host.Ours(this)) return;
            if (!armed && Sensitive)
            {
                // Another app asked before the keystroke. Release nothing, and give up the paste.
                ReadEarly = true;
                invalidated = true;
                return;
            }
            foreach (var (offered, data) in Payload.Formats)
            {
                if (offered != format) continue;
                lock (delivered)
                {
                    if (Invalidated) return;
                    // Timer continuations can be delayed. Check the same monotonic deadline
                    // at the point of release, without blocking subsequent formats on success.
                    if (!delivered.Task.IsCompleted && deliveryWait is { } wait &&
                        host.time.GetElapsedTime(wait.Start) >= wait.Limit) return;
                    host.system.Set(format, data);
                    Generation = host.system.Sequence;
                    if (armed) delivered.TrySetResult();
                    host.Trace?.Invoke($"WM_RENDERFORMAT served={format}", this);
                }
                return;
            }
        }

        // WM_RENDERALLFORMATS: the window closes while the offer is on the clipboard. Sensitive
        // content, and anything no longer wanted, never outlives Draupnir; anything else stays pasteable.
        public override void RenderAll()
        {
            using var buffers = UseBuffers();
            if (!buffers.Active && Result != null) return;
            var system = host.system;
            if (!system.TryOpen())
            {
                host.FinishOnClose(this);
                return;
            }
            try
            {
                if (!buffers.Active || Sensitive || Invalidated || !host.Ours(this)) host.SettleOnClose(this);
                else foreach (var (format, data) in Payload.Formats) system.Set(format, data);
            }
            finally { host.Close(); }
        }

        // A failed post on the caller thread may coincide with revocation on the window
        // thread. Register the lifetime exactly once while adding to pending.
        internal bool TryHold()
        {
            lock (wipe)
            {
                if (held || Result != null || released) return false;
                held = true;
                return true;
            }
        }

        // A stopped queue can release a caller while another clipboard job
        // is rendering or restoring. Count readers without holding the wipe
        // lock across a clipboard call or a pending-queue operation.
        internal BufferUse UseBuffers()
        {
            lock (wipe)
            {
                if (Result != null || (released && !held)) return default;
                users++;
                return new(this);
            }
        }

        internal readonly ref struct BufferUse(Offer? owner)
        {
            internal bool Active => owner != null;
            public void Dispose()
            {
                if (owner == null) return;
                lock (owner.wipe)
                {
                    owner.users--;
                    owner.WipeIfUnused();
                }
            }
        }

        // The first terminal outcome wins, even if a concurrent attempt is still pending.
        internal SettleResult RecordSettlement(SettleResult result)
        {
            lock (wipe)
            {
                if (Result is { } done) return done;
                if (result == SettleResult.Pending) return result;
                Result = result;
                held = false;
                WipeIfUnused();
                return result;
            }
        }

        internal void Release()
        {
            lock (wipe)
            {
                released = true;
                WipeIfUnused();
            }
        }

        private void WipeIfUnused()
        {
            if (!released || held || users != 0) return;
            Prior.Data.Wipe();
            Payload.Wipe();
        }
    }
}
