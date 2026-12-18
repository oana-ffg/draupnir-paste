using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class ShelfTests
{
    private static ShelfItem Item(string id, long created) =>
        ShelfItem.From(JsonSerializer.SerializeToElement(new { id, created, kind = "text", text = "synthetic " + id }));

    internal static void Run()
    {
        Shelf();
        Loading();
        Placement();
        Shortcuts();
        Headers();
    }

    private static void Shelf()
    {
        var shelf = new ShelfList();
        shelf.Reset([Item("c", 3), Item("b", 2), Item("a", 1)]);
        Check(shelf.SelectedId == "c", "the first card starts selected");
        shelf.Select(1);
        Check(shelf.Selected?.Id == "b" && shelf.Shortcut(2)?.Id == "b" && shelf.Shortcut(10) == null, "selection and Ctrl+number by card");

        // New clips above the selection do not move it.
        shelf.Reset([Item("e", 5), Item("d", 4), Item("c", 3), Item("b", 2), Item("a", 1)]);
        Check(shelf.SelectedId == "b" && shelf.SelectedIndex == 3, "the selection follows its clip");
        // A deleted selection moves to the card now at its position.
        shelf.Reset([Item("e", 5), Item("d", 4), Item("c", 3), Item("a", 1)]);
        Check(shelf.SelectedId == "a", "a deleted selection falls to its neighbour");
        shelf.Reset([]);
        Check(shelf.SelectedId == null && shelf.Selected == null, "an empty shelf has no selection");

        // Paging appends, skipping clips already shown.
        shelf.Reset([Item("e", 5), Item("d", 4)]);
        var added = shelf.Append([Item("d", 4), Item("c", 3)]);
        Check(added.Select(item => item.Id).SequenceEqual(["c"]) && shelf.Items.Count == 3, "duplicates are dropped");
        Check(JsonSerializer.Serialize(shelf.Before) == """{"created":3,"id":"c"}""", "the keyset anchor is the last card");

        // The pill counts clips above the first shown card.
        Check(ShelfList.NewerCount(shelf.Items, [Item("g", 7), Item("f", 6), Item("e", 5)]) == 2, "new clips are counted");
        Check(ShelfList.NewerCount(shelf.Items, [Item("e", 5), Item("d", 4)]) == 0, "no new clips");
        Check(ShelfList.NewerCount(shelf.Items, [Item("x", 9), Item("y", 8)]) == 2, "a page without the first card counts what is newer");
        Check(ShelfList.NewerCount(shelf.Items, [Item("x", 9), Item("d", 4), Item("y", 1)]) == 1, "older clips missing from the shelf are not new");
        Check(ShelfList.NewerCount(shelf.Items, [Item("c", 6), Item("e", 5), Item("d", 4)]) == 1, "a shown clip copied again counts as new at the top");
        Check(ShelfList.NewerCount([], [Item("x", 9)]) == 1, "on an empty shelf every clip is new");
        shelf.Clear();
        Check(shelf.Items.Count == 0 && shelf.Before == null, "clearing");
    }

    private static void Loading()
    {
        ShelfItem[] cards = [Item("e", 500), Item("d", 400), Item("c", 300), Item("b", 200)];
        var everything = new SyncLoading(null);
        Check(ShelfList.LoadingIndex(cards, everything, exhausted: false) == 0 && ShelfList.LoadingIndex([], everything, exhausted: false) == 0,
            "before the first card while nothing has arrived");
        Check(ShelfList.LoadingIndex(cards, new(300), exhausted: false) == 2, "before the first card created at until");
        Check(ShelfList.LoadingIndex(cards, new(350), exhausted: false) == 2, "before the first card created before until");
        Check(ShelfList.LoadingIndex(cards, new(1000), exhausted: false) == 0, "first when every card may have neighbours still arriving");
        Check(ShelfList.LoadingIndex(cards, new(100), exhausted: false) == null, "not yet while more pages may hold an older card");
        Check(ShelfList.LoadingIndex(cards, new(100), exhausted: true) == 4, "after the last card once no page is left");
        Check(ShelfList.LoadingIndex([], new(100), exhausted: true) == 0, "alone on an empty shelf");

        // A refresh keeps the cards before the loading card in place and fills in after it.
        // Without `reach` the fresh list read to the end, so it covers every card.
        var shelf = new ShelfList();
        shelf.Reset(cards);
        shelf.Select(1);
        static string[] Ids(IEnumerable<ShelfItem> items) => items.Select(item => item.Id).ToArray();
        string[] Refresh(ShelfList list, IReadOnlyList<ShelfItem> fresh, int? loadingAt, long? reach = null) =>
            Ids(list.Refreshed(fresh, reach, loadingAt).Items);
        ShelfItem[] arrived = [Item("e", 500), Item("d", 400), Item("c2", 350), Item("c", 300), Item("b2", 250), Item("b", 200)];
        Check(Refresh(shelf, arrived, 2).SequenceEqual(["e", "d", "c2", "c", "b2", "b"]), "arrivals after the loading card fill in");
        var edited = cards[1] with { Row = JsonSerializer.SerializeToElement(new { id = "d", label = "Work" }) };
        var spliced = shelf.Refreshed([Item("e", 500), edited, Item("c", 300), Item("b", 200)], null, loadingAt: 2).Items;
        Check(ReferenceEquals(spliced[1], edited) && spliced.Count == 4, "changed cards before the loading card update in place");
        // New captures above, and late clips between, the kept cards wait for F5; arrivals after the card still fill in.
        ShelfItem[] newer = [Item("f", 600), Item("e", 500), Item("e2", 450), Item("d", 400), Item("c2", 350), Item("c", 300), Item("b", 200)];
        var withNewer = shelf.Refreshed(newer, null, loadingAt: 2).Items;
        Check(Ids(withNewer).SequenceEqual(["e", "d", "c2", "c", "b"]), "top and in-between arrivals are not inserted before the card");
        Check(ShelfList.NewerCount(withNewer, newer) == 1 && ShelfList.NewerLabel(1) == "↑ 1 new  ·  F5", "a new top clip still counts as new");
        // A kept card that is gone: the nearest earlier kept card still there anchors the rest.
        ShelfItem[] removed = [Item("e", 500), Item("c2", 350), Item("c", 300), Item("b", 200)];
        Check(Refresh(shelf, removed, 2).SequenceEqual(["e", "c2", "c", "b"]), "a removed kept card leaves the cards after the nearest kept one");
        Check(Refresh(shelf, [Item("c2", 350), Item("c", 300)], 2).SequenceEqual(["c2", "c"]), "with no kept card left the fresh cards show");
        ShelfItem[] reordered = [Item("d", 400), Item("e", 500), Item("c", 300), Item("b", 200)];
        Check(Refresh(shelf, reordered, 2).SequenceEqual(["e", "d", "c", "b"]), "kept cards keep their order and appear once");
        // A kept card copied again moves to the top of the fresh list: the clip that arrived above
        // the lowest kept card waits for F5 with it instead of filling in after the loading card.
        ShelfItem[] repeated = [Item("d", 700), Item("f", 600), Item("e", 500), Item("c", 300), Item("b", 200)];
        var afterRepeat = shelf.Refreshed(repeated, null, loadingAt: 2).Items;
        Check(Ids(afterRepeat).SequenceEqual(["e", "d", "c", "b"]), "arrivals above the lowest kept card wait for F5");
        Check(ShelfList.NewerCount(afterRepeat, repeated) == 2, "the repeat and the waiting arrival count as new");
        Check(Refresh(shelf, newer, 0).SequenceEqual(Ids(newer)), "a loading card before the first card takes the whole fresh list");
        Check(Refresh(shelf, arrived, null).SequenceEqual(["e", "d", "c", "b"]), "without a loading card nothing fills in");
        Check(shelf.SelectedId == "d" && shelf.Items.Count == 4, "refreshing leaves the shown cards until they are rendered");
        Check(Refresh(new ShelfList(), arrived, null).SequenceEqual(Ids(arrived)), "an empty shelf takes the fresh cards");

        // A read that stopped above some cards cannot tell whether they still exist: they stay.
        Check(Refresh(shelf, [Item("f", 600), Item("e", 500)], null, reach: 500).SequenceEqual(["e", "d", "c", "b"]), "cards below the read stay");
        Check(Refresh(shelf, [Item("f", 600), Item("d", 400)], null, reach: 400).SequenceEqual(["d", "c", "b"]), "a card the read covered and lost goes");
        // When the fresh list holds none of the kept cards, everything it lists goes below them.
        ShelfItem[] page = [.. Enumerable.Range(0, ShelfList.PageSize).Select(i => Item("n" + i, 10_000 - i))];
        var below = shelf.Refreshed(page, reach: page[^1].Created, loadingAt: 4);
        Check(below.Cut && Ids(below.Items).SequenceEqual(Ids([.. cards, .. page.Take(ShelfList.PageSize - 4)])),
            "fresh cards go below kept cards none of which they hold, up to a page");
        Check(ShelfList.NewerCount(below.Items, page) == 4, "only the arrivals the splice left out count as new");

        // Thousands of arrivals never grow the shelf past what was loaded: each refresh reads only
        // as deep as the shelf, and further cards wait for scrolling.
        ShelfItem[] old = [.. Enumerable.Range(0, 10).Select(i => Item("old" + i, 100 - i))];
        ShelfItem[] synced = [.. Enumerable.Range(0, 5000).Select(i => Item("new" + i, 1_000_000 - i))];
        // The loading card starts after the old cards (every card kept) or before them (none kept).
        foreach (long until in new long[] { 50, 500_000 })
        {
            var bounded = new ShelfList();
            bounded.Reset(old);
            bool complete = true;
            for (int arrivedCount = 0; arrivedCount <= synced.Length; arrivedCount += 250)
            {
                // The history newest first, read in pages until it is as deep as the shelf.
                var history = synced.Take(arrivedCount).Concat(old).ToList();
                int pages = Math.Max(1, (bounded.Items.Count + ShelfList.PageSize - 1) / ShelfList.PageSize);
                var read = history.Take(pages * ShelfList.PageSize).ToList();
                bool readAll = read.Count == history.Count;
                var at = ShelfList.LoadingIndex(bounded.Items, new(until), complete);
                var (next, cut) = bounded.Refreshed(read, readAll ? null : read[^1].Created, at);
                bounded.Reset(next);
                complete = readAll && !cut;
                Check(bounded.Items.Count <= ShelfList.PageSize, $"the shelf stays bounded after {arrivedCount} arrivals: {bounded.Items.Count} cards");
            }
            Check(bounded.Items.Count == ShelfList.PageSize, "and is filled up to what was loaded");
        }
        Check(ShelfList.NewerLabel(0) == null && ShelfList.NewerLabel(ShelfList.PageSize) == "↑ 40+ new  ·  F5", "the new button hides at zero");
    }

    private static void Placement()
    {
        // The owner's setup: one 4K monitor at 150 % with a 48 px taskbar.
        var fourK = DrawerPlacement.Bounds(new PixelRect(0, 0, 3840, 2112), 1.5);
        Check(fourK == new PixelRect(930, 1605, 2910, 2091), $"4K at 150 %: {fourK}");
        // A small monitor limits the width to 94 % of the work area.
        var small = DrawerPlacement.Bounds(new PixelRect(0, 0, 1366, 728), 1.0);
        Check(small.Width == 1284 && small.Left == 41 && small.Bottom == 714, $"1366 px wide: {small}");
        // A monitor left of the primary has negative coordinates.
        var left = DrawerPlacement.Bounds(new PixelRect(-1920, 0, 0, 1040), 1.0);
        Check(left.Left == -1620 && left.Right == -300, $"secondary monitor: {left}");
        Check(Math.Abs(DrawerPlacement.Width(new PixelRect(0, 0, 2560, 1400), 2.0) - 1203.2) < 0.01, "high DPI width in DIP");
    }

    private static void Shortcuts()
    {
        Check(Shortcut.Parse("Alt+Win+V") == (0x4009, 0x56), "the default shortcut");
        Check(Shortcut.Parse("ctrl + shift + f11") == (0x4006, 0x7A), "function keys and spacing");
        Check(Shortcut.Parse("Ctrl+A") == (0x4002, 0x41), "letters");
        Check(Shortcut.Parse("Alt+1") == (0x4001, 0x31), "digits");
        foreach (var invalid in new[] { "V", "Shift+V", "Shift+F5", "Alt+F12", "Alt+F0", "Hyper+V", "Alt+", "", "Alt+VV", "Alt+Shift" })
            Throws<FormatException>(() => Shortcut.Parse(invalid), $"'{invalid}' is refused");

        // Presets and recorded shortcuts share one spelling, so Settings can tell which is current.
        Check(Shortcut.Presets.All(preset => Shortcut.Normalize(preset) == preset), "presets are canonical");
        Check(Shortcut.Normalize("win + alt + v") == "Alt+Win+V" && Shortcut.Normalize("shift+ctrl+f9") == "Ctrl+Shift+F9", "canonical order");
        // The recorder hands over ModifierKeys flags (Alt 1, Control 2, Shift 4, Windows 8) and a virtual key.
        Check(Shortcut.Name(1 | 8, 0x56) == "Alt+Win+V" && Shortcut.Name(2 | 4, 0x7A) == "Ctrl+Shift+F11" && Shortcut.Name(2, 0x30) == "Ctrl+0",
            "recorded key presses");
        foreach (var (modifiers, key) in new[] { (4, 0x56), (0, 0x56), (2, 0x7B), (2, 0x20), (2, 0x60), (16, 0x56) })
            Throws<FormatException>(() => Shortcut.Name(modifiers, key), $"recorded {modifiers}+0x{key:X} is refused");
    }

    private static void Headers()
    {
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        Check(ImageHeader.Size(png) == (1, 1), "PNG size");
        byte[] large = [.. png];
        large[18] = 0x10; // 1×1 → 4097×1
        large[19] = 0x01;
        Check(ImageHeader.Size(large) == (4097, 1), "PNG size from IHDR");
        // SOI, an APP0 segment, then SOF0 with height 300 and width 500.
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x04, 0x00, 0x00, 0xFF, 0xC0, 0x00, 0x11, 0x08, 0x01, 0x2C, 0x01, 0xF4, 0x03, 0, 0, 0, 0];
        Check(ImageHeader.Size(jpeg) == (500, 300), "JPEG size from the frame header");
        Check(ImageHeader.Size(jpeg[..10]) == null, "a truncated JPEG has no size");
        Check(ImageHeader.Size("GIF89a\x01\x00\x01\x00"u8) == null, "other formats have no size");
        png[16] = 0x80; // negative width
        Check(ImageHeader.Size(png) == null, "a negative PNG size is rejected");
    }
}
