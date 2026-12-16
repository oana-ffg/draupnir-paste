using System;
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

        // The pill counts clips above the current first card.
        Check(shelf.NewerCount([Item("g", 7), Item("f", 6), Item("e", 5)]) == 2, "new clips are counted");
        Check(shelf.NewerCount([Item("e", 5), Item("d", 4)]) == 0, "no new clips");
        Check(shelf.NewerCount([Item("x", 9), Item("y", 8)]) == 2, "a page without the first card counts as all new");
        shelf.Clear();
        Check(shelf.Items.Count == 0 && shelf.Before == null, "clearing");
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
