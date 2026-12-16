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

    // Apply removals and changed classifications without inserting or resorting
    // captures under the user's pointer. F5 explicitly adopts the new ordering.
    internal void Reconcile(IEnumerable<ShelfItem> fresh)
    {
        var current = fresh.ToDictionary(item => item.Id);
        Reset(items.Where(item => current.ContainsKey(item.Id)).Select(item => current[item.Id]).ToList());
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

    // How many cards a fresh first page has before the current first card: new captures and
    // repeats moved to the top. A full page without the current first card counts as all new.
    internal int NewerCount(IReadOnlyList<ShelfItem> fresh)
    {
        if (items.Count == 0) return fresh.Count;
        int index = fresh.ToList().FindIndex(item => item.Id == items[0].Id);
        return index >= 0 ? index : fresh.Count;
    }
}
