using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Another app kept the clipboard open for longer than the operation could wait.
internal sealed class ClipboardBusyException() : IOException("Another app is holding the clipboard. Try again.");

// Everything this app puts on the clipboard goes through here: paste offers with delayed
// rendering, restores, copies, and concealed copies that clear themselves after 60 seconds.
// All clipboard work runs on the ClipboardWindow thread, opened and closed within one work item.
[SupportedOSPlatform("windows")]
internal sealed class ClipboardHost : IClipboardHost, IDisposable
{
    private static readonly TimeSpan OpenRetry = TimeSpan.FromMilliseconds(20), CopyBudget = TimeSpan.FromSeconds(1),
        ConcealedLife = TimeSpan.FromSeconds(60);
    private readonly ClipboardWindow window;
    private readonly Action<Exception> failed;
    private readonly CancellationTokenSource stop = new();
    // The concealed copy on the clipboard, if any; clipboard thread only.
    private Placed? concealedCopy;

    // failed receives clipboard failures nothing else reports, on any thread.
    internal ClipboardHost(Action<Exception> failed)
    {
        this.failed = failed;
        window = new ClipboardWindow(failed);
    }

    // Raised on the clipboard thread after the clipboard changed.
    internal event Action? Changed
    {
        add => window.Changed += value;
        remove => window.Changed -= value;
    }

    // Run body with the clipboard open, retrying for at most budget while another app holds it.
    internal async Task<T> LockedAsync<T>(Func<T> body, TimeSpan budget, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var (opened, value) = await window.InvokeAsync(() =>
            {
                if (!NativeClipboard.TryOpen(window.Handle)) return (false, default(T)!);
                try
                {
                    token.ThrowIfCancellationRequested();
                    return (true, body());
                }
                finally
                {
                    if (!NativeClipboard.Close()) failed(new Win32Exception("Windows did not release the clipboard."));
                }
            }, token);
            if (opened) return value;
            if (clock.Elapsed >= budget) throw new ClipboardBusyException();
            await Task.Delay(OpenRetry, token);
        }
    }

    // Clipboard thread only, with the clipboard open.
    private bool Ours(Placed placed) => window.Owner == placed && !placed.Gone && NativeClipboard.Owner == window.Handle;

    // Replace the clipboard. Our own EmptyClipboard must not count as someone else's change, so the
    // previous owner is detached first. Clipboard thread only, with the clipboard open.
    private void Replace(System.Collections.Generic.IEnumerable<(uint, byte[]?)> formats, Placed? next)
    {
        window.Owner = null;
        concealedCopy = null;
        NativeClipboard.Write(formats);
        window.Owner = next;
    }

    // The clipboard before a paste. Our own concealed copy is not worth keeping: the paste replaces
    // it, and afterwards the clipboard is empty.
    internal Task<ClipboardSnapshot> SnapshotAsync(TimeSpan budget, CancellationToken token) => LockedAsync(
        () => concealedCopy is { } copy && Ours(copy) ? ClipboardSnapshot.Empty() : NativeClipboard.Snapshot(), budget, token);

    public async Task<IPasteOffer> OfferAsync(ClipboardData payload, bool concealed, uint targetProcess, CancellationToken token)
    {
        var offer = new Offer(payload, concealed, targetProcess);
        try
        {
            await LockedAsync(() =>
            {
                Replace(NativeClipboard.Markers(injected: true).Concat(payload.Formats.Select(entry => (entry.Format, (byte[]?)null))), offer);
                return true;
            }, CopyBudget, token);
        }
        catch (ClipboardBusyException ex) { throw new PasteRefusedException(PasteRefusal.ClipboardBusy, ex.Message); }
        return offer;
    }

    public async Task<SettleResult> SettleAsync(IPasteOffer offer, ClipboardSnapshot prior, Settlement settlement, TimeSpan budget)
    {
        var placed = (Offer)offer;
        try
        {
            return await LockedAsync(() =>
            {
                if (!Ours(placed)) return SettleResult.Superseded;
                var formats = settlement switch
                {
                    Settlement.Restore => NativeClipboard.Restoring(prior.Data),
                    // The person chose to paste over an unrestorable clipboard: the clip stays as a real copy.
                    Settlement.Keep => placed.Payload.Formats.Select(entry => (entry.Format, (byte[]?)entry.Data)),
                    _ => []
                };
                try { Replace(formats, settlement == Settlement.Keep ? new Placed() : null); }
                catch (Exception first) when (first is Win32Exception)
                {
                    // Retried once while the clipboard is still open, so no other app can interfere.
                    failed(first);
                    Replace(formats, settlement == Settlement.Keep ? new Placed() : null);
                }
                return SettleResult.Done;
            }, budget, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ClipboardBusyException or Win32Exception)
        {
            failed(ex);
            return SettleResult.Failed;
        }
    }

    public async Task WaitClosedAsync(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (NativeClipboard.InUse && clock.Elapsed < timeout) await Task.Delay(OpenRetry);
    }

    // An explicit copy: a real copy, or a concealed one that stays out of clipboard history and
    // clears itself after 60 seconds if it is still on the clipboard.
    internal async Task CopyAsync(ClipboardData data, bool concealed, CancellationToken token)
    {
        var placed = new Placed();
        await LockedAsync(() =>
        {
            var formats = data.Formats.Select(entry => (entry.Format, (byte[]?)entry.Data));
            Replace(concealed ? NativeClipboard.Markers(injected: false).Concat(formats) : formats, placed);
            if (concealed) concealedCopy = placed;
            return true;
        }, CopyBudget, token);
        // ExpireAsync reports its own failures.
        if (concealed) _ = ExpireAsync(placed);
    }

    private async Task ExpireAsync(Placed placed)
    {
        try
        {
            await Task.Delay(ConcealedLife, stop.Token);
            await ClearConcealedAsync(placed);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down: Dispose clears the copy.
        }
        catch (ObjectDisposedException) when (stop.IsCancellationRequested)
        {
            // The window closed while the timer fired; Dispose cleared the copy.
        }
    }

    // Empty the clipboard if a concealed copy (only this one, when given) is still on it.
    private async Task ClearConcealedAsync(Placed? only)
    {
        try
        {
            await LockedAsync(() =>
            {
                if (concealedCopy is { } copy && (only == null || copy == only) && Ours(copy)) Replace([], null);
                return true;
            }, CopyBudget, CancellationToken.None);
        }
        catch (Exception ex) when (ex is ClipboardBusyException or Win32Exception)
        {
            failed(new IOException("A concealed copy could not be cleared from the clipboard. Copy something else to replace it. " + ex.Message, ex));
        }
    }

    // Clear a concealed copy that is still on the clipboard, then close the clipboard window. The
    // work runs on the thread pool, so blocking the UI thread here cannot deadlock it.
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        if (!Task.Run(() => ClearConcealedAsync(null)).Wait(TimeSpan.FromSeconds(2)))
            failed(new TimeoutException("Clearing a concealed copy did not finish. Copy something else to replace it."));
        window.Dispose();
    }

    // Something this app put on the clipboard. Gone once anyone else empties the clipboard.
    private class Placed : IClipboardOwner
    {
        internal bool Gone { get; private set; }
        public virtual void Render(uint format) { }
        public virtual void RenderAll(nint window) { }
        public void Destroyed() => Gone = true;
    }

    // A paste offer: markers now, the content only when an app asks for it (review appendix C).
    private sealed class Offer(ClipboardData payload, bool concealed, uint targetProcess) : Placed, IPasteOffer
    {
        private readonly TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool armed;

        internal ClipboardData Payload => payload;
        public Task Delivered => delivered.Task;
        public void Arm() => armed = true;

        // WM_RENDERFORMAT: the requesting app has the clipboard open. Only a request from the
        // target's process (or from no window) after the keystroke counts as the paste.
        public override void Render(uint format)
        {
            foreach (var (offered, data) in payload.Formats)
            {
                if (offered != format) continue;
                NativeClipboard.Set(format, data);
                uint requester = NativeClipboard.Requester();
                if (armed && (requester == 0 || requester == targetProcess)) delivered.TrySetResult();
                return;
            }
        }

        // WM_RENDERALLFORMATS: the window closes while the offer is on the clipboard. A concealed
        // clip never outlives Draupnir; anything else stays pasteable.
        public override void RenderAll(nint window)
        {
            if (!NativeClipboard.TryOpen(window)) throw new ClipboardBusyException();
            try
            {
                if (NativeClipboard.Owner != window) return;
                if (concealed) NativeClipboard.Write([]);
                else foreach (var (format, data) in payload.Formats) NativeClipboard.Set(format, data);
            }
            finally
            {
                if (!NativeClipboard.Close()) throw new Win32Exception("Windows did not release the clipboard.");
            }
        }
    }
}
