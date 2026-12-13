namespace Draupnir;

// Compare under OpenClipboard for every destructive follow-up (restore or
// expiry). Either a new sequence or a different owner ends the transaction.
internal readonly record struct ClipboardStamp(uint Sequence, nint Owner)
{
    internal bool Matches(ClipboardStamp current) =>
        Sequence != 0 && Owner != 0 && this == current;
}
