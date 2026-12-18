using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Draupnir;

// In tab order. Board labels can have the same names as built-in tabs.
internal enum Pane { All, Pinned, Board, Staged, Private, Vault, Archive, Activity }

// Drawer-local mouse capture only. No OLE data object or card bitmap.
internal sealed record LabelDrag(string Id)
{
    internal object? Request(ShelfItem item, Pane target, string? label)
    {
        if (item.Id != Id || target != Pane.Board || string.IsNullOrEmpty(label) || item.Row.Text("label") == label)
            return null;
        return item.Edit(item.Row.Flag("pinned"), label);
    }
}

internal sealed record ShelfItem(string Id, long Created, JsonElement Row)
{
    internal bool CanEdit(Pane pane) => pane is (Pane.All or Pane.Pinned or Pane.Board or Pane.Staged) &&
        Id.Length > 0 && !Row.Flag("private");

    internal object Edit(bool pinned, string label) => new { op = "edit", id = Id, pinned, label };

    // Stable across insertions and outcome updates. Identical audit requests
    // have no distinct server ID, so use their occurrence within that group.
    internal static IEnumerable<ShelfItem> Activity(IEnumerable<JsonElement> rows, bool slots)
    {
        var seen = new Dictionary<string, int>();
        foreach (var row in rows)
        {
            long created = row.Number("created");
            string identity = slots ? "slot:" + JsonSerializer.Serialize(new { agent = row.Text("agent"), name = row.Text("name") })
                : "audit:" + JsonSerializer.Serialize(new { created, op = row.Text("op"), agent = row.Text("agent"),
                    purpose = row.Text("purpose"), item = row.Text("item") });
            int index = seen[identity] = seen.GetValueOrDefault(identity) + 1;
            yield return new(identity + ":" + index, created, row);
        }
    }

    internal static ShelfItem From(JsonElement row) => new(row.Text("id"), row.Number("created"), row);
}

// The cards on the shelf, in core order, with the selection tracked by clip ID so a reload or
// an appended page never moves it. Ctrl+1–9 resolve to the IDs on the first nine cards.
internal sealed class ShelfList
{
    internal const int PageSize = 40;
    private readonly List<ShelfItem> items = [];

    internal IReadOnlyList<ShelfItem> Items => items;
    internal string? SelectedId { get; private set; }
    internal int SelectedIndex => SelectedId == null ? -1 : items.FindIndex(item => item.Id == SelectedId);

    // Replace the cards. The selected clip stays selected; if it is gone, the card now at its
    // position is selected instead.
    internal void Reset(IEnumerable<ShelfItem> page)
    {
        int previous = SelectedIndex;
        items.Clear();
        Append(page);
        if (SelectedId != null && SelectedIndex < 0)
            SelectedId = items.Count == 0 ? null : items[Math.Clamp(previous, 0, items.Count - 1)].Id;
    }

    // Add a following page, skipping clips already shown (keyset paging restarts a page when
    // its anchor was deleted). Returns the cards actually added.
    internal IReadOnlyList<ShelfItem> Append(IEnumerable<ShelfItem> page)
    {
        var known = items.Select(item => item.Id).ToHashSet();
        var added = page.Where(item => known.Add(item.Id)).ToList();
        items.AddRange(added);
        SelectedId ??= items.FirstOrDefault()?.Id;
        return added;
    }

    // The cards a refresh shows, leaving this list as it is so its cards stay live until the caller
    // renders the result. `fresh` is the history from the top, read as deep as the shelf is loaded
    // and no deeper; `reach` is the creation time of the oldest clip that read covered, or null when
    // it reached the end. Captures are never inserted or resorted under the user's pointer: cards
    // keep their order, changed classifications apply, and cards the read covered but no longer
    // lists go. A card it did not reach may still exist further down, so it stays as it is. F5
    // explicitly adopts the new ordering. While a loading card is shown before card `loadingAt`,
    // only the cards before it are kept that way, so Ctrl+1–9 still paste the clips shown there.
    // After it, where clips are still arriving, come the fresh cards below the lowest kept card in
    // the fresh list, or all of them when it holds none (as on an empty shelf). Fresh cards above
    // or between kept cards wait for F5, even when a repeated copy moved a kept card to the top. A refresh never shows more cards than were loaded (at
    // least a page); Cut says it left some out, so scrolling loads them.
    internal (IReadOnlyList<ShelfItem> Items, bool Cut) Refreshed(IReadOnlyList<ShelfItem> fresh, long? reach, int? loadingAt)
    {
        var current = fresh.Select((item, index) => (item, index)).ToDictionary(pair => pair.item.Id);
        bool Gone(ShelfItem item) => !current.ContainsKey(item.Id) && (reach is not long oldest || item.Created > oldest);
        ShelfItem Updated(ShelfItem item) => current.TryGetValue(item.Id, out var found) ? found.item : item;
        var kept = items.Take(loadingAt ?? items.Count).Where(item => !Gone(item)).Select(Updated).ToList();
        if (items.Count != 0 && loadingAt == null) return (kept, false);
        int anchor = kept.Select(item => current.TryGetValue(item.Id, out var found) ? found.index : -1).DefaultIfEmpty(-1).Max();
        var shown = kept.Select(item => item.Id).ToHashSet();
        var next = kept.Concat(fresh.Skip(anchor + 1).Where(item => !shown.Contains(item.Id))).ToList();
        int limit = Math.Max(items.Count, PageSize);
        return next.Count > limit ? (next[..limit], true) : (next, false);
    }

    // Where the "Loading older items…" card goes among these cards: before the first clip created
    // at or before `until`, as older clips may still arrive around it, or first while nothing of the
    // gap has arrived. Null while no loaded card qualifies and more pages exist: it appears with them.
    internal static int? LoadingIndex(IReadOnlyList<ShelfItem> items, SyncLoading loading, bool exhausted)
    {
        if (loading.Until is not long until) return 0;
        for (int i = 0; i < items.Count; i++)
            if (items[i].Created <= until) return i;
        return exhausted ? items.Count : null;
    }

    // Take a card away; the selection moves as it does when a reload no longer has the clip.
    internal void Remove(string id) => Reset(items.Where(item => item.Id != id).ToList());

    internal void Clear()
    {
        items.Clear();
        SelectedId = null;
    }

    internal void Select(int index)
    {
        if (items.Count > 0) SelectedId = items[Math.Clamp(index, 0, items.Count - 1)].Id;
    }

    internal ShelfItem? Selected => SelectedIndex is int index and >= 0 ? items[index] : null;

    // The clip whose card shows Ctrl+number.
    internal ShelfItem? Shortcut(int number) => number is >= 1 and <= 9 && number <= items.Count ? items[number - 1] : null;

    // The keyset anchor for the next page.
    internal object? Before => items.Count == 0 ? null : new { created = items[^1].Created, id = items[^1].Id };

    // The "N new" button's text, or null to hide it.
    internal static string? NewerLabel(int count) =>
        count <= 0 ? null : count >= PageSize ? $"↑ {count}+ new  ·  F5" : $"↑ {count} new  ·  F5";

    // How many clips a fresh first page holds above the first shown card: new captures and repeats
    // moved to the top. Cards above it in the fresh page are never ones a refresh spliced in, as
    // those follow it. Without the first shown card (the read did not reach it), "above" means
    // created after it, and clips already shown, such as those spliced in after the loading card,
    // do not count.
    internal static int NewerCount(IReadOnlyList<ShelfItem> shown, IReadOnlyList<ShelfItem> fresh)
    {
        if (shown.Count == 0) return fresh.Count;
        int first = fresh.ToList().FindIndex(item => item.Id == shown[0].Id);
        if (first >= 0) return first;
        var displayed = shown.Select(item => item.Id).ToHashSet();
        return fresh.Count(item => item.Created > shown[0].Created && !displayed.Contains(item.Id));
    }
}
