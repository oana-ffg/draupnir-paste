using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Draupnir;

// Remembers the last window that can receive a paste, so a shelf opened from the tray icon (which
// makes the taskbar the foreground window) still pastes into the window the person was using.
// Create and use it on the UI thread: the hook reports there through the message loop. It lives as
// long as the process; Windows removes the hook when the process exits.
internal sealed class ForegroundTracker
{
    private const uint EventSystemForeground = 0x0003, OutOfContext = 0x0000, SkipOwnProcess = 0x0002;

    // Shell surfaces that take the foreground without being a paste target.
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Progman", "WorkerW", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame",
        "TaskSwitcherWnd", "ForegroundStaging"
    };

    private readonly WinEventProc callback;
    private nint last;

    internal ForegroundTracker()
    {
        callback = Changed; // The delegate must outlive the hook.
        if (SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, callback, 0, 0, OutOfContext | SkipOwnProcess) == 0)
            throw new Win32Exception("Windows refused to report foreground window changes.");
        nint current = GetForegroundWindow();
        if (Eligible(current)) last = current;
    }

    private void Changed(nint eventHook, uint type, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (objectId == 0 && Eligible(window)) last = window; // OBJID_WINDOW
    }

    // The foreground window when it can take a paste, else the last one that could and still exists.
    internal WindowTarget? Target()
    {
        nint foreground = GetForegroundWindow();
        nint chosen = Eligible(foreground) ? foreground : last;
        return chosen != 0 && IsWindow(chosen) ? WindowTarget.Inspect(chosen) : null;
    }

    private static bool Eligible(nint window)
    {
        if (window == 0 || !IsWindowVisible(window) || GetWindowThreadProcessId(window, out uint pid) == 0 || pid == Environment.ProcessId)
            return false;
        var name = new StringBuilder(256);
        return GetClassNameW(window, name, name.Capacity) > 0 && !ShellClasses.Contains(name.ToString());
    }

    private delegate void WinEventProc(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32")]
    private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool IsWindow(nint window);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
}
