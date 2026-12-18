using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Draupnir;

internal partial class Drawer : Window
{
    private const string HotkeyProblem = "hotkey", OldHotkeyProblem = "hotkey-old", DesktopProblem = "desktop",
        ExclusionProblem = "capture-exclusion";
    private const int MaxThumbnailSide = 512;
    private readonly ShelfList shelf = new();
    private readonly List<(Pane Pane, string? Board)> tabs = [];
    private readonly PreviewCache<BitmapSource> thumbnails = new(24);
    private readonly HashSet<string> painted = [];
    private (int Version, int Start, int End)? previewRange;
    private readonly Dictionary<string, Brush> deviceColors = [];
    private readonly HashSet<string> revealed = [];
    private readonly SessionBoundary session = new(TimeProvider.System);
    private readonly Observer observers;
    internal CancellationToken Session => session.Token;
    private readonly DispatcherTimer lockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer undoTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    // Ten seconds let quick reopens cancel the pause and saved ~9 MiB in a 40-card idle trial.
    private readonly DispatcherTimer idleTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly nint handle;
    private readonly Shortcut shortcut;
    private readonly ForegroundTracker? foreground;
    private DesktopIO? io;
    private readonly ShelfView view = new();
    private int revision => view.Revision;
    private object? cursor;
    private int refresh;
    private bool copying, refreshAfterLoad;
    private string? board;
    private (UnrestorableChoice Choice, string Reason, string Warning)? confirmUnrestorable;
    private string query = "", archiveState = "";
    private Pane pane;
    private (LabelDrag Payload, Point Start, int Version)? drag;
    private Button? dropTarget;
    private VaultKey? vaultKey;
    private WindowTarget? target;
    private readonly string? targetingError;
    private bool pasting, openAfterPaste, loadingMore, exhausted, excluded;
    private Brush Gold => (Brush)Resources["Gold"];
    private Brush Muted => (Brush)Resources["Muted"];
    // Shown in the history panes while a newest-first catch-up runs (`loading`). Not a clip:
    // it is never selected or numbered, has no menu and does not drag.
    private FrameworkElement? loadingCard;
    // The catch-up when the read behind the shown cards began. The loading card goes only with a
    // read begun after the catch-up ended, which holds the last of its clips.
    private SyncLoading? loading;
    private static SyncLoading? CatchUp => App.SyncActive ? App.SyncLoading : null;
    private bool Paged => pane is not (Pane.Vault or Pane.Activity);
    // Panes whose cards paste and copy: Enter, Ctrl+1–9 and Ctrl+C.
    private bool Pastes => pane is not (Pane.Archive or Pane.Activity);
    private bool Searchable => pane is not (Pane.Private or Pane.Vault or Pane.Activity);
    // The panes a catch-up fills. Private clips, the Vault, the Archive and Activity never come from sync.
    private bool ShowsLoading => pane is Pane.All or Pane.Pinned or Pane.Board or Pane.Staged;
    // The clip cards, without the loading card.
    private IEnumerable<Border> Cards => Shelf.Children.OfType<Border>();

    internal Drawer()
    {
        InitializeComponent();
        handle = new WindowInteropHelper(this).EnsureHandle();
        shortcut = new(handle);
        HwndSource.FromHwnd(handle).AddHook(HostMessage);
        try { foreground = new ForegroundTracker(handle); }
        catch (Win32Exception ex)
        {
            targetingError = ex.Message;
        }
        // Clip contents stay out of screenshots, as on macOS. The vault and a shown private clip
        // refuse to open without this (EnsureExcluded).
        try { EnsureExcluded(); }
        catch (InvalidOperationException ex)
        {
            App.Problems.Report(ExclusionProblem, CoreCode.Error, "The shelf can appear in screenshots. " + ex.Message,
                App.Problems.Dismiss(ExclusionProblem));
        }
        lockTimer.Tick += (_, _) => { if (!session.UseVault(renew: false)) LockVault(); };
        undoTimer.Tick += (_, _) => CommitDelete();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) idleTimer.Stop();
            else idleTimer.Start();
        };
        idleTimer.Tick += (_, _) =>
        {
            idleTimer.Stop();
            if (IsVisible || Modal.Active || App.Current.Windows.OfType<SettingsWindow>().Any(window => window.IsVisible)) return;
            // Ask the GC to decommit unused heap pages while the UI is idle.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        };
        Activated += (_, _) => App.Overlay.ClearShelf();
        Deactivated += (_, _) =>
        {
            if (!Modal.Active) Dismiss();
            else
            {
                foreach (var item in shelf.Items.Where(item => revealed.Contains(item.Id))) SetBody(item.Id, Body(item));
                revealed.Clear();
                confirmUnrestorable = null;
            }
        };
        observers = new(() =>
        {
            SystemEvents.SessionSwitch += SessionSwitched;
            SystemEvents.PowerModeChanged += PowerChanged;
        }, () =>
        {
            SystemEvents.SessionSwitch -= SessionSwitched;
            SystemEvents.PowerModeChanged -= PowerChanged;
        });
        observers.Start();
    }

    // The hotkey always does something visible: it raises an open dialog, explains a pending
    // Windows Security prompt, opens the shelf once a paste finishes, or toggles the shelf.
    private nint HostMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0312) return 0; // WM_HOTKEY
        handled = true;
        if (!App.CloseMenuForShelf()) Toggle();
        return 0;
    }

    internal void RegisterShortcut()
    {
        App.Problems.Targeting(targetingError);
        observers.Start();
        try
        {
            shortcut.Restore(App.Preferences.Shortcut, OldShortcutStuck);
            App.Problems.Clear(HotkeyProblem);
        }
        catch (Exception ex) when (ex is Win32Exception or FormatException)
        {
            string why = ex is Win32Exception error ? Shortcut.Reason(error) : ex.Message;
            string message = $"{Shortcut.Display(App.Preferences.Shortcut)} is unavailable. {why} Choose another shortcut in Settings › General.";
            if (shortcut.Registered is { } live) message += $" {Shortcut.Display(live)} remains active until restart.";
            App.Problems.Report(HotkeyProblem, ProblemCode.HotkeyUnavailable, message,
                new("Change shortcut…", () =>
                {
                    SettingsWindow.Open(this, shortcut: true);
                    return Task.CompletedTask;
                }));
            Dialogs.Attention(message);
        }
    }

    // Switch the hotkey. Throws when Windows refuses the new one; the current one then stays.
    internal void ChangeShortcut(string value)
    {
        bool released = shortcut.Register(value);
        App.Problems.Clear(HotkeyProblem);
        if (!released) OldShortcutStuck();
    }

    // No hotkey while Settings records a new one, so pressing the current one records it too.
    internal void SuspendShortcut()
    {
        if (!shortcut.Release()) OldShortcutStuck();
    }

    private static void OldShortcutStuck() =>
        App.Problems.Report(OldHotkeyProblem, CoreCode.Error, "The previous shortcut could not be released and opens the shelf until Draupnir restarts.",
            App.Problems.Dismiss(OldHotkeyProblem));

    // Start capture, paste and the agent endpoint. A failure stays listed with a way to retry.
    internal void Start()
    {
        observers.Start();
        if (io != null) return;
        try
        {
            io = new DesktopIO(() => shortcut.Registered, foreground);
            App.Problems.Clear(DesktopProblem);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            App.Problems.Report(DesktopProblem, ProblemCode.CaptureUnavailable,
                "Draupnir cannot use the clipboard, so copies are not saved and pasting does not work. " + ex.Message,
                new("Try again", () =>
                {
                    Start();
                    return Task.CompletedTask;
                }));
        }
    }

    internal void Stop()
    {
        observers.Stop();
        session.Invalidate();
        LockNow();
        io?.Dispose();
        io = null;
        if (!shortcut.Release()) OldShortcutStuck();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Application.Current.Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            Dismiss();
        }
        base.OnClosing(e);
    }

    private static void Attention(string message) => Dialogs.Attention(message, shelf: true);

    private PixelRect placed;
    internal void Toggle()
    {
        switch (ShelfActivation.Route(Modal.PromptOpen, Modal.Top, pasting, IsVisible, Modal.Foreground(this) && DrawerPlacement.Exposed(handle, placed)))
        {
            case ShelfAction.Security:
                Attention("Finish the Windows Security prompt to continue.");
                break;
            case ShelfAction.DialogDenied:
                Attention("Windows did not bring the waiting dialog forward. Use Alt+Tab to switch to it.");
                break;
            case ShelfAction.DialogRaised: App.Overlay.ClearShelf(); break;
            case ShelfAction.AfterPaste:
                openAfterPaste = true;
                Attention("The shelf will open when the current paste finishes.");
                break;
            case ShelfAction.Hide: Dismiss(); break;
            case ShelfAction.RetryFocus:
            case ShelfAction.Open: Run(OpenAsync); break;
        }
    }

    internal async Task OpenAsync()
    {
        bool retry = IsVisible;
        if (!ShelfActivation.TryOpen(() => ShowShelf(retry), App.Problems, Attention,
            () => { if (IsVisible) Dismiss(); }) || retry) return;
        App.RequestSync(SyncTrigger.Now);
        await LoadAsync();
    }

    private void ShowShelf(bool retry)
    {
        if (!retry)
        {
            if (vaultKey != null && !session.UseVault(renew: false)) LockVault();
            // A vault unlocked in this session reopens on the Vault, so a generated password can be
            // pasted into the website and then into the password manager with one authentication.
            pane = vaultKey != null ? Pane.Vault : Pane.All;
            board = null;
            query = "";
            Search.Clear();
            Capture.Content = App.Preferences.Paused ? "Resume" : "Pause";
        }
        var (work, scale) = DrawerPlacement.PointerMonitor();
        var bounds = DrawerPlacement.Bounds(work, scale);
        Width = DrawerPlacement.Width(work, scale);
        Height = DrawerPlacement.Height;
        confirmUnrestorable = null;
        bool focused = ShelfActivation.Raise(Modal.OwnsForeground(handle), () => target = PasteTarget(),
            () => Place(bounds), retry ? null : Show, () => Modal.Activate(this));
        placed = bounds;
        if (focused) ShowSearch();
        if (!focused) Attention("Windows kept focus in another app. Click the shelf or press the shortcut again.");
        else if (!DrawerPlacement.Exposed(handle, bounds)) Attention("Another window covers the shelf. Leave full screen and press the shortcut again.");
        else App.Overlay.ClearShelf();
    }

    // With no verified target the user can still choose Copy.
    private WindowTarget? PasteTarget() => foreground != null ? foreground.Target() : WindowTarget.Foreground();

    private void Place(PixelRect bounds)
    {
        const uint NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
        if (!SetWindowPos(handle, -1, bounds.Left, bounds.Top, bounds.Width, bounds.Height, NoActivate | NoOwnerZOrder)) // HWND_TOPMOST
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // Throws when Windows refuses; protected views then stay closed.
    private void EnsureExcluded()
    {
        if (excluded) return;
        Dialogs.Protect(handle);
        excluded = true;
        App.Problems.Clear(ExclusionProblem);
    }

    // Expire even with the drawer open. Ordinary browsing does not count as Vault activity.
    private void Lock()
    {
        lockTimer.Stop();
        vaultKey?.Dispose();
        vaultKey = null;
    }

    // The vault key changed or was lost: the unlocked session ends now.
    internal void LockVault()
    {
        session.Invalidate();
        Lock();
        if (pane == Pane.Vault && IsVisible) Dismiss();
    }

    private void SessionSwitched(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            EndSession();
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) EndSession();
    }

    private void EndSession()
    {
        session.Invalidate();
        Dispatcher.InvokeAsync(LockNow, DispatcherPriority.Send);
    }

    private void LockNow()
    {
        openAfterPaste = false;
        Modal.CancelDialogs();
        Dismiss();
        Lock();
    }

    internal void Dismiss()
    {
        EndDrag();
        App.Overlay.ClearShelf();
        view.Begin();
        CommitDelete();
        Hide();
        shelf.Clear();
        thumbnails.Clear();
        painted.Clear();
        revealed.Clear();
        Shelf.Children.Clear();
        Tabs.Children.Clear();
        tabs.Clear();
        query = "";
        Search.Clear();
        confirmUnrestorable = null;
        Newer.Visibility = Visibility.Collapsed;
    }

    private async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { Tell("Cancelled."); }
        catch (CoreException ex) when (ex.Code == CoreCode.VaultUnavailable)
        {
            Tell("The Sensitive Vault is unavailable. Set it up from the tray menu or Settings.");
        }
        catch (CoreException ex) when (ex.Code == CoreCode.NotFound) { Tell("That item no longer exists."); }
        catch (Exception ex) { Tell(ex.Message); }
    }

    // Report the outcome of something the person did, where they are looking.
    private void Tell(string message)
    {
        if (IsVisible) Status.Text = message;
        else App.Notice(message);
    }

    internal void Pause() => Run(() =>
    {
        if (App.Account.Review) return App.ReviewAsync();
        bool paused = !App.Preferences.Paused;
        App.Save(App.Preferences with { Paused = paused });
        Capture.Content = paused ? "Resume" : "Pause";
        Tell(paused ? "Clipboard capture paused." : "Clipboard capture resumed.");
        return Task.CompletedTask;
    });

    internal void Settings()
    {
        Dismiss();
        SettingsWindow.Open(this);
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => Settings();
    private void TogglePause(object sender, RoutedEventArgs e) => Pause();

    // From the tray menu: the newest clip, whatever board it is on.
    internal void DeleteLast() => Run(async () =>
    {
        var list = (await Core.CallAsync(new { op = "list", limit = 1 })).GetProperty("items");
        if (list.GetArrayLength() == 0)
        {
            Tell("The history is empty.");
            return;
        }
        var row = list[0];
        string id = row.Text("id");
        if (App.Deletions.Hidden(id)) { Tell("The newest clip is already being deleted."); return; }
        var token = Session;
        if (!Dialogs.Confirm(null, $"Delete the newest {row.Text("kind")} item, from {row.Text("source")}?", "Delete", "Cancel")) return;
        var newest = (await Core.CallAsync(new { op = "list", limit = 1 }, token)).GetProperty("items");
        if (newest.GetArrayLength() == 0 || newest[0].Text("id") != id || token.IsCancellationRequested)
        {
            Tell("The newest clip changed. Nothing was deleted.");
            return;
        }
        bool success = await App.Deletions.Now(new(id, "delete"));
        App.Refresh();
        Tell(success ? "Deleted the newest item." : "Delete failed. Check Problems in Settings.");
    });

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        if (!IsVisible || Search.Text == query) return;
        query = Search.Text;
        int version = InvalidateCards(keepSelection: false);
        Run(async () =>
        {
            await Task.Delay(100);
            if (version == revision) await LoadAsync();
        });
    }

    // Hide stale authority immediately. Only a successfully rendered result may
    // arm commands again. Keep the model privately when an explicit reload wants
    // the old selection, but never keep the old visuals or context menus active.
    private int InvalidateCards(bool keepSelection)
    {
        EndDrag();
        int version = view.Begin();
        confirmUnrestorable = null;
        revealed.Clear();
        if (!keepSelection) shelf.Clear();
        Shelf.Children.Clear();
        Empty.Text = "Loading…";
        Status.Text = "";
        Newer.Visibility = Visibility.Collapsed;
        return version;
    }

    private bool Current(ShelfItem item, int version) => view.Ready && version == revision && IsVisible &&
        shelf.Items.Any(row => ReferenceEquals(row, item));

    private IEnumerable<ShelfItem> VisibleItems(IEnumerable<ShelfItem> page) =>
        page.Where(item => !App.Deletions.Hidden(item.Id));

    internal void RefreshActivity()
    {
        if (pane == Pane.Activity) Refresh();
    }

    // Reconcile loaded cards without inserting new arrivals under the pointer, except after the
    // loading card, where clips are still arriving (ShelfList.Refreshed). Also moves or removes that card.
    internal void Refresh()
    {
        if (!IsVisible || App.Keys == null) return;
        if (!view.Ready) { refreshAfterLoad = true; return; }
        Run(async () =>
        {
            if (pane == Pane.Activity) { await LoadAsync(keepSelection: true); return; }
            int version = revision, request = ++refresh;
            var catchUp = CatchUp;
            try
            {
                // Only as deep as the shelf is loaded: following a deep card down could read and
                // render thousands of arrivals on every sync. F5 restores a deep selection.
                var raw = await ShelfPages.ReadAsync(FetchAsync, shelf.Items.Count, null, view.Token, Paged);
                if (version != revision || request != refresh) return;
                loading = catchUp;
                var fresh = VisibleItems(raw.Items).ToList();
                long? reach = raw.Exhausted ? null : raw.Items[^1].Created;
                int? loadingAt = LoadingShownAt;
                var (next, cut) = shelf.Refreshed(fresh, reach, loadingAt);
                bool complete = raw.Exhausted && !cut;
                // Counted against the cards about to show, so clips that filled in are not called new.
                // Set either way, so a count that filled in since does not linger.
                string? newer = ShelfList.NewerLabel(ShelfList.NewerCount(next, fresh));
                Newer.Content = newer;
                Newer.Visibility = newer != null ? Visibility.Visible : Visibility.Collapsed;
                // Rendering again replaces every card, so skip it when nothing visible changed.
                if (shelf.Items.Count != 0 && LoadingAt(next, complete) == loadingAt && next.Count == shelf.Items.Count &&
                    next.Zip(shelf.Items).All(pair => pair.First.Id == pair.Second.Id && JsonElement.DeepEquals(pair.First.Row, pair.Second.Row))) return;
                shelf.Reset(next);
                // Continue below the last card shown: cards the read did not reach or a cut left out load on scrolling.
                cursor = shelf.Items.Count > 0 ? shelf.Before : raw.Before;
                exhausted = complete;
                revealed.Clear();
                confirmUnrestorable = null;
                version = view.Begin();
                Render();
                view.Complete(version);
                Empty.Text = Shelf.Children.Count == 0 ? "No items here" : "";
                Highlight(scroll: false);
                await ThumbnailsAsync(version);
            }
            catch (OperationCanceledException) when (version != revision) { return; }
            catch
            {
                if (version == revision && request == refresh)
                {
                    InvalidateCards(keepSelection: false);
                    Empty.Text = "Unable to refresh. Press F5 to retry.";
                }
                throw;
            }
        });
    }

    private void ShowNewer(object sender, RoutedEventArgs e) => Run(() => LoadAsync(keepSelection: true));

    // Reload after a change made here, keeping the selection where it was.
    private async Task ChangedAsync()
    {
        App.Refresh();
        await LoadAsync(keepSelection: true);
    }

    private void AddTab(string title, Pane next, string? label = null)
    {
        tabs.Add((next, label));
        bool active = next == pane && label == board;
        var button = new Button { Content = title, Foreground = active ? Gold : Muted };
        button.Click += (_, _) => Run(() => SwitchAsync(next, label));
        Tabs.Children.Add(button);
    }

    // Ctrl+PgUp and Ctrl+PgDn, wrapping around.
    private void StepTab(int delta)
    {
        if (tabs.Count == 0) return;
        int index = Math.Max(0, tabs.FindIndex(tab => tab.Pane == pane && tab.Board == board));
        var (next, label) = tabs[(index + delta + tabs.Count) % tabs.Count];
        Run(() => SwitchAsync(next, label));
    }

    private async Task SwitchAsync(Pane next, string? label)
    {
        if (next == Pane.Vault && vaultKey != null && !session.UseVault()) { LockVault(); return; }
        if (next == Pane.Vault && vaultKey == null && !await UnlockAsync()) return;
        CommitDelete();
        pane = next;
        board = label;
        query = "";
        Search.Clear();
        revealed.Clear();
        ShowSearch();
        await LoadAsync();
    }

    // The Vault and Activity have nothing to search; the Archive searches the archive.
    private void ShowSearch()
    {
        SearchBox.Visibility = Searchable ? Visibility.Visible : Visibility.Hidden;
        Hint.Text = pane == Pane.Archive ? "Search the archive, including image text" : "Search text, labels or image text";
        if (Searchable) Search.Focus();
        else Focus();
    }

    // One authentication per session: the key stays until Lock.
    private async Task<bool> UnlockAsync()
    {
        if (!App.VaultReady || App.Keys?.Vault is not { } wrapped)
        {
            Status.Text = App.Vault == VaultState.Unverified ? "Check Windows Hello again from Settings." :
                "The Sensitive Vault is unavailable. Check Problems in Settings.";
            return false;
        }
        EnsureExcluded();
        // Windows Hello owns a separate window. Keep processing focus
        // changes while the provider waits, then relock if focus was lost.
        int version = revision;
        var token = Session;
        IsEnabled = false;
        try
        {
            VaultKey key = await VaultLock.UnlockAsync(wrapped, this, token);
            try
            {
                IsEnabled = true;
                if (version != revision || !IsVisible || token.IsCancellationRequested || !Modal.Activate(this))
                    throw new OperationCanceledException();
                session.Unlock(token);
            }
            catch { key.Dispose(); throw; }
            vaultKey = key;
            lockTimer.Start();
            return true;
        }
        finally { IsEnabled = true; }
    }

    private Task LoadAsync() => LoadAsync(keepSelection: false);

    private Task LoadAsync(bool keepSelection) => ShelfView.LoadIfVisibleAsync(IsVisible, () => LoadVisibleAsync(keepSelection));

    private async Task LoadVisibleAsync(bool keepSelection)
    {
        int version = InvalidateCards(keepSelection);
        query = Search.Text;
        Newer.Visibility = Visibility.Collapsed;
        confirmUnrestorable = null;
        Empty.Text = "Loading…";
        try
        {
            if (App.Keys == null)
            {
                ShowBlocked();
                return;
            }
            var boards = await Core.CallAsync(new { op = "boards" });
            long vaultCount = (await Core.CallAsync(new { op = "vaultSummary" })).Number("count");
            if (version != revision) return;
            tabs.Clear();
            Tabs.Children.Clear();
            AddTab("All", Pane.All);
            AddTab("Pinned", Pane.Pinned);
            foreach (var name in boards.GetProperty("labels").EnumerateArray())
                if (name.GetString() is { Length: > 0 } label) AddTab(label, Pane.Board, label);
            AddTab("Staged", Pane.Staged);
            AddTab("Private", Pane.Private);
            AddTab(vaultCount > 0 ? $"Vault ({vaultCount})" : "Vault", Pane.Vault);
            AddTab("Archive", Pane.Archive);
            AddTab("Activity", Pane.Activity);
            if (pane is Pane.Pinned or Pane.Board) Tabs.Children.Add(PaneButton("＋ New prefill…", NewPrefillAsync));
            if (pane == Pane.Vault) Tabs.Children.Add(GenerateButton());
            if (pane == Pane.Activity) Tabs.Children.Add(PaneButton("Revoke agent access", RevokeAgentsAsync));

            var catchUp = CatchUp;
            var page = await ShelfPages.ReadAsync(FetchAsync, shelf.Items.Count, shelf.Selected, view.Token, Paged);
            if (version != revision) return;
            loading = catchUp;
            shelf.Reset(VisibleItems(page.Items));
            exhausted = page.Exhausted;
            cursor = shelf.Items.Count == page.Items.Count ? shelf.Before : page.Before;
            Render();
            view.Complete(version);
            Empty.Text = Shelf.Children.Count > 0 ? "" : pane == Pane.Archive && App.Preferences.Archive == null
                ? "The archive is off. Choose an archive folder in Settings › Storage."
                : query.Length > 0 ? "Nothing matches" : "No items here";
            Status.Text = pane == Pane.Archive && archiveState.Length > 0 ? archiveState : Hints();
            if (!keepSelection) Viewport.ScrollToLeftEnd();
            if (!keepSelection && pane == Pane.Vault && session.Generated is { } generated)
                shelf.Select(shelf.Items.ToList().FindIndex(item => item.Id == generated));
            Highlight(scroll: keepSelection || pane == Pane.Vault);
            if (refreshAfterLoad)
            {
                refreshAfterLoad = false;
                Refresh();
            }
            await ThumbnailsAsync(version);
        }
        catch (OperationCanceledException) when (version != revision) { return; }
        catch
        {
            if (version == revision)
            {
                InvalidateCards(keepSelection: false);
                Empty.Text = "Unable to load this view. Press F5 to retry.";
            }
            throw;
        }
    }

    private void Render()
    {
        EndDrag();
        previewRange = null;
        painted.Clear();
        revealed.Clear();
        Shelf.Children.Clear();
        for (int i = 0; i < shelf.Items.Count; i++) Shelf.Children.Add(Card(shelf.Items[i], i));
        PlaceLoading();
    }

    // Where the loading card belongs among these cards, or null when it is not shown.
    private int? LoadingAt(IReadOnlyList<ShelfItem> items, bool complete) =>
        ShowsLoading && loading != null ? ShelfList.LoadingIndex(items, loading, complete) : null;

    // Where the loading card is shown now: the number of cards before it.
    private int? LoadingShownAt => loadingCard != null && Shelf.Children.IndexOf(loadingCard) is int at and >= 0 ? at : null;

    // Put the loading card where it belongs among the rendered cards, or take it away.
    private void PlaceLoading()
    {
        if (loadingCard != null) Shelf.Children.Remove(loadingCard);
        loadingCard = null;
        if (LoadingAt(shelf.Items, exhausted) is not int at) return;
        // A card's size, so thumbnail ranges that count card widths stay about right.
        loadingCard = new Grid
        {
            Width = 222, Height = 158, Margin = new Thickness(0, 0, 10, 0), IsHitTestVisible = false,
            Children = { new TextBlock { Text = "Loading older items…", Foreground = Muted, FontSize = 15,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } }
        };
        Shelf.Children.Insert(at, loadingCard);
    }

    // Startup could not open the history: say why and offer the fix.
    private void ShowBlocked()
    {
        Tabs.Children.Clear();
        tabs.Clear();
        Shelf.Children.Clear();
        var problem = App.Problems.Current.FirstOrDefault(item => item.Key == App.StartupProblem);
        Empty.Text = problem?.Text ?? "The clipboard history is not open yet.";
        Status.Text = "";
        if (problem?.Action is not { } action) return;
        var fix = new Button { Content = action.Label, Foreground = Gold };
        fix.Click += async (_, _) =>
        {
            Dismiss();
            await App.Problems.RunAsync(problem);
        };
        Tabs.Children.Add(fix);
    }

    private Button PaneButton(string title, Func<Task> action)
    {
        var button = new Button { Content = title, Foreground = Gold };
        button.Click += (_, _) => Run(action);
        return button;
    }

    // Any length from 12 to 128, 24 by default; the new password is selected so Enter pastes it
    // and Ctrl+C copies it.
    private Button GenerateButton()
    {
        var generate = new Button { Content = "＋ Generate password", Foreground = Gold };
        generate.Click += (_, _) =>
        {
            if (!session.UseVault()) { LockVault(); return; }
            var token = Session;
            int version = revision;
            if (Dialogs.PasswordLength(this) is not { } length || version != revision) return;
            Run(async () =>
            {
                string id = (await Core.CallAsync(new { op = "generate", length }, token)).Text("id");
                token.ThrowIfCancellationRequested();
                if (revision != version || !session.UseVault(renew: false)) return;
                session.Generated = id;
                await LoadAsync(keepSelection: false);
                if (token.IsCancellationRequested || !IsVisible || pane != Pane.Vault) return;
                Status.Text = "Password generated. Enter pastes it and Ctrl+C copies it, as often as needed until the vault locks.";
            });
        };
        return generate;
    }

    private async Task NewPrefillAsync()
    {
        if (Dialogs.Prefill(this, board ?? "") is not { } form) return;
        var reply = await Core.CallAsync(new
        {
            op = "capture", kind = Draupnir.Content.Classify(form.Text), text = form.Text, source = "Draupnir",
            label = form.Label.Length > 0 ? form.Label : null, pinned = form.Pinned
        });
        await ChangedAsync();
        Status.Text = CardText.ClassNotice(reply.Text("class")) ?? "Saved.";
    }

    private async Task RevokeAgentsAsync()
    {
        int version = revision;
        await Core.CallAsync(new { op = "revokeGrants" }, Session);
        if (version != revision) { RefreshActivity(); return; }
        await LoadAsync(keepSelection: true);
        if (IsVisible && pane == Pane.Activity) Status.Text = "Agent access revoked. Shared clips and archive access ended.";
    }

    private string Hints() => pane switch
    {
        Pane.Vault => "Local only  •  Expires after 30 days  •  Enter pastes  •  Ctrl+C copies, clearing in 60 seconds",
        Pane.Private => "Possible secrets, kept on this computer only  •  Enter pastes  •  Ctrl+Y shows  •  Shift+F10 keeps or moves to the Vault",
        Pane.Pinned or Pane.Board => "Enter  Paste   Ctrl+1–9  Quick paste   Ctrl+C  Copy   Del  Delete   Ctrl+N  New prefill   Shift+F10  Actions",
        Pane.Archive => "Archived and active clips  •  Shift+F10 restores or deletes everywhere",
        Pane.Activity => "Agent slots, kept in memory only, and agent requests",
        _ => "← →  Select   Enter  Paste   Ctrl+1–9  Quick paste   Ctrl+C  Copy   Del  Delete   Ctrl+PgUp/PgDn  Tabs   Shift+F10  Actions"
    };

    private async Task<List<ShelfItem>> FetchAsync(object? before)
    {
        if (pane == Pane.Archive)
        {
            var found = await ArchiveClient.SearchAsync(query, ShelfList.PageSize, before);
            archiveState = found.Disconnected
                ? "Archive storage is not connected. Search still works; restoring waits until it is connected."
                : string.Join("  ", found.Problems.Select(problem => problem.Message));
            return found.Items;
        }
        if (Paged)
        {
            string name = pane switch
            {
                Pane.Pinned => "pinned", Pane.Staged => "staged", Pane.Private => "private", _ => "all"
            };
            var reply = await Core.CallAsync(new { op = "list", board = name, label = pane == Pane.Board ? board : null, query = query.Length > 0 ? query : null,
                limit = ShelfList.PageSize, before });
            return reply.GetProperty("items").EnumerateArray().Select(ShelfItem.From).ToList();
        }
        if (pane == Pane.Vault)
        {
            var rows = await Core.VaultAsync("vault", "", vaultKey ?? throw new InvalidOperationException("The vault is locked."), Session);
            return rows.GetProperty("items").EnumerateArray().Select(ShelfItem.From).ToList();
        }
        var slots = (await Core.CallAsync(new { op = "slots" })).GetProperty("items").EnumerateArray();
        var audit = (await Core.CallAsync(new { op = "audit" })).GetProperty("items").EnumerateArray();
        return [.. ShelfItem.Activity(slots, true), .. ShelfItem.Activity(audit, false)];
    }

    private async Task LoadMoreAsync()
    {
        if (!view.Ready || !Paged || exhausted || loadingMore || cursor == null) return;
        loadingMore = true;
        int version = revision;
        try
        {
            var page = await FetchAsync(cursor);
            if (version != revision) return;
            int start = shelf.Items.Count;
            var added = shelf.Append(VisibleItems(page));
            object? next = ShelfPages.Cursor(page);
            exhausted = page.Count < ShelfList.PageSize || Equals(cursor, next);
            cursor = next;
            for (int i = 0; i < added.Count; i++) Shelf.Children.Add(Card(added[i], start + i));
            // A loading card waiting for an older clip may belong among the new cards now.
            PlaceLoading();
            await ThumbnailsAsync(version);
        }
        finally { loadingMore = false; }
    }

    private void ViewportScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (view.Ready) Run(() => ThumbnailsAsync(revision));
        if (e.ExtentWidth > 0 && e.HorizontalOffset + e.ViewportWidth >= e.ExtentWidth - 600) Run(LoadMoreAsync);
    }

    private Border Card(ShelfItem item, int index)
    {
        var row = item.Row;
        string device = row.Text("device");
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(item.Created);
        string time = age.TotalDays >= 1 ? $"{(int)age.TotalDays}d" : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h" :
            age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m" : "now";
        string hint = Pastes && index < 9 ? $"Ctrl+{index + 1}" : "";
        var layout = new DockPanel();
        void Line(string text, Dock dock, Brush brush)
        {
            var line = new TextBlock { Text = text, Foreground = brush, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            DockPanel.SetDock(line, dock);
            layout.Children.Add(line);
        }
        Line($"●  {device}  {row.Text("source")}  {row.Text("agent")}  ·  {time}", Dock.Top, DeviceBrush(device));
        Line($"{hint}   {(row.Flag("pinned") ? "★ " : "")}{row.Text("label")}  {row.Text("kind")}", Dock.Bottom, Muted);
        if (row.Text("purpose") is { Length: > 0 } purpose) Line(purpose, Dock.Bottom, Gold);
        layout.Children.Add(Body(item));
        var card = new Border { Width = 222, Height = 158, Background = new SolidColorBrush(Color.FromRgb(32, 45, 67)),
            BorderThickness = new Thickness(2), Padding = new Thickness(12), Margin = new Thickness(0, 0, 10, 0),
            CornerRadius = new CornerRadius(12), Child = layout, Tag = item.Id };
        int version = revision;
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (!Current(item, version)) return;
            SelectId(item.Id);
            if (e.ClickCount == 2 && Pastes) Run(() => PasteAsync(item));
            else if (item.CanEdit(pane) && CaptureMouse())
                drag = (new LabelDrag(item.Id), e.GetPosition(this), version);
        };
        card.MouseRightButtonDown += (_, _) => { if (Current(item, version)) SelectId(item.Id); };
        // Built when opened, so a page does not allocate 40 menus and its labels are current.
        if (pane != Pane.Activity) card.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            if (Current(item, version)) ShowActions(card, item, PlacementMode.MousePoint);
        };
        return card;
    }

    // Mouse capture keeps the entire gesture in this window. In particular,
    // a release outside the shelf cannot give another application any data.
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (drag is not { } source) return;
        if (e.LeftButton != MouseButtonState.Pressed || source.Version != revision) { EndDrag(); return; }
        var delta = e.GetPosition(this) - source.Start;
        if (!DragBadge.IsVisible && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var point = e.GetPosition((Canvas)DragBadge.Parent);
        Canvas.SetLeft(DragBadge, point.X + 10);
        Canvas.SetTop(DragBadge, point.Y + 6);
        DragBadge.Visibility = Visibility.Visible;
        var target = DropAt(e.GetPosition(this))?.Button;
        if (target == dropTarget) return;
        dropTarget?.ClearValue(BackgroundProperty);
        dropTarget = target;
        if (target != null) target.Background = Brushes.DarkSlateBlue;
    }

    private (Button Button, object Edit, string Label)? DropAt(Point point)
    {
        if (drag is not { } source || shelf.Selected is not { } item || !Current(item, source.Version) ||
            InputHitTest(point) is not DependencyObject hit) return null;
        for (int i = 0; i < tabs.Count; i++)
        {
            var (target, label) = tabs[i];
            if (label == null || Tabs.Children[i] is not Button button || !(button == hit || button.IsAncestorOf(hit))) continue;
            if (source.Payload.Request(item, target, label) is { } edit) return (button, edit, label);
        }
        return null;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (drag == null) return;
        var drop = DragBadge.IsVisible ? DropAt(e.GetPosition(this)) : null;
        EndDrag();
        if (drop is { } result) Run(() => EditAsync(result.Edit, result.Label));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (e.OriginalSource == this) EndDrag();
    }

    private void EndDrag()
    {
        if (drag == null) return;
        drag = null;
        dropTarget?.ClearValue(BackgroundProperty);
        dropTarget = null;
        DragBadge.Visibility = Visibility.Collapsed;
        ReleaseMouseCapture();
    }

    private Brush DeviceBrush(string device)
    {
        if (deviceColors.TryGetValue(device, out var brush)) return brush;
        var (red, green, blue) = CardText.DeviceColor(device);
        brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return deviceColors[device] = brush;
    }

    private UIElement Body(ShelfItem item)
    {
        var row = item.Row;
        if (pane == Pane.Vault) return BodyText(CardText.VaultCard(row.Text("kind")));
        if (pane == Pane.Activity)
            return BodyText(item.Id.StartsWith("slot:", StringComparison.Ordinal)
                ? $"Slot {row.Text("name")}\n{row.Number("bytes")} bytes"
                : $"{row.Text("op")}  ·  {CardText.Outcome(row)}\n{row.Text("item")}");
        if (row.Flag("private")) return BodyText(CardText.PrivateMask(row.Text("kind"), row.Text("text")));
        if (!CardText.IsImage(row.Text("kind"))) return BodyText(row.Text("text"));
        return BodyText("Image");
    }

    private static TextBlock BodyText(string text) => new()
    {
        Text = text, Margin = new Thickness(0, 7, 0, 6), FontSize = 15, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private void SetBody(string id, UIElement body)
    {
        foreach (var card in Cards)
        {
            if ((string)card.Tag != id) continue;
            var layout = (DockPanel)card.Child;
            layout.Children.RemoveAt(layout.Children.Count - 1);
            layout.Children.Add(body);
            return;
        }
    }

    // Keep decoded images only around the viewport. The cache and the visual
    // tree are bounded independently. A later view retries transient failures.
    private async Task ThumbnailsAsync(int version)
    {
        if (!view.Ready || version != revision || pane is Pane.Vault or Pane.Archive or Pane.Activity) return;
        const double stride = 232; // card width and right margin
        int start = Math.Max(0, (int)(Viewport.HorizontalOffset / stride) - 2);
        int end = Math.Min(shelf.Items.Count, start + Math.Min(24, (int)Math.Ceiling(Width / stride) + 5));
        var range = (version, start, end);
        if (range == previewRange) return;
        previewRange = range;
        var visible = shelf.Items.Skip(start).Take(end - start).ToList();
        foreach (var item in shelf.Items.Where(item => revealed.Contains(item.Id) && !visible.Contains(item)))
        {
            revealed.Remove(item.Id);
            SetBody(item.Id, Body(item));
        }
        foreach (string id in painted.Where(id => visible.All(item => item.Id != id)).ToList())
        {
            painted.Remove(id);
            SetBody(id, BodyText("Image"));
        }
        var token = view.Token;
        foreach (var item in visible)
        {
            if (previewRange != range || token.IsCancellationRequested) return;
            if (!CardText.IsImage(item.Row.Text("kind")) || item.Row.Flag("private") || painted.Contains(item.Id)) continue;
            try
            {
                async Task<bool> Private() => (await Core.CallAsync(new { op = "privacy", id = item.Id }, token)).GetProperty("private").GetBoolean();
                async Task<BitmapSource?> Fetch()
                {
                    if (!item.Row.Flag("thumb"))
                    {
                        byte[]? preview = await CreatePreviewAsync(item.Id, token);
                        if (preview == null || await Private()) return null;
                        return Decode(preview);
                    }
                    var result = await Core.CallAsync(new { op = "thumbnail", id = item.Id }, token);
                    return result.GetProperty("private").GetBoolean() ? null : Decode(result.GetProperty("data").GetBytesFromBase64());
                }
                var image = await thumbnails.ReadAsync(item.Id, Private, Fetch, token);
                if (previewRange != range || !Current(item, version)) return;
                if (image == null) { SetBody(item.Id, BodyText("Preview unavailable")); continue; }
                painted.Add(item.Id);
                SetBody(item.Id, new Image { Source = image, Stretch = Stretch.Uniform });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is CoreException or IOException or InvalidDataException or NotSupportedException or FileFormatException)
            {
                if (version != revision) return;
                SetBody(item.Id, BodyText("Preview unavailable"));
                Status.Text = "A preview could not be shown. Press F5 to retry. " + ex.Message;
            }
        }
    }

    private static async Task<byte[]?> CreatePreviewAsync(string id, CancellationToken token)
    {
        var item = (await Core.CallAsync(new { op = "get", id }, token)).GetProperty("item");
        if (item.GetProperty("private").GetBoolean()) return null;
        var preview = await ShelfView.PreviewAsync(Draupnir.Content.FromItem(item),
            image => ImageWorker.PreviewAsync(image, DesktopIO.WorkerFailed, token));
        if (preview != null) await Core.CallAsync(new { op = "setThumbnail", id, data = preview }, token);
        return preview;
    }

    private static BitmapImage Decode(byte[] data)
    {
        if (ImageHeader.Size(data) is not var (width, height)) throw new InvalidDataException("The preview is not a PNG or JPEG image.");
        if (width > MaxThumbnailSide || height > MaxThumbnailSide) throw new InvalidDataException("The preview is larger than 512 pixels.");
        using var stream = new MemoryStream(data);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void ShowActions(Border card, ShelfItem item, PlacementMode placement)
    {
        var menu = Actions(item);
        menu.PlacementTarget = card;
        menu.Placement = placement;
        menu.IsOpen = true;
    }

    private ContextMenu Actions(ShelfItem item)
    {
        int version = revision;
        var menu = new ContextMenu();
        var row = item.Row;
        string id = item.Id;
        void Add(string title, Func<Task> command, string keys = "")
        {
            var entry = new MenuItem { Header = title, InputGestureText = keys };
            entry.Click += (_, _) =>
            {
                if (!Current(item, version)) return;
                Run(command);
            };
            menu.Items.Add(entry);
        }
        if (pane == Pane.Archive)
        {
            Add("Restore to history", () => RestoreAsync(item));
            Add("Delete everywhere…", () => DeleteArchivedAsync(item), "Del");
            return menu;
        }
        Add("Paste here", () => PasteAsync(item), "Enter");
        if (pane == Pane.Vault)
        {
            Add("Copy, clearing in 60 seconds", () => CopyAsync(item), "Ctrl+C");
            if (row.Text("kind") != "password") Add("Not a secret: move to history", () => RescueAsync(id));
            Add("Delete", () => DeleteAsync(item), "Del");
            return menu;
        }
        if (row.Flag("private"))
        {
            Add("Copy, clearing in 60 seconds", () => CopyAsync(item), "Ctrl+C");
            Add(revealed.Contains(id) ? "Hide" : "Show", () => ToggleRevealAsync(item), "Ctrl+Y");
            Add("Not a secret…", () => DeclassifyAsync(id));
            Add("Move to Vault", () => MoveToVaultAsync(id));
            Add("Delete", () => DeleteAsync(item), "Del");
            return menu;
        }
        Add("Paste literal plain text", () => PasteAsync(item, "plain"));
        Add("Strip markup and paste", () => PasteAsync(item, "strip"));
        Add("Copy", () => CopyAsync(item), "Ctrl+C");
        if (item.CanEdit(pane)) Add("Pin or label…", () => PinOrLabelAsync(item));
        if (row.Flag("grantable")) Add("Send to agent", () => SendToAgentAsync(id));
        Add("Delete", () => DeleteAsync(item), "Del");
        return menu;
    }

    private async Task PinOrLabelAsync(ShelfItem item)
    {
        if (Dialogs.PinOrLabel(this, item.Row.Text("label"), item.Row.Flag("pinned")) is not { } choice) return;
        await EditAsync(item.Edit(choice.Pinned, choice.Label));
    }

    private async Task EditAsync(object request, string? droppedLabel = null)
    {
        await Core.CallAsync(request);
        await ChangedAsync();
        if (droppedLabel != null && view.Ready) Status.Text = $"Labelled “{droppedLabel}”";
    }

    // No confirmation; the answer shows inline.
    private async Task SendToAgentAsync(string id)
    {
        try { await Core.CallAsync(new { op = "grant", id }, Session); }
        catch (CoreException ex) when (ex.Code == CoreCode.Refused)
        {
            Status.Text = "This clip looks like a secret, so agents cannot be given it.";
            return;
        }
        RefreshActivity();
        Status.Text = "Agents can read this clip for the next 15 minutes.";
    }

    // Delete without asking, with Undo for five seconds. Closing the drawer, switching tabs or
    // another delete makes it final at once.
    private async Task DeleteAsync(ShelfItem item)
    {
        int version = revision;
        confirmUnrestorable = null;
        if (!Current(item, version) || App.Deletions.Hidden(item.Id)) return;
        if (pane != Pane.Vault)
        {
            var current = await Core.CallAsync(new { op = "privacy", id = item.Id }, view.Token);
            if (!Current(item, version) || App.Deletions.Hidden(item.Id)) return;
            if (current.GetProperty("private").GetBoolean() != item.Row.Flag("private")) { Refresh(); return; }
        }
        else if (!session.UseVault()) { LockVault(); return; }
        CommitDelete();
        App.Deletions.Stage(new(item.Id, pane == Pane.Vault ? "forget" : "delete"));
        shelf.Remove(item.Id);
        Render();
        Highlight(scroll: true);
        Empty.Text = Shelf.Children.Count == 0 ? "No items here" : "";
        Run(() => ThumbnailsAsync(revision));
        Status.Text = "Undo for 5 seconds. Closing, switching tabs or deleting another item commits now.";
        Undo.Visibility = Visibility.Visible;
        undoTimer.Start();
    }

    private void CommitDelete()
    {
        undoTimer.Stop();
        Undo.Visibility = Visibility.Collapsed;
        if (App.Deletions.Pending is not { } item) return;
        var task = App.Deletions.Commit();
        int version = revision;
        Run(async () =>
        {
            bool success = await task;
            if (success) App.Refresh();
            else
            {
                if (version == revision && IsVisible) await RestoreSelectionAsync(item.Id);
                else Refresh();
                Tell("Delete failed. Check Problems in Settings.");
            }
        });
    }

    private async Task RestoreSelectionAsync(string id)
    {
        await LoadAsync(keepSelection: true);
        if (view.Ready && shelf.Items.Any(item => item.Id == id)) SelectId(id);
    }

    private void UndoDelete()
    {
        undoTimer.Stop();
        Undo.Visibility = Visibility.Collapsed;
        if (App.Deletions.Undo() is not { } item) return;
        Run(async () =>
        {
            await RestoreSelectionAsync(item.Id);
            Status.Text = "Kept.";
        });
    }

    private void UndoClicked(object sender, RoutedEventArgs e) => UndoDelete();

    private async Task RestoreAsync(ShelfItem item)
    {
        string verdict;
        try { verdict = await ArchiveClient.RestoreAsync(item.Id); }
        catch (CoreException ex) when (ex.Code == CoreCode.StorageUnavailable)
        {
            Status.Text = "Archive storage is not connected. Connect it, then restore again.";
            return;
        }
        App.Refresh();
        Status.Text = CardText.ClassNotice(verdict) is { } notice ? "Restored. " + notice : "Restored to All.";
    }

    private async Task DeleteArchivedAsync(ShelfItem item)
    {
        int version = revision;
        var token = Session;
        var time = DateTimeOffset.FromUnixTimeSeconds(item.Created).LocalDateTime;
        if (!Current(item, version) || !Dialogs.Confirm(this,
            $"Permanently delete this {item.Row.Text("kind")} clip from {item.Row.Text("source")} on {item.Row.Text("device")} ({time:g})?\n\n" +
            $"Clip ID {item.Id}\n\nThis permanently removes the archive and active history entry for this ID and sends the deletion to every synced device. Separately restored copies have their own IDs and remain.",
            "Delete everywhere", "Cancel")) return;
        if (token.IsCancellationRequested || !Current(item, version)) return;
        var deletion = App.Deletions.Now(new(item.Id, "archiveDelete"));
        shelf.Remove(item.Id);
        Render();
        bool success = await deletion;
        App.Refresh();
        if (version == revision && IsVisible)
        {
            if (success) await LoadAsync(keepSelection: true);
            else await RestoreSelectionAsync(item.Id);
        }
        if (!success) Tell("Delete failed. Check Problems in Settings.");
    }

    private Task ToggleRevealAsync(ShelfItem item) => revealed.Contains(item.Id) ? HideAsync(item) : RevealAsync(item);

    private async Task RevealAsync(ShelfItem item)
    {
        EnsureExcluded();
        int version = revision;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Session, view.Token);
        var full = (await Core.CallAsync(new { op = "get", id = item.Id }, request.Token)).GetProperty("item");
        if (!full.GetProperty("private").GetBoolean()) { Refresh(); return; }
        UIElement body;
        if (CardText.IsImage(full.Text("kind")))
        {
            var data = await ShelfView.PreviewAsync(Draupnir.Content.FromItem(full),
                image => ImageWorker.PreviewAsync(image, DesktopIO.WorkerFailed, request.Token));
            if (data == null) throw new InvalidDataException("A protected preview could not be prepared.");
            try { body = new Image { Source = Decode(data), Stretch = Stretch.Uniform }; }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(data); }
        }
        else body = BodyText(full.Text("text"));
        if (!Current(item, version) || !Modal.Foreground(this) || request.IsCancellationRequested) return;
        EnsureExcluded();
        revealed.Add(item.Id);
        SetBody(item.Id, body);
    }

    private Task HideAsync(ShelfItem item)
    {
        revealed.Remove(item.Id);
        SetBody(item.Id, Body(item));
        return Task.CompletedTask;
    }

    private async Task DeclassifyAsync(string id)
    {
        var token = Session;
        if (!Dialogs.Confirm(this, "Keep this as ordinary history? It syncs to your other devices. Agents can read it only if you send it to them.")) return;
        await Core.CallAsync(new { op = "declassify", id }, token);
        await ChangedAsync();
    }

    private async Task MoveToVaultAsync(string id)
    {
        if (!App.VaultReady) throw new InvalidOperationException("The Sensitive Vault is unavailable. Check Problems in Settings.");
        var moved = await Core.CallAsync(new { op = "vaultMove", id }, Session);
        App.Problems.Cleanup("vaultMove", moved.Problems());
        await ChangedAsync();
        Status.Text = "Moved to the Sensitive Vault.";
    }

    private async Task RescueAsync(string id)
    {
        if (!session.UseVault()) { LockVault(); return; }
        var token = Session;
        if (!Dialogs.Confirm(this, "Move this item to ordinary history, including any enabled sync and agent access?")) return;
        var key = vaultKey ?? throw new InvalidOperationException("The vault is locked. Open the Vault tab again.");
        await Core.VaultAsync("rescue", id, key, token);
        await ChangedAsync();
    }

    // The clip's content and whether it must stay out of clipboard history and screen readers.
    private async Task<(Content Content, bool Concealed)> FetchContentAsync(ShelfItem item, string mode, CancellationToken token)
    {
        if (!Current(item, revision)) throw new OperationCanceledException();
        if (pane == Pane.Vault)
        {
            if (!session.UseVault()) { LockVault(); throw new OperationCanceledException(); }
            var key = vaultKey ?? throw new InvalidOperationException("The vault is locked. Open the Vault tab again.");
            return (Draupnir.Content.FromItem((await Core.VaultAsync("reveal", item.Id, key, token)).GetProperty("item")), true);
        }
        var reply = await Core.CallAsync(new { op = "get", id = item.Id, mode }, token);
        var current = reply.GetProperty("item");
        if (current.Text("id") != item.Id) throw new InvalidDataException("This clip changed. Refresh the shelf.");
        return (Draupnir.Content.FromItem(current), current.GetProperty("private").GetBoolean() || item.Row.Flag("private"));
    }

    internal DesktopIO Desktop => io ?? throw new InvalidOperationException("Clipboard access is not running.");

    private async Task CopyAsync(ShelfItem item)
    {
        if (copying || pasting || !Current(item, revision)) return;
        copying = true;
        confirmUnrestorable = null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Session, view.Token);
        try
        {
            var (content, concealed) = await FetchContentAsync(item, "original", request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (concealed) await Desktop.CopyConcealedAsync(content, request.Token);
            else await Desktop.CopyAsync(content, request.Token);
            if (!request.IsCancellationRequested) Dismiss();
            App.Notice(concealed ? "Copied. It clears from the clipboard in 60 seconds." : "Copied.");
        }
        finally { copying = false; }
    }

    private async Task PasteAsync(ShelfItem item, string mode = "original")
    {
        if (pasting || copying || !Pastes || !Current(item, revision)) return;
        SelectId(item.Id);
        pasting = true;
        try
        {
            int version = revision;
            var displayed = confirmUnrestorable;
            bool StillShown() => displayed is { } shown && displayed == confirmUnrestorable &&
                Status.IsVisible && Status.Text == shown.Warning;
            var intent = Desktop.Intent();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(intent.Session, Session);
            intent = intent with { Session = request.Token };
            var (content, concealed) = await FetchContentAsync(item, mode, request.Token);
            if (version != revision || request.IsCancellationRequested) return;
            var choice = new UnrestorableChoice(item.Id, mode, target?.Id ?? "", target?.Pid ?? 0,
                target?.Started ?? 0, intent.Generation, intent.Sequence, concealed, version);
            (uint Sequence, string Reason)? consent = displayed is { } shown && StillShown() &&
                choice.Consent(shown.Choice) is uint sequence ? (sequence, shown.Reason) : null;
            if (consent == null) confirmUnrestorable = null;
            try
            {
                await Desktop.PasteAsync(target, content, concealed, consent, intent, () =>
                {
                    if (!Current(item, version) || shelf.SelectedId != item.Id || !Modal.Foreground(this) ||
                        (consent != null && !StillShown()))
                        throw new PasteRefusedException(PasteRefusal.TargetChanged, "The shelf changed during paste preparation.");
                    Dismiss();
                });
            }
            catch (PasteRefusedException ex) when (ex.Reason == PasteRefusal.Unrestorable && IsVisible)
            {
                if (!Current(item, version) || request.IsCancellationRequested || shelf.SelectedId != item.Id) return;
                string repeat = mode switch { "plain" => "Repeat Paste literal plain text", "strip" => "Repeat Strip markup and paste", _ => "Press Enter again" };
                string warning = $"This will erase the previous clipboard. {repeat} for this card in {target?.Name}. " +
                    (concealed ? "Protected content will be cleared. " : "The pasted clip will stay on the clipboard. ") + ex.Message;
                Status.Text = warning;
                confirmUnrestorable = (choice with { Sequence = ex.Sequence }, ex.Message, warning);
                // Do not accept a queued repeat before WPF can render the warning.
                await Dispatcher.Yield(DispatcherPriority.Background);
            }
            catch (PasteRefusedException ex)
            {
                confirmUnrestorable = null;
                App.Notice(ex.Message + (ex.CleanupFailed ? " Check the clipboard before pasting again." : " Use Copy on the shelf to copy explicitly."));
            }
        }
        finally
        {
            pasting = false;
            if (openAfterPaste)
            {
                openAfterPaste = false;
                if (!IsVisible || Modal.Active) Toggle();
                else if (!Modal.Foreground(this)) Run(OpenAsync);
                else App.Overlay.ClearShelf();
            }
        }
    }

    private void SelectId(string id)
    {
        if (shelf.SelectedId != id) confirmUnrestorable = null;
        shelf.Select(shelf.Items.ToList().FindIndex(item => item.Id == id));
        Highlight(scroll: false);
    }

    private void Highlight(bool scroll)
    {
        foreach (var card in Cards)
        {
            bool selected = (string)card.Tag == shelf.SelectedId;
            card.BorderBrush = selected ? Gold : Brushes.Transparent;
            if (selected && scroll) card.BringIntoView();
        }
    }

    private void Step(int delta)
    {
        if (!view.Ready || shelf.Items.Count == 0) return;
        confirmUnrestorable = null;
        shelf.Select(shelf.SelectedIndex + delta);
        Highlight(scroll: true);
        if (shelf.SelectedIndex >= shelf.Items.Count - 3) Run(LoadMoreAsync);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        // F10 and Alt combinations arrive as system keys.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (drag != null)
        {
            if (key == Key.Escape) EndDrag();
            e.Handled = true;
            return;
        }
        var modifiers = Keyboard.Modifiers;
        bool control = modifiers == ModifierKeys.Control;
        // Keys the search box needs while it holds text or a selection.
        bool editing = Search.IsKeyboardFocusWithin && Search.Text.Length > 0;
        var selected = view.Ready ? shelf.Selected : null;
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        if (e.IsRepeat && (key == Key.Enter || (control && key is >= Key.D1 and <= Key.D9))) { e.Handled = true; return; }
        if (key is Key.Delete && e.IsRepeat && !editing) { e.Handled = true; return; }
        if (key == Key.Escape) Dismiss();
        else if (key == Key.F5 || (key == Key.R && control)) Run(() => LoadAsync(keepSelection: true));
        else if (key is Key.PageUp or Key.PageDown && control) StepTab(key == Key.PageDown ? 1 : -1);
        else if (key == Key.Z && control && App.Deletions.Pending != null &&
            ShelfView.HandlesUndo(Search.IsKeyboardFocusWithin, editing || Search.CanUndo)) UndoDelete();
        else if (Keyboard.FocusedElement is ButtonBase && key == Key.Enter) return;
        else if (key is Key.Left or Key.Right && !editing && modifiers == ModifierKeys.None) Step(key == Key.Right ? 1 : -1);
        else if (key == Key.Enter && Pastes && selected != null) Run(() => PasteAsync(selected));
        else if (key is >= Key.D1 and <= Key.D9 && control && Pastes && shelf.Shortcut(key - Key.D0) is { } quick) Run(() => PasteAsync(quick));
        else if (key == Key.C && control && Pastes && selected != null && !(Search.IsKeyboardFocusWithin && Search.SelectionLength > 0))
            Run(() => CopyAsync(selected));
        else if (key == Key.Y && control && !editing && selected != null && selected.Row.Flag("private")) Run(() => ToggleRevealAsync(selected));
        else if (key == Key.N && control && pane is Pane.Pinned or Pane.Board) Run(NewPrefillAsync);
        else if (key == Key.Delete && modifiers == ModifierKeys.None && ShelfView.HandlesDelete(editing, e.IsRepeat) && pane != Pane.Activity && selected != null)
            Run(() => pane == Pane.Archive ? DeleteArchivedAsync(selected) : DeleteAsync(selected));
        else if ((key == Key.Apps || (key == Key.F10 && modifiers == ModifierKeys.Shift)) && pane != Pane.Activity && selected != null &&
            Cards.FirstOrDefault(card => (string)card.Tag == selected.Id) is { } card)
            ShowActions(card, selected, PlacementMode.Bottom);
        else return;
        e.Handled = true;
    }

    private void Scroll(object sender, MouseWheelEventArgs e)
    {
        var scroll = (ScrollViewer)sender;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }

    [DllImport("user32", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
