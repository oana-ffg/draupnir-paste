using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;

namespace Draupnir;

// The global shelf hotkey, registered on the shelf window (WM_HOTKEY arrives there).
internal sealed class Shortcut(Func<int, int, int, int?> register, Func<int, bool> release)
{
    internal Shortcut(nint window) : this(
        (id, modifiers, key) => RegisterHotKey(window, id, modifiers, key) ? null : Marshal.GetLastWin32Error(),
        id => UnregisterHotKey(window, id)) { }

    internal static string Reason(Win32Exception error) => error.NativeErrorCode switch
    {
        1409 => "Windows or another application already has this shortcut (1409).",
        0 => "Windows refused this shortcut without reporting a reason.",
        _ => $"{error.Message} (Windows error {error.NativeErrorCode})."
    };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint window, int id, int modifiers, int key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint window, int id);

    // The macOS presets with ⌘ as Win and ⌥ as Alt. Letter keys follow the keyboard layout:
    // Windows gives VK_V to whichever key types V.
    internal static readonly string[] Presets = ["Alt+Win+V", "Shift+Win+V", "Ctrl+Alt+V", "Alt+Win+C", "Ctrl+Shift+V"];

    // MOD_ALT, MOD_CONTROL, MOD_SHIFT and MOD_WIN, in display order. WPF's ModifierKeys has the same values.
    private static readonly (int Flag, string Name)[] Modifiers = [(2, "Ctrl"), (1, "Alt"), (4, "Shift"), (8, "Win")];
    private const int NoRepeat = 0x4000, Typing = 4;
    private int current;
    private readonly System.Collections.Generic.HashSet<int> stuck = [];

    // The shortcut that opens the shelf now, or null when none is registered.
    internal string? Registered { get; private set; }

    // "alt + win + v" → (MOD_ALT | MOD_WIN | MOD_NOREPEAT, VK_V).
    internal static (int Modifiers, int Key) Parse(string shortcut)
    {
        var parts = shortcut.Split('+', StringSplitOptions.TrimEntries);
        int modifiers = 0;
        foreach (var part in parts[..^1])
        {
            var (flag, _) = Modifiers.FirstOrDefault(modifier => modifier.Name.Equals(part, StringComparison.OrdinalIgnoreCase));
            if (flag == 0) throw new FormatException("Use Ctrl, Alt, Shift or Win.");
            modifiers |= flag;
        }
        int key = parts[^1].ToUpperInvariant() switch
        {
            [var letter] when letter is >= 'A' and <= 'Z' or >= '0' and <= '9' => letter,
            ['F', .. var number] when int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int f) && f is >= 1 and <= 11 => 0x6F + f,
            _ => 0
        };
        return (Check(modifiers, key), key);
    }

    internal static string Display(string chord) => chord.Replace("Alt+", "Left Alt+", StringComparison.OrdinalIgnoreCase);

    internal static bool IsValid(string value)
    {
        try { Parse(value); return true; }
        catch (FormatException) { return false; }
    }

    // A recorded key press as a shortcut name: modifiers as ModifierKeys flags, key as a virtual-key code.
    internal static string Name(int modifiers, int key) => Format(Check(modifiers, key), key);

    // The canonical spelling, so "win+alt+v" and "Alt+Win+V" are one shortcut.
    internal static string Normalize(string shortcut)
    {
        var (modifiers, key) = Parse(shortcut);
        return Format(modifiers, key);
    }

    // Shift alone would take a capital letter from every app. F12 is reserved for debuggers.
    private static int Check(int modifiers, int key)
    {
        bool known = key is >= 'A' and <= 'Z' or >= '0' and <= '9' or >= 0x70 and <= 0x7A;
        if (!known || (modifiers & ~Typing) == 0 || (modifiers & ~0xF) != 0)
            throw new FormatException("Use Ctrl, Alt or Win with a letter, a digit or F1–F11.");
        return modifiers | NoRepeat;
    }

    private static string Format(int modifiers, int key) =>
        string.Join('+', Modifiers.Where(modifier => (modifiers & modifier.Flag) != 0).Select(modifier => modifier.Name)
            .Append(key >= 0x70 ? "F" + (key - 0x6F).ToString(CultureInfo.InvariantCulture) : ((char)key).ToString()));

    // Register a hotkey. The previous one stays registered until the new one succeeds. Returns
    // false when the previous one could not be released (it then keeps opening the shelf too).
    internal bool Register(string shortcut)
    {
        var (modifiers, key) = Parse(shortcut);
        if (Registered == Format(modifiers, key)) return true;
        // Never reuse an ID that Windows may still own after a failed unregister.
        int next = 1;
        while (next == current || stuck.Contains(next)) next++;
        // Only a successful RegisterHotKey returns null. A false result can lack extended error details.
        if (register(next, modifiers, key) is int error) throw new Win32Exception(error);
        bool released = Release();
        if (!released) stuck.Add(current);
        current = next;
        Registered = Format(modifiers, key);
        return released;
    }

    internal void Restore(string saved, Action releaseFailed)
    {
        try { if (!Register(saved)) releaseFailed(); }
        catch (Exception ex) when (ex is Win32Exception or FormatException)
        {
            // A saved preference (including a fresh profile) supersedes a
            // tentative binding, even when the saved chord is now taken.
            if (!Release()) releaseFailed();
            throw;
        }
    }

    internal bool Release()
    {
        if (current != 0 && !release(current)) return false;
        current = 0;
        Registered = null;
        return true;
    }
}

internal enum ShelfAction { Open, Hide, RetryFocus, DialogRaised, DialogDenied, Security, AfterPaste }

// Shared by WM_HOTKEY and the tray. A visible background window is not an open,
// focused shelf. A second press there must retry activation, never hide it.
internal static class ShelfActivation
{
    internal static bool TryOpen(Action show, Problems problems, Action<string> feedback, Action? rollback = null)
    {
        const string key = "shelf-open";
        try { show(); }
        catch (Exception ex)
        {
            rollback?.Invoke();
            string message = "Could not open the shelf. Try the shortcut again or use Settings in the tray. " + ex.Message;
            problems.Report(key, CoreCode.Error, message, problems.Dismiss(key));
            feedback(message);
            return false;
        }
        problems.Clear(key);
        return true;
    }

    internal static bool Raise(bool drawerForeground, Action refreshTarget, Action position, Action? show, Func<bool> activate)
    {
        // The drawer can own the foreground while another surface covers it.
        // Querying a paste target then would replace the original window with null.
        if (show != null || !drawerForeground) refreshTarget();
        position();
        if (show != null)
        {
            show();
            position(); // First show can resize the window on a new DPI.
        }
        return activate();
    }

    internal static ShelfAction Route(bool security, Func<bool>? modal, bool pasting, bool visible, bool foreground)
    {
        if (security) return ShelfAction.Security;
        if (modal != null) return modal() ? ShelfAction.DialogRaised : ShelfAction.DialogDenied;
        if (pasting) return ShelfAction.AfterPaste;
        if (!visible) return ShelfAction.Open;
        return foreground ? ShelfAction.Hide : ShelfAction.RetryFocus;
    }
}

// One non-activating notice at a time. Only shelf notices share their lifetime
// with tray feedback. A delayed Closed from a previous window must not clear its successor.
internal sealed class AttentionOverlay(Action trayChanged)
{
    private Action? close;
    private string? feedback;

    internal void Show(Action dismiss, string? shelfMessage)
    {
        close?.Invoke();
        close = dismiss;
        SetFeedback(shelfMessage);
    }

    internal void Closed(Action dismiss)
    {
        if (dismiss != close) return;
        close = null;
        SetFeedback(null);
    }

    private void SetFeedback(string? message)
    {
        if (feedback == message) return;
        feedback = message;
        trayChanged();
    }

    internal void ClearShelf()
    {
        if (feedback != null) close?.Invoke();
    }

    internal (bool Badge, string Tip) Tray(int count)
    {
        string tip = count switch
        {
            0 => "Draupnir Paste",
            1 => "Draupnir Paste: 1 problem",
            _ => $"Draupnir Paste: {count} problems"
        };
        if (feedback != null) tip += " — " + feedback;
        // NOTIFYICONDATA.szTip holds 128 UTF-16 code units including the terminator.
        if (tip.Length > 127) tip = tip[..(char.IsHighSurrogate(tip[125]) ? 125 : 126)] + "…";
        return (count > 0 || feedback != null, tip);
    }
}

internal sealed class TrayMenu
{
    private bool open, requested;

    internal bool Begin()
    {
        if (open) return false;
        requested = false;
        open = true;
        return true;
    }

    internal bool CloseForShelf(Func<bool> end, Action failed)
    {
        if (!open) return false;
        if (!requested && !(requested = end())) failed();
        return true;
    }

    internal bool Finish(int command)
    {
        open = false;
        return requested && command == 0;
    }
}
