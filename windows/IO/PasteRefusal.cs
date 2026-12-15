using System;

namespace Draupnir;

// Why a paste did not happen. Nothing was typed into the target in any of these cases.
internal enum PasteRefusal
{
    // The current clipboard holds formats that cannot be put back afterwards.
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
    Expired
}

// A refused paste. The message is safe to show to people and to agents; it never holds clip content.
internal sealed class PasteRefusedException(PasteRefusal reason, string message) : Exception(message)
{
    internal PasteRefusal Reason { get; } = reason;

    // The agent failure code for this refusal (docs/agent.md).
    internal string Code => Reason switch
    {
        PasteRefusal.ClipboardBusy => CoreCode.Busy,
        PasteRefusal.Expired => CoreCode.Expired,
        _ => CoreCode.Refused
    };
}
