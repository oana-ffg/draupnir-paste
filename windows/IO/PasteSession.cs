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

// The clipboard as it was before a paste. Unrestorable says why it cannot be put back.
internal sealed record ClipboardSnapshot(ClipboardData Data, string? Unrestorable)
{
    internal static ClipboardSnapshot Empty() => new(new([]), null);
}

// What to leave on the clipboard after a paste.
internal enum Settlement
{
    // Put the snapshot back.
    Restore,
    // The snapshot could not be taken and the person chose to paste anyway: leave the clip as an ordinary copy.
    Keep,
    // Concealed content over an unrestorable clipboard: leave the clipboard empty.
    Clear
}

internal enum SettleResult { Done, Superseded, Failed }

// Something that went wrong around a paste that the person must know about.
internal enum PasteProblem
{
    // The previous clipboard could not be put back.
    RestoreFailed,
    // Ctrl or V may still be held down.
    KeysStuck
}

// The pasted content, offered with delayed rendering. Delivered completes at the first request
// for it after Arm, from the target process (or from an unknown window).
internal interface IPasteOffer
{
    void Arm();
    Task Delivered { get; }
}

// The clipboard operations a paste needs; the real one is DesktopIO on its clipboard thread.
internal interface IClipboardHost
{
    // Throws PasteRefusedException(ClipboardBusy) when another app keeps the clipboard open.
    Task<IPasteOffer> OfferAsync(ClipboardData payload, bool concealed, uint targetProcess, CancellationToken token);
    // Replace the offer if it is still on the clipboard, retrying for at most budget.
    Task<SettleResult> SettleAsync(IPasteOffer offer, ClipboardSnapshot prior, Settlement settlement, TimeSpan budget);
    // Wait, at most for timeout, until no app holds the clipboard open.
    Task WaitClosedAsync(TimeSpan timeout);
}

internal interface IPasteTarget
{
    uint ProcessId { get; }
    bool Elevated();
    void PrepareInput();
    // Bring the target forward (or only confirm it is foreground) and wait for modifier keys to be released.
    Task FocusAsync(bool activate, CancellationToken token);
    // Throws PasteRefusedException when the target changed, is elevated, or a modifier key is held.
    void Verify();
    // Type Ctrl+V. Throws PasteRefusedException(InputBlocked) when Windows refused the keystroke
    // before V went down. False: the keystroke went out but a key could not be released.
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
internal sealed class PasteSession(IClipboardHost clipboard, PasteTimings timings, Action<PasteProblem> problem)
{
    internal async Task<PasteOutcome> RunAsync(ClipboardSnapshot prior, ClipboardData payload, bool concealed,
        IPasteTarget target, bool activate, CancellationToken token)
    {
        var settlement = prior.Unrestorable == null ? Settlement.Restore : concealed ? Settlement.Clear : Settlement.Keep;
        if (target.Elevated()) throw new PasteRefusedException(PasteRefusal.Elevated, "The target runs as administrator.");
        await target.FocusAsync(activate, token);
        target.PrepareInput();
        var offer = await clipboard.OfferAsync(payload, concealed, target.ProcessId, token);
        try
        {
            token.ThrowIfCancellationRequested();
            target.Verify();
            offer.Arm();
            if (!target.SendPaste()) problem(PasteProblem.KeysStuck);
        }
        catch (Exception ex) when (ex is PasteRefusedException or OperationCanceledException)
        {
            // Nothing was typed: put the clipboard back, then refuse.
            if (await clipboard.SettleAsync(offer, prior, settlement, timings.Restore) == SettleResult.Failed) problem(PasteProblem.RestoreFailed);
            throw;
        }
        // From here on the paste may have happened, so nothing cancels the restore.
        bool delivered = await Task.WhenAny(offer.Delivered, Task.Delay(timings.Delivery)) == offer.Delivered;
        if (delivered) await Task.Delay(timings.Settle);
        await clipboard.WaitClosedAsync(timings.Closed);
        var result = await clipboard.SettleAsync(offer, prior, settlement, timings.Restore);
        if (result == SettleResult.Failed) problem(PasteProblem.RestoreFailed);
        return new(result switch
        {
            SettleResult.Done => "restored",
            SettleResult.Superseded => "superseded",
            _ => "restore_failed"
        }, delivered);
    }
}
