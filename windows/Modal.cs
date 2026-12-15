using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;

namespace Draupnir;

// Dialogs that block the user: our own modal windows and Windows Security prompts (Windows Hello,
// the password prompt). The hotkey uses this to bring a hidden dialog forward instead of doing
// nothing, and the drawer stays open while one has focus. UI thread only.
internal static class Modal
{
    private static readonly List<Window> dialogs = [];
    private static int prompts;

    internal static bool Active => dialogs.Count > 0 || prompts > 0;
    internal static bool PromptOpen => prompts > 0;

    internal static bool? Show(Window dialog)
    {
        dialogs.Add(dialog);
        try { return dialog.ShowDialog(); }
        finally { dialogs.Remove(dialog); }
    }

    // Run a blocking Windows Security prompt off the UI thread.
    internal static async Task<T> PromptAsync<T>(Func<T> prompt)
    {
        prompts++;
        try { return await Task.Run(prompt); }
        finally { prompts--; }
    }

    // Bring the newest modal dialog to the front. False when none of ours is open; a Windows
    // Security prompt belongs to another process and cannot be raised from here.
    internal static bool BringForward()
    {
        if (dialogs.Count == 0) return false;
        var top = dialogs[^1];
        if (top.WindowState == WindowState.Minimized) top.WindowState = WindowState.Normal;
        top.Activate();
        return true;
    }
}
