using System;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class ForegroundTests
{
    internal static void Run()
    {
        var clock = new ManualClock();
        var history = new ForegroundHistory<string>(clock);
        history.Observe(ForegroundKind.Eligible, "editor");
        long generation = history.Generation;
        Check(history.Target(ForegroundKind.Other, null) == null, "an unknown foreground is never a tray click");
        Check(history.Target(ForegroundKind.Tray, null) == null, "a tray transition must be observed");
        history.Observe(ForegroundKind.Tray, null);
        Check(history.Target(ForegroundKind.Tray, null) == "editor", "a direct tray transition remembers the editor");
        clock.Now += TimeSpan.FromSeconds(10);
        history.Observe(ForegroundKind.Tray, null);
        Check(history.Target(ForegroundKind.Tray, null) == null, "tray navigation does not renew stale intent");
        history.Observe(ForegroundKind.Eligible, "editor");
        history.Observe(ForegroundKind.Other, null);
        history.Observe(ForegroundKind.Tray, null);
        Check(history.Target(ForegroundKind.Tray, null) == null, "a dialog or desktop breaks the chain");
        history.Observe(ForegroundKind.Eligible, "editor");
        Check(history.Generation != generation, "away and back invalidates queued requests");
        // Enter arrives after Show and before the out-of-context callback for Show.
        generation = history.Generation;
        long intent = history.HumanGeneration;
        history.Observe(ForegroundKind.Drawer, null);
        Check(history.HumanGeneration == intent, "a late event for the drawer itself preserves a fast Enter");
        Check(history.Generation != generation, "agent generations always include drawer events");
        history.Observe(ForegroundKind.Tray, null);
        Check(history.Target(ForegroundKind.Tray, null) == null, "the drawer still breaks the tray chain");
        intent = history.HumanGeneration;
        history.Observe(ForegroundKind.Other, null);
        Check(history.HumanGeneration != intent, "other dialogs and desktop transitions invalidate human intent");
        var target = new WindowTarget(15, 100, "editor.exe", 90);
        Check(!target.Same(new WindowTarget(15, 100, "editor.exe", 91)), "process id reuse invalidates the target");
        Check(!target.Same(new WindowTarget(15, 101, "editor.exe", 90)), "HWND reuse invalidates the target");
    }
}
