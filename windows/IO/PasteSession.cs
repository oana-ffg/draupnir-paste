using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Clipboard formats and their bytes, in clipboard order.
internal sealed class ClipboardData(List<(uint Format, byte[] Data)> formats)
{
    internal List<(uint Format, byte[] Data)> Formats { get; } = formats;

    internal void Wipe()
    {
        foreach (var (_, data) in Formats) CryptographicOperations.ZeroMemory(data);
        Formats.Clear();
    }
}

// The clipboard as it was before a paste. Unrestorable says why it cannot be put back. Sequence is
// the clipboard's sequence number when it was read; ConcealedUntil is set when it was Draupnir's
// own concealed copy, which keeps its expiry when it is put back.
internal sealed record ClipboardSnapshot(ClipboardData Data, string? Unrestorable, uint Sequence, nint OwnerWindow, DateTimeOffset? ConcealedUntil = null);

// What to leave on the clipboard after a paste.
internal enum Settlement
{
    // Put the snapshot back.
    Restore,
    // The snapshot could not be taken and the person chose to paste anyway: leave the clip as an ordinary copy.
    Keep,
    // Sensitive content over an unrestorable clipboard: leave the clipboard empty.
    Clear
}

internal enum SettleResult
{
    // The clipboard was restored or the confirmed clip was kept.
    Done,
    // Draupnir successfully removed the offer over an unrestorable clipboard.
    Cleared,
    // Someone else replaced the offer; it was left alone.
    Superseded,
    // The settlement could not be written; a sensitive offer was cleared instead.
    Failed,
    // Another app holds the clipboard; Draupnir keeps retrying and shows a problem meanwhile.
    Pending
}

internal interface IPasteTarget
{
    // A target that runs with higher privileges than Draupnir cannot receive its keystrokes.
    bool Elevated();
    // activate: bring the target forward and wait until it is in front. Otherwise it must already
    // be in front. Either way, wait until no modifier key is held. Throws PasteRefusedException.
    Task FocusAsync(bool activate, CancellationToken token);
    // Work out the keystroke now, so nothing slow runs between the last check and sending it.
    void PrepareInput();
    // Throws PasteRefusedException(TargetChanged) unless the target is still in front, in the same
    // process, and no relevant key is held.
    void Verify();
    // Type the prepared Ctrl+V. Throws PasteRefusedException(InputBlocked) when Windows refused the
    // keystroke before V went down. False: the keystroke went out but a key could not be released.
    bool SendPaste();
}

internal sealed record PasteOutcome(string Status, bool Delivered)
{
    internal string Delivery => Delivered ? "delivered" : "not_requested";
}

// Waits of a paste (SHELLS §1). The delivery signal replaces any fixed sleep.
internal sealed record PasteTimings(TimeSpan Delivery, TimeSpan Settle, TimeSpan Closed, TimeSpan Restore)
{
    internal static readonly PasteTimings Default = new(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(150),
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));

    // Shorter waits, so an agent gets its reply before its deadline. Restoring keeps at least a
    // quarter of a second.
    internal PasteTimings Within(TimeSpan left)
    {
        var budget = left - TimeSpan.FromMilliseconds(300);
        var delivery = Clamp(budget - TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(250), Delivery);
        var closed = Clamp(budget - delivery - Settle - TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(100), Closed);
        var restore = Clamp(budget - delivery - Settle - closed, TimeSpan.FromMilliseconds(250), Restore);
        return new(delivery, Settle, closed, restore);
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;
}

// One guarded paste: offer the content, type Ctrl+V into the target, wait for the target to ask
// for the content, then put the previous clipboard back if the offer is still there.
//
// The offer is written only if the clipboard is still the snapshot, under the same opening. Right
// before the keystroke the offer is armed on the clipboard thread and the target, the offer, the
// cancellation and the deadline are all checked again. What remains is the moment between that
// last check and SendInput, which Windows offers no way to close: a window switch or a copy in that
// moment still meets the keystroke.
// keysStuck: Ctrl or V may still be held down after the keystroke.
internal sealed class PasteSession(ClipboardHost clipboard, PasteTimings timings, TimeProvider time, Action keysStuck)
{
    // Takes ownership of prior and payload: they are wiped when the paste ends, or once its
    // clipboard cleanup finishes.
    internal async Task<PasteOutcome> RunAsync(ClipboardSnapshot prior, ClipboardData payload, bool sensitive,
        IPasteTarget target, bool activate, DateTimeOffset deadline, CancellationToken token)
    {
        var settlement = prior.Unrestorable == null ? Settlement.Restore : sensitive ? Settlement.Clear : Settlement.Keep;
        var offer = clipboard.Prepare(prior, payload, sensitive);
        try
        {
            token.ThrowIfCancellationRequested();
            if (target.Elevated())
                throw new PasteRefusedException(PasteRefusal.Elevated, "The target window runs as administrator.");
            target.PrepareInput();
            await target.FocusAsync(activate, token);
            await clipboard.PublishAsync(offer, deadline, token);
            bool sent = false, delivered = false;
            SettleResult cleanup = SettleResult.Failed;
            try
            {
                try
                {
                    target.Verify();
                    if (!await clipboard.ArmAsync(offer, token))
                        throw offer.ReadEarly
                            ? new PasteRefusedException(PasteRefusal.Intercepted, "Another app requested the clipboard before the paste.")
                            : Changed(offer);
                    Ready(offer, target, deadline, token);
                    bool released = target.SendPaste();
                    sent = true;
                    if (!released) keysStuck();
                    // After V-down cancellation must not interrupt settlement.
                    delivered = await offer.WaitForDeliveryAsync(timings.Delivery);
                    if (delivered) await Task.Delay(timings.Settle);
                    await clipboard.WaitClosedAsync(timings.Closed);
                }
                catch (OperationCanceledException) when (!sent && deadline != DateTimeOffset.MaxValue)
                {
                    // Classify before cleanup, which can run past a still-valid deadline.
                    throw time.GetUtcNow() >= deadline
                        ? new PasteRefusedException(PasteRefusal.Expired, "The request deadline passed before the paste.")
                        : new PasteRefusedException(PasteRefusal.Cancelled, "The paste was cancelled.");
                }
                finally
                {
                    // Consent to paste and keep a clip does not authorize Copy if input fails.
                    if (!sent && settlement == Settlement.Keep) settlement = Settlement.Clear;
                    cleanup = await clipboard.SettleAsync(offer, settlement, timings.Restore);
                }
            }
            catch (PasteRefusedException ex) when (!sent) { throw ex.After(cleanup); }
            catch (ClipboardStoppedException ex) when (!sent)
            {
                // Publication succeeded, but the window stopped before it could arm the offer.
                throw new PasteRefusedException(PasteRefusal.Cancelled, ex.Message, cleanup);
            }
            catch (OperationCanceledException) when (!sent && cleanup == SettleResult.Cleared)
            {
                throw new PasteRefusedException(PasteRefusal.Cancelled, "The paste was cancelled.", cleanup);
            }
            catch (OperationCanceledException) when (!sent && cleanup is SettleResult.Failed or SettleResult.Pending)
            {
                throw new PasteRefusedException(PasteRefusal.Cancelled, "The paste was cancelled and the clipboard could not be restored.", cleanup);
            }
            return new(cleanup switch
            {
                SettleResult.Done when settlement == Settlement.Keep => "kept",
                SettleResult.Cleared => "cleared",
                SettleResult.Done => "restored",
                SettleResult.Superseded => "superseded",
                _ => "restore_failed"
            }, delivered);
        }
        finally { offer.Release(); }
    }

    // Everything together, immediately before the keystroke.
    private void Ready(ClipboardHost.Offer offer, IPasteTarget target, DateTimeOffset deadline, CancellationToken token)
    {
        target.Verify();
        token.ThrowIfCancellationRequested();
        if (time.GetUtcNow() >= deadline) throw new PasteRefusedException(PasteRefusal.Expired, "The request deadline passed before the paste.");
        if (!clipboard.Current(offer)) throw Changed(offer);
    }

    private static PasteRefusedException Changed(ClipboardHost.Offer offer) => offer.Revoked
        ? new(PasteRefusal.Cancelled, "The paste was cancelled.")
        : new(PasteRefusal.ClipboardChanged, "The clipboard changed while the paste was prepared. Nothing was pasted.");
}
