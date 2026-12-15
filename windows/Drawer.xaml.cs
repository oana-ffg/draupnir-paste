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
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Draupnir;

internal partial class Drawer : Window
{
    private enum Pane { History, Pinned, Staged, Board, Private, Vault, Slots, Activity }
    private const string HotkeyProblem = "hotkey", OldHotkeyProblem = "hotkey-old", DesktopProblem = "desktop";
    private const int MaxThumbnailSide = 512;
    private static readonly Brush[] Dots = [Brushes.SkyBlue, Brushes.MediumAquamarine, Brushes.Plum, Brushes.SandyBrown, Brushes.LightPink];
    private readonly ShelfList shelf = new();
    private readonly Dictionary<string, BitmapSource> thumbnails = [];
    private readonly HashSet<string> previewFailures = [];
    private readonly DispatcherTimer lockTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly nint handle;
    private readonly Shortcut shortcut;
    private readonly ForegroundTracker? foreground;
    private DesktopIO? io;
    private int revision;
    private string? board, confirmUnrestorable;
    private string query = "";
    private Pane pane;
    private VaultKey? vaultKey;
    private WindowTarget? target;
    private bool pasting, openAfterPaste, loadingMore, exhausted, excluded;
    private Brush Gold => (Brush)Resources["Gold"];
    private Brush Muted => (Brush)Resources["Muted"];
    private bool Paged => pane is Pane.History or Pane.Pinned or Pane.Staged or Pane.Board or Pane.Private;
    private bool Actionable => pane is not (Pane.Activity or Pane.Slots);

    internal Drawer()
    {
        InitializeComponent();
        handle = new WindowInteropHelper(this).EnsureHandle();
        shortcut = new(handle);
        HwndSource.FromHwnd(handle).AddHook(HostMessage);
        try { foreground = new ForegroundTracker(); }
        catch (Win32Exception ex)
        {
            App.Problems.Report("foreground", CoreCode.Error,
                "A shelf opened from the tray icon cannot tell which window to paste into. " + ex.Message, App.Problems.Dismiss("foreground"));
        }
        lockTimer.Tick += (_, _) => Dismiss();
        Modal.Changed += PauseLockTimer;
        Deactivated += (_, _) => { if (!Modal.Active) Dismiss(); };
    }

    // The hotkey always does something visible: it raises an open dialog, explains a pending
    // Windows Security prompt, opens the shelf once a paste finishes, or toggles the shelf.
    private nint HostMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0312) return 0; // WM_HOTKEY
        handled = true;
        if (Modal.BringForward()) return 0;
        if (Modal.PromptOpen) App.Notice("Finish the Windows Security prompt first.");
        else if (pasting) openAfterPaste = true;
        else Toggle();
        return 0;
    }

    internal void RegisterShortcut()
    {
        try { ChangeShortcut(App.Preferences.Shortcut); }
        catch (Exception ex) when (ex is Win32Exception or FormatException)
        {
            App.Problems.Report(HotkeyProblem, ProblemCode.HotkeyUnavailable,
                $"The shortcut {App.Preferences.Shortcut} does not work ({ex.Message}). Choose another one in Settings, or open the shelf from the tray icon.",
                new("Open Settings", () =>
                {
                    Settings();
                    return Task.CompletedTask;
                }));
        }
    }

    // Switch the hotkey. Throws when Windows refuses the new one; the current one then stays.
    internal void ChangeShortcut(string value)
    {
        bool released = shortcut.Register(value);
        App.Problems.Clear(HotkeyProblem);
        if (!released)
            App.Problems.Report(OldHotkeyProblem, CoreCode.Error, "The previous shortcut could not be released and opens the shelf until Draupnir restarts.",
                App.Problems.Dismiss(OldHotkeyProblem));
    }

    // Start capture, paste and the agent endpoint. A failure stays listed with a way to retry.
    internal void Start()
    {
        try
        {
            io = new DesktopIO();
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
        Lock();
        io?.Dispose();
        io = null;
        if (!shortcut.Release())
            App.Problems.Report(OldHotkeyProblem, CoreCode.Error, "The shortcut could not be released.", App.Problems.Dismiss(OldHotkeyProblem));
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

    internal void Toggle()
    {
        if (IsVisible) Dismiss();
        else Run(OpenAsync);
    }

    internal async Task OpenAsync()
    {
        target = PasteTarget();
        pane = Pane.History;
        board = null;
        query = "";
        Search.Clear();
        Capture.Content = App.Preferences.Paused ? "Resume" : "Pause";
        var (work, scale) = DrawerPlacement.PointerMonitor();
        var bounds = DrawerPlacement.Bounds(work, scale);
        Width = DrawerPlacement.Width(work, scale);
        Height = DrawerPlacement.Height;
        Place(bounds);
        Show();
        // The first show and a move to a monitor with another scale can resize the window.
        Place(bounds);
        Activate();
        Search.Focus();
        App.RequestSync(SyncTrigger.Now);
        await LoadAsync();
    }

    // Null when no window can be verified; a paste then falls back to Copy and says so.
    private WindowTarget? PasteTarget() => foreground != null ? foreground.Target() : WindowTarget.Foreground();

    private void Place(PixelRect bounds)
    {
        const uint NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
        if (!SetWindowPos(handle, -1, bounds.Left, bounds.Top, bounds.Width, bounds.Height, NoActivate | NoOwnerZOrder)) // HWND_TOPMOST
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private void Lock()
    {
        lockTimer.Stop();
        vaultKey?.Dispose();
        vaultKey = null;
        if (!excluded) return;
        excluded = false;
        try { Dialogs.Protect(handle, false); }
        catch (InvalidOperationException ex)
        {
            App.Problems.Report("capture-exclusion", CoreCode.Error, "The shelf stays hidden from screenshots. " + ex.Message,
                App.Problems.Dismiss("capture-exclusion"));
        }
    }

    // While a dialog or Windows Security prompt is open, the vault stays unlocked.
    private void PauseLockTimer()
    {
        if (vaultKey == null) return;
        lockTimer.Stop();
        if (!Modal.Active) lockTimer.Start();
    }

    internal void Dismiss()
    {
        revision++;
        Lock();
        Hide();
        shelf.Clear();
        thumbnails.Clear();
        Shelf.Children.Clear();
        Tabs.Children.Clear();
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
        bool paused = !App.Preferences.Paused;
        App.Save(App.Preferences with { Paused = paused });
        Capture.Content = paused ? "Resume" : "Pause";
        Tell(paused ? "Clipboard capture paused." : "Clipboard capture resumed.");
        return Task.CompletedTask;
    });

    internal void Settings()
    {
        Dismiss();
        SettingsWindow.Open(this, io);
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => Settings();
    private void TogglePause(object sender, RoutedEventArgs e) => Pause();

    private void DeleteLast(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var list = (await Core.CallAsync(new { op = "list", limit = 1 })).GetProperty("items");
        if (list.GetArrayLength() == 0) return;
        var row = list[0];
        if (!Dialogs.Confirm(this, $"Delete the newest {row.Text("kind")} item from {row.Text("source")}?")) return;
        await Core.CallAsync(new { op = "delete", id = row.Text("id") });
        await ChangedAsync();
    });

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        if (!IsVisible || Search.Text == query) return;
        Run(async () =>
        {
            int version = ++revision;
            await Task.Delay(100);
            if (version == revision) await LoadAsync();
        });
    }

    // The history changed. An open shelf never reorders under the person; it offers the new clips.
    internal void Refresh()
    {
        if (!IsVisible || !Paged || App.Keys == null) return;
        Run(async () =>
        {
            int version = revision;
            var fresh = await FetchAsync(null);
            if (version != revision) return;
            int count = shelf.NewerCount(fresh);
            if (count == 0) return;
            Newer.Content = count >= ShelfList.PageSize ? $"↑ {count}+ new  ·  F5" : $"↑ {count} new  ·  F5";
            Newer.Visibility = Visibility.Visible;
        });
    }

    private void ShowNewer(object sender, RoutedEventArgs e) => Run(() => LoadAsync(keepSelection: true));

    // Reload after a change made here, keeping the selection where it was.
    private async Task ChangedAsync()
    {
        App.Refresh();
        await LoadAsync(keepSelection: true);
    }

    private void Tab(string title, Pane next, string? label = null)
    {
        bool active = next == pane && label == board;
        var button = new Button { Content = title, Foreground = active ? Gold : Muted };
        button.Click += (_, _) => Run(() => SwitchAsync(next, label));
        Tabs.Children.Add(button);
    }

    private async Task SwitchAsync(Pane next, string? label)
    {
        if (next == Pane.Vault && vaultKey == null && !await UnlockAsync()) return;
        if (next != Pane.Vault) Lock();
        pane = next;
        board = label;
        query = "";
        Search.Clear();
        Search.Focus();
        await LoadAsync();
    }

    private async Task<bool> UnlockAsync()
    {
        if (!App.VaultReady || App.Keys?.Vault is not { } wrapped)
        {
            Status.Text = "The Sensitive Vault is not set up. Set it up from the tray menu or Settings.";
            return false;
        }
        Dialogs.Protect(handle);
        excluded = true;
        // Windows Hello owns a separate window. Keep processing focus
        // changes while the provider waits, then relock if focus was lost.
        IsEnabled = false;
        try
        {
            var key = await VaultLock.UnlockAsync(wrapped, this);
            if (!IsVisible || (!IsActive && !Activate()))
            {
                key.Dispose();
                Dismiss();
                App.Notice("The vault locked again because the shelf lost focus while unlocking.");
                return false;
            }
            vaultKey = key;
            lockTimer.Start();
            return true;
        }
        finally { IsEnabled = true; }
    }

    private async Task LoadAsync() => await LoadAsync(keepSelection: false);

    private async Task LoadAsync(bool keepSelection)
    {
        int version = ++revision;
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
            Tabs.Children.Clear();
            Tab("History", Pane.History);
            Tab("Pinned", Pane.Pinned);
            Tab("Staged", Pane.Staged);
            foreach (var name in boards.GetProperty("labels").EnumerateArray())
                if (name.GetString() is { Length: > 0 } label) Tab(label, Pane.Board, label);
            Tab("Private", Pane.Private);
            Tab(vaultCount > 0 ? $"Vault ({vaultCount})" : "Vault", Pane.Vault);
            Tab("Slots", Pane.Slots);
            Tab("Activity", Pane.Activity);
            if (pane == Pane.Vault) Tabs.Children.Add(GenerateButton());

            var page = await FetchAsync(null);
            if (version != revision) return;
            if (!keepSelection) shelf.Clear();
            shelf.Reset(page);
            exhausted = !Paged || page.Count < ShelfList.PageSize;
            Shelf.Children.Clear();
            for (int i = 0; i < shelf.Items.Count; i++) Shelf.Children.Add(Card(shelf.Items[i], i));
            Empty.Text = shelf.Items.Count == 0 ? (query.Length > 0 ? "Nothing matches" : "No items here") : "";
            Status.Text = Hints();
            if (!keepSelection) Viewport.ScrollToLeftEnd();
            Highlight(scroll: keepSelection);
            await ThumbnailsAsync(version);
        }
        catch
        {
            if (version == revision) Empty.Text = "Unable to load this view.";
            throw;
        }
    }

    // Startup could not open the history: say why and offer the fix.
    private void ShowBlocked()
    {
        Tabs.Children.Clear();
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

    private Button GenerateButton()
    {
        var generate = new Button { Content = "＋ Generate password", Foreground = Gold };
        generate.Click += (_, _) => Run(async () =>
        {
            string? value = Dialogs.Input(this, "Password length (12–128)", "24");
            if (value == null) return;
            if (!int.TryParse(value, out int length)) throw new FormatException("Enter a password length from 12 to 128.");
            await Core.CallAsync(new { op = "generate", length });
            await LoadAsync(keepSelection: false);
        });
        return generate;
    }

    private string Hints() => pane switch
    {
        Pane.Vault => "Locks after 60 seconds  •  Enter pastes without adding to history  •  Entries expire after 30 days",
        Pane.Private => "Possible secrets, kept on this computer only  •  Right-click to show, keep or move to the vault",
        Pane.Activity => "Agent activity",
        Pane.Slots => "Agent slots, kept in memory only",
        _ => "← →  Select      Enter  Paste      Ctrl+1–9  Quick paste      Right-click  Actions      Esc  Close"
    };

    private async Task<List<ShelfItem>> FetchAsync(object? before)
    {
        if (Paged)
        {
            string name = pane switch
            {
                Pane.Board => board!, Pane.Pinned => "pinned", Pane.Staged => "staged", Pane.Private => "private", _ => "all"
            };
            var reply = await Core.CallAsync(new { op = "list", board = name, query = query.Length > 0 ? query : null,
                limit = ShelfList.PageSize, before });
            return reply.GetProperty("items").EnumerateArray().Select(ShelfItem.From).ToList();
        }
        var rows = pane switch
        {
            Pane.Vault => await Core.VaultAsync("vault", "", vaultKey ?? throw new InvalidOperationException("The vault is locked.")),
            Pane.Activity => await Core.CallAsync(new { op = "audit" }),
            _ => await Core.CallAsync(new { op = "slots" })
        };
        // Slots and activity rows have no ID; their position identifies them in this view.
        return rows.GetProperty("items").EnumerateArray()
            .Where(row => row.EnumerateObject().Any(field => field.Value.ToString().Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Select((row, index) => new ShelfItem(row.Text("id") is { Length: > 0 } id ? id : $"{pane}:{index}", row.Number("created"), row))
            .ToList();
    }

    private async Task LoadMoreAsync()
    {
        if (!Paged || exhausted || loadingMore || shelf.Items.Count == 0) return;
        loadingMore = true;
        int version = revision;
        try
        {
            var page = await FetchAsync(shelf.Before);
            if (version != revision) return;
            int start = shelf.Items.Count;
            var added = shelf.Append(page);
            // A page of clips already shown means the anchor was deleted; stop rather than loop.
            exhausted = page.Count < ShelfList.PageSize || added.Count == 0;
            for (int i = 0; i < added.Count; i++) Shelf.Children.Add(Card(added[i], start + i));
            await ThumbnailsAsync(version);
        }
        finally { loadingMore = false; }
    }

    private void ViewportScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.ExtentWidth > 0 && e.HorizontalOffset + e.ViewportWidth >= e.ExtentWidth - 600) Run(LoadMoreAsync);
    }

    private Border Card(ShelfItem item, int index)
    {
        var row = item.Row;
        string device = row.Text("device");
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(item.Created);
        string time = age.TotalDays >= 1 ? $"{(int)age.TotalDays}d" : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h" :
            age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m" : "now";
        string hint = Actionable && index < 9 ? $"Ctrl+{index + 1}" : "";
        var layout = new DockPanel();
        void Line(string text, Dock dock, Brush brush)
        {
            var line = new TextBlock { Text = text, Foreground = brush, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            DockPanel.SetDock(line, dock);
            layout.Children.Add(line);
        }
        var color = Dots[device.Aggregate(0, (n, c) => (n * 31 + c) % Dots.Length)];
        Line($"●  {device}  {row.Text("source")}  {row.Text("agent")}  ·  {time}", Dock.Top, color);
        Line($"{hint}   {(row.Flag("pinned") ? "★ " : "")}{row.Text("label")}  {row.Text("kind")}", Dock.Bottom, Muted);
        if (row.Text("purpose") is { Length: > 0 } purpose) Line(purpose, Dock.Bottom, Gold);
        layout.Children.Add(Body(item));
        var card = new Border { Width = 222, Height = 158, Background = new SolidColorBrush(Color.FromRgb(32, 45, 67)),
            BorderThickness = new Thickness(2), Padding = new Thickness(12), Margin = new Thickness(0, 0, 10, 0),
            CornerRadius = new CornerRadius(12), Child = layout, Tag = item.Id };
        card.MouseLeftButtonDown += (_, e) =>
        {
            SelectId(item.Id);
            if (e.ClickCount == 2 && Actionable) Run(() => PasteAsync(item));
        };
        card.MouseRightButtonDown += (_, _) => SelectId(item.Id);
        // A full page would otherwise allocate 40 menus and hundreds of commands on every refresh.
        if (Actionable) card.ContextMenuOpening += (_, e) =>
        {
            if (card.ContextMenu != null) return;
            e.Handled = true;
            var menu = card.ContextMenu = Actions(item);
            menu.PlacementTarget = card;
            menu.IsOpen = true;
        };
        return card;
    }

    private UIElement Body(ShelfItem item)
    {
        var row = item.Row;
        if (pane == Pane.Vault) return BodyText("••••••••••");
        if (pane == Pane.Slots) return BodyText(row.Text("name") + (row.Flag("concealed") ? "\n(concealed)" : ""));
        if (pane == Pane.Activity) return BodyText($"{row.Text("op")}  {row.Text("outcome")}\n{row.Text("item")}");
        if (row.Flag("private")) return BodyText("••••••••••\nPossible secret");
        if (!IsImage(row.Text("kind"))) return BodyText(row.Text("text"));
        if (thumbnails.TryGetValue(item.Id, out var image)) return new Image { Source = image, Stretch = Stretch.Uniform };
        return BodyText(row.Text("text") is { Length: > 0 } text ? text : "Image");
    }

    private static TextBlock BodyText(string text) => new()
    {
        Text = text, Margin = new Thickness(0, 7, 0, 6), FontSize = 15, TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static bool IsImage(string kind) => kind is "png" or "webp" or "jpeg";

    private void SetBody(string id, UIElement body)
    {
        foreach (Border card in Shelf.Children)
        {
            if ((string)card.Tag != id) continue;
            var layout = (DockPanel)card.Child;
            layout.Children.RemoveAt(layout.Children.Count - 1);
            layout.Children.Add(body);
            return;
        }
    }

    // Load stored previews of image clips once per opening. An image that arrived without one (from
    // another device) gets one made and stored once; one that fails is not retried until restart.
    private async Task ThumbnailsAsync(int version)
    {
        if (!Paged) return;
        foreach (var item in shelf.Items.ToList())
        {
            if (!IsImage(item.Row.Text("kind")) || item.Row.Flag("private") || thumbnails.ContainsKey(item.Id) || previewFailures.Contains(item.Id))
                continue;
            try
            {
                var data = item.Row.Flag("thumb")
                    ? (await Core.CallAsync(new { op = "thumbnail", id = item.Id })).GetProperty("data").GetBytesFromBase64()
                    : await CreatePreviewAsync(item.Id);
                if (version != revision) return;
                if (data == null) continue;
                var image = Decode(data);
                thumbnails[item.Id] = image;
                SetBody(item.Id, new Image { Source = image, Stretch = Stretch.Uniform });
            }
            catch (Exception ex) when (ex is CoreException or IOException or InvalidDataException or NotSupportedException or FileFormatException)
            {
                previewFailures.Add(item.Id);
                if (version != revision) return;
                Status.Text = "A preview could not be shown. " + ex.Message;
            }
        }
    }

    // Null when no preview fits the 96 KiB limit.
    private static async Task<byte[]?> CreatePreviewAsync(string id)
    {
        var clip = Draupnir.Content.FromItem((await Core.CallAsync(new { op = "get", id })).GetProperty("item"));
        var preview = await ImageWorker.PreviewAsync(clip, DesktopIO.WorkerFailed, CancellationToken.None);
        if (preview != null) await Core.CallAsync(new { op = "setThumbnail", id, data = preview });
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

    private ContextMenu Actions(ShelfItem item)
    {
        var menu = new ContextMenu();
        var row = item.Row;
        string id = item.Id;
        void Add(string title, Func<Task> command)
        {
            var entry = new MenuItem { Header = title };
            entry.Click += (_, _) => Run(command);
            menu.Items.Add(entry);
        }
        Add("Paste here", () => PasteAsync(item));
        if (pane == Pane.Vault)
        {
            Add("Copy, clearing in 60 seconds", () => CopyAsync(item, concealed: true));
            if (row.Text("kind") != "password") Add("Not a secret: move to history", () => RescueAsync(id));
            Add("Delete", () => DeleteAsync(item, "forget"));
            return menu;
        }
        if (row.Flag("private"))
        {
            Add("Copy, clearing in 60 seconds", () => CopyAsync(item, concealed: true));
            Add("Show", () => RevealAsync(item));
            Add("Not a secret", () => DeclassifyAsync(id));
            Add("Move to Vault", () => MoveToVaultAsync(id));
            Add("Delete", () => DeleteAsync(item, "delete"));
            return menu;
        }
        Add("Paste literal plain text", () => PasteAsync(item, "plain"));
        Add("Strip markup and paste", () => PasteAsync(item, "strip"));
        Add("Copy", () => CopyAsync(item, concealed: false));
        Add(row.Flag("pinned") ? "Unpin" : "Pin", () => EditAsync(id, !row.Flag("pinned"), row.Text("label")));
        Add("Edit board label…", async () =>
        {
            string? value = Dialogs.Input(this, "Board label (blank removes)", row.Text("label"));
            if (value != null) await EditAsync(id, row.Flag("pinned"), value.Trim());
        });
        Add("Share with agents for 15 minutes", async () =>
        {
            if (!Dialogs.Confirm(this, "Allow local agents to read this text for 15 minutes?")) return;
            await Core.CallAsync(new { op = "grant", id });
            Status.Text = "Shared with agents for 15 minutes.";
        });
        Add("Delete", () => DeleteAsync(item, "delete"));
        return menu;
    }

    private async Task EditAsync(string id, bool pinned, string label)
    {
        await Core.CallAsync(new { op = "edit", id, pinned, label });
        await ChangedAsync();
    }

    private async Task DeleteAsync(ShelfItem item, string operation)
    {
        string what = pane == Pane.Vault || item.Row.Flag("private") ? "this possible secret" : $"this {item.Row.Text("kind")} item";
        if (!Dialogs.Confirm(this, $"Delete {what} from {item.Row.Text("source")}?")) return;
        await Core.CallAsync(new { op = operation, id = item.Id });
        await ChangedAsync();
    }

    private async Task RevealAsync(ShelfItem item)
    {
        var full = (await Core.CallAsync(new { op = "get", id = item.Id })).GetProperty("item");
        if (!IsVisible) return;
        // Keep revealed text out of screenshots until the shelf closes.
        Dialogs.Protect(handle);
        excluded = true;
        SetBody(item.Id, BodyText(full.Text("text")));
    }

    private async Task DeclassifyAsync(string id)
    {
        if (!Dialogs.Confirm(this, "Keep this as ordinary history? It syncs to your other devices. Agents can read it only if you share it.")) return;
        await Core.CallAsync(new { op = "declassify", id });
        await ChangedAsync();
    }

    private async Task MoveToVaultAsync(string id)
    {
        if (!App.VaultReady) throw new InvalidOperationException("Set up the Sensitive Vault first, from the tray menu or Settings.");
        await Core.CallAsync(new { op = "vaultMove", id });
        await ChangedAsync();
        Status.Text = "Moved to the Sensitive Vault.";
    }

    private async Task RescueAsync(string id)
    {
        if (!Dialogs.Confirm(this, "Move this item to ordinary history, including any enabled sync and agent access?")) return;
        var key = vaultKey ?? throw new InvalidOperationException("The vault is locked. Open the Vault tab again.");
        await Core.VaultAsync("rescue", id, key);
        await ChangedAsync();
    }

    // The clip's content and whether it must stay out of clipboard history and screen readers.
    private async Task<(Content Content, bool Concealed)> FetchContentAsync(ShelfItem item, string mode)
    {
        if (pane == Pane.Vault)
        {
            var key = vaultKey ?? throw new InvalidOperationException("The vault is locked. Open the Vault tab again.");
            return (Draupnir.Content.FromItem((await Core.VaultAsync("reveal", item.Id, key)).GetProperty("item")), true);
        }
        var reply = await Core.CallAsync(new { op = "get", id = item.Id, mode });
        return (Draupnir.Content.FromItem(reply.GetProperty("item")), item.Row.Flag("private"));
    }

    private DesktopIO Desktop => io ?? throw new InvalidOperationException("Clipboard access is not running.");

    private async Task CopyAsync(ShelfItem item, bool concealed)
    {
        var (content, _) = await FetchContentAsync(item, "original");
        if (concealed) await Desktop.CopyConcealedAsync(content);
        else await Desktop.CopyAsync(content);
        Dismiss();
        App.Notice(concealed ? "Copied. It clears from the clipboard in 60 seconds." : "Copied.");
    }

    private async Task PasteAsync(ShelfItem item, string mode = "original")
    {
        if (pasting || !IsVisible || !Actionable) return;
        pasting = true;
        try
        {
            int version = revision;
            var (content, concealed) = await FetchContentAsync(item, mode);
            if (version != revision) return;
            bool accept = confirmUnrestorable == item.Id;
            confirmUnrestorable = null;
            try { await Desktop.PasteAsync(target, content, concealed, accept, Dismiss); }
            catch (PasteRefusedException ex) when (ex.Reason == PasteRefusal.Unrestorable && IsVisible)
            {
                // Asked inline, never in a modal: Enter on the same card confirms.
                confirmUnrestorable = item.Id;
                Status.Text = ex.Message + (concealed
                    ? " Press Enter again to paste anyway; the clipboard is left empty afterwards."
                    : " Press Enter again to paste and keep this clip on the clipboard.");
            }
        }
        finally
        {
            pasting = false;
            if (openAfterPaste)
            {
                openAfterPaste = false;
                if (!IsVisible) Run(OpenAsync);
            }
        }
    }

    private void SelectId(string id)
    {
        shelf.Select(shelf.Items.ToList().FindIndex(item => item.Id == id));
        Highlight(scroll: false);
    }

    private void Highlight(bool scroll)
    {
        foreach (Border card in Shelf.Children)
            card.BorderBrush = (string)card.Tag == shelf.SelectedId ? Gold : Brushes.Transparent;
        if (scroll && shelf.SelectedIndex is int index and >= 0) ((Border)Shelf.Children[index]).BringIntoView();
    }

    private void Step(int delta)
    {
        if (shelf.Items.Count == 0) return;
        shelf.Select(shelf.SelectedIndex + delta);
        Highlight(scroll: true);
        if (shelf.SelectedIndex >= shelf.Items.Count - 3) Run(LoadMoreAsync);
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Dismiss();
        else if (e.Key == Key.F5) Run(() => LoadAsync(keepSelection: true));
        else if (e.OriginalSource is Button && e.Key == Key.Enter) return;
        else if (e.Key is Key.Left or Key.Right) Step(e.Key == Key.Right ? 1 : -1);
        else if (e.Key == Key.Enter && Actionable && shelf.Selected is { } selected) Run(() => PasteAsync(selected));
        else if (e.Key is >= Key.D1 and <= Key.D9 && Keyboard.Modifiers == ModifierKeys.Control && Actionable &&
            shelf.Shortcut(e.Key - Key.D0) is { } quick) Run(() => PasteAsync(quick));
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
