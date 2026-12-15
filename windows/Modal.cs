using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Threading.Tasks;
using System.Windows;

namespace Draupnir;

// Dialogs that block the user: our own modal windows and Windows Security prompts (Windows Hello,
// the password prompt). The hotkey uses this to bring a hidden dialog forward instead of doing
// nothing, and the drawer stays open while one has focus. UI thread only.
internal static class Modal
{
    private static readonly Stack<Func<bool>> dialogs = new();
    private static int prompts;

    internal static bool Active => dialogs.Count > 0 || prompts > 0;
    internal static bool PromptOpen => prompts > 0;

    internal static Func<bool>? Top => dialogs.TryPeek(out var raise) ? raise : null;

    private static readonly Stack<Window> windows = new();
    internal static bool? Show(Window dialog)
    {
        windows.Push(dialog);
        try { return Show(dialog.ShowDialog, () => Activate(dialog)); }
        finally { windows.Pop(); }
    }

    internal static void CancelDialogs()
    {
        foreach (var dialog in windows.ToArray())
            if (dialog.IsVisible) dialog.Close();
    }

    // The common folder picker runs a native nested loop. The WPF owner is disabled
    // inside it. Resolve its current popup at the moment the shortcut is pressed.
    internal static bool? ShowPicker(Window owner, Func<bool?> show) => Show(show, () =>
    {
        nint parent = new WindowInteropHelper(owner).Handle;
        nint popup = GetLastActivePopup(parent);
        if (popup == 0 || popup == parent || !IsWindowVisible(popup)) return false;
        if (IsIconic(popup)) ShowWindow(popup, 9); // SW_RESTORE
        return GetForegroundWindow() == popup || (SetForegroundWindow(popup) && GetForegroundWindow() == popup);
    });

    private static bool? Show(Func<bool?> show, Func<bool> raise)
    {
        dialogs.Push(raise);
        try { return show(); }
        finally
        {
            dialogs.Pop();
            if (!Active) App.Overlay.ClearShelf();
        }
    }

    // Run a blocking Windows Security prompt off the UI thread.
    internal static async Task<T> PromptAsync<T>(Func<T> prompt)
    {
        prompts++;
        try { return await Task.Run(prompt); }
        finally
        {
            prompts--;
            if (!PromptOpen) App.Overlay.ClearShelf();
        }
    }

    internal static bool OwnsForeground(nint handle) => GetForegroundWindow() == handle;

    internal static bool Foreground(Window window) =>
        window.IsActive && OwnsForeground(new WindowInteropHelper(window).Handle);

    internal static bool Activate(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        return Foreground(window) || (window.Activate() && Foreground(window));
    }

    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetLastActivePopup(nint window);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern bool IsIconic(nint window);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern bool ShowWindow(nint window, int command);
}
