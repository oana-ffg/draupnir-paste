using System;

namespace Draupnir;

// Why a paste did not happen. Nothing was typed into the target in any of these cases.
internal enum PasteRefusal
{
    // The current clipboard cannot be put back afterwards.
    Unrestorable,
    // Another app held the clipboard open.
    ClipboardBusy,
    // The target window lost the foreground, closed, or a modifier key was held.
    TargetChanged,
    // The target runs with higher privileges than Draupnir.
    Elevated,
    // Windows refused the synthetic Ctrl+V.
    InputBlocked,
    // There is no window to paste into.
    NoTarget,
    // An agent request reached its deadline.
    Expired,
    // A confirmed paste was cancelled after it replaced unrestorable content.
    Cancelled,
    // The clipboard changed after its snapshot was taken: a newer copy is never replaced.
    ClipboardChanged,
    // Another app asked for protected content before the keystroke.
    Intercepted,
    // Writing the offer to the clipboard failed.
    WriteFailed
}

// Agent failure codes of the desktop shell (docs/bridge.md, Desktop IPC), shared with macOS.
internal static class PasteCode
{
    internal const string Unrestorable = "unrestorable", TargetMismatch = "target_mismatch", ClipboardChanged = "clipboard_changed";
}

// A refused paste. Message is for the person and local diagnostics and may name another app's
// clipboard format; agents get Code and AgentMessage, which are fixed per reason. Cleanup says
// whether the clipboard was put back after something had been written (null: nothing was).
internal sealed class PasteRefusedException(PasteRefusal reason, string message, SettleResult? cleanup = null)
    : Exception(cleanup == SettleResult.Cleared ? message + " The clipboard is now empty." : message)
{
    internal PasteRefusal Reason { get; } = reason;
    internal SettleResult? Cleanup { get; } = cleanup;
    // The clipboard sequence number of an unrestorable snapshot, for a confirmation bound to it.
    internal uint Sequence { get; init; }

    // The same refusal after the clipboard was settled.
    internal PasteRefusedException After(SettleResult cleanup) => new(Reason, Message, cleanup) { Sequence = Sequence };

    // Whether the clipboard could not be put back after the refusal.
    internal bool CleanupFailed => Cleanup is SettleResult.Failed or SettleResult.Pending;

    internal string Code => Reason switch
    {
        PasteRefusal.Unrestorable => PasteCode.Unrestorable,
        PasteRefusal.ClipboardBusy => CoreCode.Busy,
        PasteRefusal.TargetChanged or PasteRefusal.NoTarget => PasteCode.TargetMismatch,
        PasteRefusal.Expired => CoreCode.Expired,
        PasteRefusal.ClipboardChanged => PasteCode.ClipboardChanged,
        PasteRefusal.WriteFailed => CoreCode.Error,
        _ => CoreCode.Refused
    };

    internal string AgentMessage => Reason switch
    {
        PasteRefusal.Unrestorable => "The clipboard holds something Draupnir cannot put back, so nothing was pasted.",
        PasteRefusal.ClipboardBusy => "Another app is holding the clipboard. Nothing was pasted.",
        PasteRefusal.TargetChanged or PasteRefusal.NoTarget => "The target window is no longer in front. Nothing was pasted.",
        PasteRefusal.Elevated => "The target window runs as administrator, so Draupnir cannot type into it. Nothing was pasted.",
        PasteRefusal.InputBlocked => "Windows blocked the paste keystroke. Nothing was pasted.",
        PasteRefusal.Expired => "The request deadline passed before the paste.",
        PasteRefusal.Cancelled => "The paste was cancelled.",
        PasteRefusal.ClipboardChanged => "The clipboard changed while the paste was prepared. Nothing was pasted.",
        PasteRefusal.Intercepted => "Another app read the clipboard before the paste, so nothing was pasted.",
        _ => "Draupnir could not write to the clipboard. Nothing was pasted."
    };
}
