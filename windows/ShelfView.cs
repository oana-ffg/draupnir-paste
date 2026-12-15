using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Only the unrestorable-snapshot refusal can produce this choice. It authorizes
// one exact representation against the same snapshot and foreground identity.
internal sealed record UnrestorableChoice(string Id, string Mode, string Target, uint Pid, long Started,
    long Generation, uint Sequence, bool Concealed)
{
    internal uint? Consent(UnrestorableChoice? displayed) => this == displayed && Sequence != 0 ? Sequence : null;
}

// A pending search, a failed load and a hidden shelf are never actionable.
internal sealed class ShelfView
{
    private CancellationTokenSource pending = new();
    internal CancellationToken Token => pending.Token;
    internal int Revision { get; private set; }
    internal bool Ready { get; private set; }

    internal int Begin()
    {
        Ready = false;
        Revision++;
        var old = pending;
        pending = new();
        old.Cancel();
        old.Dispose();
        return Revision;
    }

    internal void Complete(int revision)
    {
        if (Revision == revision) Ready = true;
    }

    internal static bool HandlesDelete(bool editing, bool repeat) => !editing && !repeat;
    internal static bool HandlesUndo(bool focused, bool textUndo) => !focused || !textUndo;
}

// Track the raw cursor, including items hidden during Undo and commit. Fetch
// through the previous anchor so a refresh keeps deep selections in view.
internal sealed record ShelfPages(List<ShelfItem> Items, bool Exhausted, object? Before)
{
    internal static async Task<ShelfPages> ReadAsync(Func<object?, Task<List<ShelfItem>>> fetch,
        int depth, ShelfItem? anchor, CancellationToken token, bool paged = true)
    {
        var items = new List<ShelfItem>();
        var seen = new HashSet<string>();
        object? before = null;
        bool exhausted;
        do
        {
            token.ThrowIfCancellationRequested();
            var page = await fetch(before);
            token.ThrowIfCancellationRequested();
            int previous = items.Count;
            items.AddRange(page.Where(item => seen.Add(item.Id)));
            exhausted = !paged || page.Count < ShelfList.PageSize || previous == items.Count;
            before = Cursor(page);
        }
        while (!exhausted && (items.Count < depth || (anchor != null && !seen.Contains(anchor.Id) && items[^1].Created >= anchor.Created)));
        return new(items, exhausted, before);
    }

    internal static object? Cursor(IReadOnlyList<ShelfItem> raw) =>
        raw.Count == 0 ? null : new { created = raw[^1].Created, id = raw[^1].Id };
}
