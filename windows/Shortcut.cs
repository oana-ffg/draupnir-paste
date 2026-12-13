using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;

namespace Draupnir;

internal sealed class Shortcut(nint window) : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, int modifiers, int key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);
    private int current;

    internal static (int Modifiers, int Key) Parse(string shortcut)
    {
        var parts = shortcut.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        int mods = parts.SkipLast(1).Aggregate(0, (mask, part) => mask | (part switch
        {
            "ALT" => 1, "CTRL" => 2, "SHIFT" => 4, "WIN" => 8,
            _ => throw new FormatException("Use Alt, Ctrl, Shift or Win.")
        }));
        if (mods == 0 || !Enum.TryParse<Key>(parts[^1], true, out var key) ||
            !Enum.IsDefined(key) || key is not (>= Key.A and <= Key.Z or >= Key.F1 and <= Key.F11))
            throw new FormatException("Choose a modifier and A–Z or F1–F11.");
        return (mods | 0x4000, KeyInterop.VirtualKeyFromKey(key));
    }

    public void Register(string shortcut)
    {
        var (mods, key) = Parse(shortcut);
        int next = current == 1 ? 2 : 1;
        if (!RegisterHotKey(window, next, mods, key)) throw new Win32Exception(Marshal.GetLastWin32Error());
        Dispose();
        current = next;
    }

    public void Dispose()
    {
        if (current != 0 && !UnregisterHotKey(window, current)) App.Report("Could not release previous shortcut.");
        current = 0;
    }
}
