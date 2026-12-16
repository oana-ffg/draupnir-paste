using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Draupnir;

// What kind of window took the foreground.
internal enum ForegroundKind
{
    // A window of another app that can take a paste.
    Eligible,
    // The taskbar or its notification area, which a click on the tray icon brings forward.
    Tray,
    // This particular drawer, whose activation event can arrive after Enter.
    Drawer,
    // Anything else: the desktop, Start, the task switcher, or one of Draupnir's own windows.
    Other
}

// Which window a paste goes to (platform-neutral; ForegroundTracker feeds it). The foreground
// window when it can take a paste. When the tray is in front, the window that was in front
// immediately before the tray took over: that is the only remembered target, and any other
// foreground change in between forgets it. Thread-safe.
internal sealed class ForegroundHistory<T>(TimeProvider clock) where T : class
{
    private readonly object gate = new();
    private T? last;
    private ForegroundKind lastKind = ForegroundKind.Other;
    // The eligible window in front right before the tray, kept while only tray windows follow.
    private T? beforeTray;
    private long generation, humanGeneration;
    private long trayEntered;

    // Changes with every foreground change, so a request can tell whether its window ever lost the
    // foreground, even when it came back.
    internal long Generation => Interlocked.Read(ref generation);

    // A human intent is already bound to this drawer and rechecks focus at dismissal.
    internal long HumanGeneration => Interlocked.Read(ref humanGeneration);

    internal void Observe(ForegroundKind kind, T? window)
    {
        lock (gate)
        {
            Interlocked.Increment(ref generation);
            if (kind != ForegroundKind.Drawer) Interlocked.Increment(ref humanGeneration);
            if (kind == ForegroundKind.Tray && lastKind == ForegroundKind.Eligible) trayEntered = clock.GetTimestamp();
            beforeTray = kind switch
            {
                ForegroundKind.Tray => lastKind == ForegroundKind.Eligible ? last : lastKind == ForegroundKind.Tray ? beforeTray : null,
                _ => null
            };
            last = kind == ForegroundKind.Eligible ? window : null;
            lastKind = kind;
        }
    }

    // current: the window in front now, which may not have been observed yet.
    internal T? Target(ForegroundKind current, T? window)
    {
        lock (gate)
        {
            return current switch
            {
                ForegroundKind.Eligible => window,
                ForegroundKind.Tray when lastKind == ForegroundKind.Tray &&
                    clock.GetElapsedTime(trayEntered) <= TimeSpan.FromSeconds(3) => beforeTray,
                _ => null
            };
        }
    }
}

// Follows foreground changes so a shelf opened from the tray icon (which makes the taskbar the
// foreground window) still pastes into the window the person was using. Create and use it on the
// UI thread: the hook reports there through the message loop. It lives as long as the process;
// Windows removes the hook when the process exits.
internal sealed class ForegroundTracker
{
    private const uint EventSystemForeground = 0x0003, OutOfContext = 0x0000;

    private static readonly HashSet<string> TrayClasses = new(StringComparer.Ordinal)
    {
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland"
    };

    // Other shell surfaces that take the foreground without being a paste target.
    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "MultitaskingViewFrame",
        "TaskSwitcherWnd", "ForegroundStaging"
    };

    private readonly WinEventProc callback;
    private readonly ForegroundHistory<WindowTarget> history = new(TimeProvider.System);

    private readonly nint drawer;

    internal ForegroundTracker(nint drawer = 0)
    {
        this.drawer = drawer;
        callback = Changed; // The delegate must outlive the hook.
        // Draupnir's own windows are reported too: one in front in between forgets the remembered target.
        if (SetWinEventHook(EventSystemForeground, EventSystemForeground, 0, callback, 0, 0, OutOfContext) == 0)
            throw new Win32Exception("Windows refused to report foreground window changes.");
        nint current = GetForegroundWindow();
        var (kind, target) = Classify(current);
        history.Observe(kind, target);
    }

    internal long Generation => history.Generation;
    internal long HumanGeneration => history.HumanGeneration;

    private void Changed(nint eventHook, uint type, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (objectId != 0) return; // OBJID_WINDOW
        var (kind, target) = Classify(window);
        history.Observe(kind, target);
    }

    // The window a paste from a shelf opened now goes to, or null when none can be verified.
    // A remembered window must still exist in the same process, started at the same time.
    internal WindowTarget? Target()
    {
        var (kind, current) = Classify(GetForegroundWindow());
        var chosen = history.Target(kind, current);
        return chosen != null && WindowTarget.Find(chosen.Handle) is { } now && now.Same(chosen) ? now : null;
    }

    private (ForegroundKind, WindowTarget?) Classify(nint window)
    {
        if (window != 0 && window == drawer && WindowTarget.ProcessOf(window) == Environment.ProcessId)
            return (ForegroundKind.Drawer, null);
        if (window == 0 || !IsWindowVisible(window) || GetWindowThreadProcessId(window, out uint pid) == 0 || pid == Environment.ProcessId)
            return (ForegroundKind.Other, null);
        var name = new StringBuilder(256);
        if (GetClassNameW(window, name, name.Capacity) == 0) return (ForegroundKind.Other, null);
        if (TrayClasses.Contains(name.ToString()))
            return (WindowTarget.ProcessOf(GetShellWindow()) == pid ? ForegroundKind.Tray : ForegroundKind.Other, null);
        if (ShellClasses.Contains(name.ToString())) return (ForegroundKind.Other, null);
        return WindowTarget.Find(window) is { } target ? (ForegroundKind.Eligible, target) : (ForegroundKind.Other, null);
    }

    private delegate void WinEventProc(nint hook, uint type, nint window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32")]
    private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint window, StringBuilder name, int capacity);
}
