using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Draupnir;

// The global shelf hotkey, registered on the shelf window (WM_HOTKEY arrives there).
internal sealed class Shortcut(nint window)
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, int modifiers, int key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);
    private int current;

    // "Alt+Win+V" → (MOD_ALT | MOD_WIN | MOD_NOREPEAT, VK_V). Keys are A–Z and F1–F11; F12 is
    // reserved for debuggers.
    internal static (int Modifiers, int Key) Parse(string shortcut)
    {
        var parts = shortcut.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        int modifiers = 0;
        foreach (var part in parts[..^1])
            modifiers |= part switch
            {
                "ALT" => 1, "CTRL" => 2, "SHIFT" => 4, "WIN" => 8,
                _ => throw new FormatException("Use Alt, Ctrl, Shift or Win.")
            };
        int key = parts[^1] switch
        {
            [var letter] when letter is >= 'A' and <= 'Z' => letter,
            ['F', .. var number] when int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int f) && f is >= 1 and <= 11 => 0x6F + f,
            _ => 0
        };
        if (modifiers == 0 || key == 0) throw new FormatException("Choose a modifier and A–Z or F1–F11.");
        return (modifiers | 0x4000, key);
    }

    // Register a hotkey. The previous one stays registered until the new one succeeds. Returns
    // false when the previous one could not be released (it then keeps opening the shelf too).
    internal bool Register(string shortcut)
    {
        var (modifiers, key) = Parse(shortcut);
        int next = current == 1 ? 2 : 1;
        if (!RegisterHotKey(window, next, modifiers, key)) throw new Win32Exception(Marshal.GetLastWin32Error());
        bool released = Release();
        current = next;
        return released;
    }

    internal bool Release()
    {
        bool released = current == 0 || UnregisterHotKey(window, current);
        current = 0;
        return released;
    }
}
