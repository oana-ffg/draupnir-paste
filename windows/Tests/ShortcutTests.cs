using System;
using System.Collections.Generic;
using System.ComponentModel;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class ShortcutTests
{
    private static void TrayFeedback()
    {
        int updates = 0;
        var overlay = new AttentionOverlay(() => updates++);
        var normal = overlay.Tray(0);
        var problems = overlay.Tray(3);
        void Close() => overlay.Closed(Close);
        bool replacementClosed = false;
        void CloseReplacement()
        {
            replacementClosed = true;
            overlay.Closed(CloseReplacement);
        }
        overlay.Show(Close, "waiting");
        Require(overlay.Tray(0).Badge && overlay.Tray(0).Tip.Contains("waiting"), "A live notice reaches the tray");
        Close();
        Require(updates == 2 && overlay.Tray(0) == normal && !normal.Badge,
            "Closing the overlay by click or timeout must refresh the tray and remove transient feedback");

        overlay.Show(Close, "first");
        overlay.Show(CloseReplacement, "second");
        Close();
        Require(overlay.Tray(0).Tip.Contains("second"), "A late close cannot clear the replacement");
        Require(overlay.Tray(3).Tip.StartsWith(problems.Tip, StringComparison.Ordinal) && problems.Tip.Contains('3'),
            "Transient feedback cannot hide the problem count");
        overlay.ClearShelf();
        Require(replacementClosed && overlay.Tray(0) == normal && overlay.Tray(3) == problems && problems.Badge,
            "Activation and dismissal resolve only transient feedback");
        overlay.Show(Close, new string('x', 200));
        Require(overlay.Tray(1).Tip.Length <= 127 && overlay.Tray(1).Tip.Contains('1'), "The full count fits the native tooltip");
        bool otherClosed = false;
        overlay.Show(() => otherClosed = true, null);
        overlay.ClearShelf();
        Require(!otherClosed && overlay.Tray(0) == normal, "Resolving the shelf leaves unrelated notices alone");
    }

    internal static void Run()
    {
        TrayFeedback();
        int calls = 0, error = 1409;
        var ids = new HashSet<int>();
        int? Register(int id, int mods, int vk)
        {
            calls++;
            Require((mods & 0x4000) != 0 && vk == 'V', "Win32 chord and no-repeat flag");
            if (error == 0) Require(ids.Add(id), "No duplicate IDs");
            return error == 0 ? null : error;
        }
        var shortcut = new Shortcut(Register, ids.Remove);
        void Refused(string chord)
        {
            try { shortcut.Register(chord); throw new Exception("Unavailable chord succeeded"); }
            catch (Win32Exception ex) { Require(ex.NativeErrorCode == error, "Actual registration failure retained"); }
        }
        Refused("Alt+Win+V");
        Require(shortcut.Registered == null && ids.Count == 0, "Conflict at startup has no phantom registration");
        error = 0;
        shortcut.Register("Ctrl+Alt+V");
        error = 5;
        Refused("Alt+Win+V");
        shortcut.Register("alt+ctrl+v");
        Require(calls == 3 && ids.Count == 1 && shortcut.Registered == "Ctrl+Alt+V", "Conflict leaves the previous chord live exactly once");
        Require(shortcut.Release() && ids.Count == 0, "Recording temporarily releases the chord");
        error = 0;
        shortcut.Register("Ctrl+Alt+V");
        shortcut.Register("Alt+Win+V");
        shortcut.Register("Ctrl+Alt+V");
        Require(ids.Count == 1 && shortcut.Registered == "Ctrl+Alt+V", "Rollback after a failed save");

        error = 1409;
        try { shortcut.Restore("Alt+Win+V", Deny); throw new Exception("Unavailable saved shortcut succeeded"); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == error)
        {
            Require(shortcut.Registered == null && ids.Count == 0, "Restoring a blocked saved preset must release the unsaved chord");
        }
        error = 0;
        shortcut.Restore("Alt+Win+V", Deny);
        Require(shortcut.Registered == "Alt+Win+V" && ids.Count == 1, "Retry saved preset after the other app exits");

        var noErrorCode = new Shortcut((_, _, _) => 0, ids.Remove);
        try { noErrorCode.Register("Alt+Win+V"); throw new Exception("Failed registration without an error code appeared to succeed"); }
        catch (Win32Exception ex) { Require(ex.NativeErrorCode == 0 && noErrorCode.Registered == null, "Unknown failure remains a failure"); }

        var blocked = new Shortcut(Register, _ => false);
        ids.Clear();
        blocked.Register("Ctrl+Alt+V");
        Require(!blocked.Register("Alt+Win+V") && !blocked.Release() && blocked.Registered != null,
            "An unreleased binding is not forgotten during recording");
        static void Deny() => throw new InvalidOperationException();
        bool rejected = false;
        try { Disclosure.Check(true, Deny); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected && Disclosure.Check(false, Deny) != null && Disclosure.Check(true, () => { }) == null,
            "Screen exclusion is required for secrets while ordinary recovery remains usable");

        string? target = "Notepad";
        int retargets = 0, positions = 0;
        bool Retry(bool drawerForeground, string? current) => ShelfActivation.Raise(drawerForeground,
            () => { retargets++; target = current; }, () => positions++, null, () => true);
        Require(Retry(true, null) && target == "Notepad" && retargets == 0 && positions == 1,
            "Raising a covered foreground drawer must preserve the window that opened it");
        Require(Retry(false, "Editor") && target == "Editor" && retargets == 1 && positions == 2,
            "Retry from a different foreground window must capture the new target");
        Require(Retry(false, null) && target == null && retargets == 2,
            "An ineligible foreground window must invalidate the old target");

        string steps = "";
        Require(!ShelfActivation.Raise(false, () => steps += "target", () => steps += "place", null, () => { steps += "focus"; return false; }) &&
            steps == "targetplacefocus", "Reposition and recapture the target even on denied-focus retry");
        Require(DrawerPlacement.AttentionOrigin(new(-1920, -500, 0, 600), 1.5) == (-1893, -473),
            "Overlay uses secondary work area and physical pixels");
        Require(Shortcut.Display("Alt+Win+V") == "Left Alt+Win+V" && Shortcut.Parse("Alt+Win+V").Modifiers == 0x4009,
            "AltGr guidance leaves the registered modifier mask alone");
        var incidents = new Problems(TimeProvider.System);
        int notices = 0;
        Require(!ShelfActivation.TryOpen(() => throw new Win32Exception(5), incidents, _ => notices++) &&
            notices == 1 && incidents.Current.Count == 1, "Pre-show failure is visible without notifications");
        Require(ShelfActivation.TryOpen(() => { }, incidents, _ => notices++) && incidents.Current.Count == 0,
            "Successful placement resolves the opening problem");
        bool halfOpen = false;
        int placements = 0;
        void Place()
        {
            if (++placements == 2) throw new Win32Exception(5);
        }
        Require(!ShelfActivation.TryOpen(() => ShelfActivation.Raise(false, () => { }, Place, () => halfOpen = true, () => true),
            incidents, _ => notices++, () => halfOpen = false) && !halfOpen && placements == 2,
            "A placement failure after Show must allow a full fresh open");
        var menu = new TrayMenu();
        Require(menu.Begin() && !menu.Begin(), "Nested popup cannot steal menu state");
        Require(menu.CloseForShelf(() => false, () => notices++) && notices == 3 && !menu.Finish(0),
            "Failed EndMenu cannot queue a shelf toggle");
        Require(menu.Begin() && menu.CloseForShelf(() => true, Deny) && !menu.Finish(3), "A real command wins");
        Require(menu.Begin() && !menu.Finish(0) && menu.Begin() && menu.CloseForShelf(() => true, Deny) && menu.Finish(0),
            "Only a successfully cancelled menu opens the shelf");
        int raises = 0;
        bool Denied() { raises++; return false; }
        Require(ShelfActivation.Route(false, null, false, false, false) == ShelfAction.Open, "Normal Settings is modeless");
        Require(ShelfActivation.Route(true, Denied, true, true, false) == ShelfAction.Security && raises == 0, "Windows Security owns the prompt");
        Require(ShelfActivation.Route(false, Denied, false, false, false) == ShelfAction.DialogDenied && raises == 1, "Denied picker has visible recovery");
        Require(ShelfActivation.Route(false, () => true, false, true, true) == ShelfAction.DialogRaised, "Top dialog wins");
        Require(ShelfActivation.Route(false, null, true, true, true) == ShelfAction.AfterPaste, "Paste is not interrupted");
        Require(ShelfActivation.Route(false, null, false, true, false) == ShelfAction.RetryFocus, "Second press retries a denied activation");
        Require(ShelfActivation.Route(false, null, false, true, true) == ShelfAction.Hide, "Only a focused drawer toggles closed");
    }
}
