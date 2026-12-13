using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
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
    private enum Pane { History, Pinned, Staged, Label, Vault, Slots, Activity }
    private const int Page = 40;
    private readonly List<JsonElement> items = [];
    private readonly DispatcherTimer lockTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly nint handle;
    private readonly Shortcut shortcut;
    private DesktopIO? io;
    private int selected, offset, revision;
    private string? label;
    private Pane pane;
    private byte[]? secret;
    private WindowTarget? target;
    private bool modal, pasting;
    private Brush Gold => (Brush)Resources["Gold"];
    private Brush Muted => (Brush)Resources["Muted"];

    internal Drawer()
    {
        InitializeComponent();
        handle = new WindowInteropHelper(this).EnsureHandle();
        shortcut = new(handle);
        HwndSource.FromHwnd(handle).AddHook(HostMessage);
        lockTimer.Tick += (_, _) => Dismiss();
        Deactivated += (_, _) => { if (!modal) Dismiss(); };
        Capture.Content = App.Preferences.Paused ? "Resume" : "Pause";
    }

    private nint HostMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && !modal && !pasting)
        {
            handled = true;
            Toggle();
        }
        return 0;
    }

    internal void Start()
    {
        io = new DesktopIO(handle);
        try { shortcut.Register(App.Preferences.Shortcut); }
        catch (Win32Exception ex) { App.Report($"Shortcut unavailable. {ex.Message} Choose another shortcut in Settings."); }
    }

    internal void Stop()
    {
        Lock();
        io?.Dispose();
        io = null;
        shortcut.Dispose();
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
        if (modal || pasting) return;
        if (IsVisible) Dismiss();
        else Run(OpenAsync);
    }

    internal async Task OpenAsync()
    {
        target = DesktopIO.Foreground();
        Rect area = SystemParameters.WorkArea;
        Width = Math.Min(1320, area.Width * 0.94);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Bottom - Height - 14;
        pane = Pane.History;
        label = null;
        offset = 0;
        Search.Clear();
        Show();
        Activate();
        Search.Focus();
        await LoadAsync();
    }

    private void Lock()
    {
        lockTimer.Stop();
        if (secret != null) CryptographicOperations.ZeroMemory(secret);
        secret = null;
    }

    internal void Dismiss()
    {
        revision++;
        Lock();
        Hide();
        items.Clear();
        Shelf.Children.Clear();
        Tabs.Children.Clear();
        Search.Clear();
    }

    private async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { if (IsVisible) Status.Text = "Cancelled."; }
        catch (Exception ex) { App.Report(ex.Message); }
    }

    private T Modal<T>(Func<T> action)
    {
        modal = true;
        try { return action(); }
        finally { modal = false; }
    }

    internal void Pause() => Run(() =>
    {
        bool paused = !App.Preferences.Paused;
        App.Save(App.Preferences with { Paused = paused });
        Capture.Content = paused ? "Resume" : "Pause";
        Status.Text = paused ? "Clipboard capture paused." : "Clipboard capture resumed.";
        return Task.CompletedTask;
    });

    internal void Settings()
    {
        if (modal) return;
        Dismiss();
        Run(() =>
        {
            Modal(() => new SettingsWindow(shortcut, io!).ShowDialog());
            return Task.CompletedTask;
        });
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => Settings();
    private void TogglePause(object sender, RoutedEventArgs e) => Pause();

    private void DeleteLast(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var result = await Core.CallAsync(new { op = "list", limit = 1 });
        var list = result.GetProperty("items");
        if (list.GetArrayLength() > 0) await Delete(list[0], false);
    });

    private async Task Delete(JsonElement item, bool vault)
    {
        if (!Modal(() => Dialogs.Confirm($"Delete this {item.Text("kind")} item from {item.Text("source")}?"))) return;
        await Core.CallAsync(new { op = vault ? "forget" : "delete", id = item.Text("id") });
        App.Refresh();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        Hint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        if (!IsVisible) return;
        offset = 0;
        items.Clear();
        Shelf.Children.Clear();
        Run(async () =>
        {
            int version = ++revision;
            await Task.Delay(100);
            if (version == revision) await LoadAsync();
        });
    }

    private void NextPage(object sender, RoutedEventArgs e) { offset += Page; Refresh(); }
    private void PreviousPage(object sender, RoutedEventArgs e) { offset = Math.Max(0, offset - Page); Refresh(); }
    internal void Refresh() { if (IsVisible) Run(LoadAsync); }

    private void Tab(string title, Pane next, string? board = null)
    {
        bool active = next == pane && board == label;
        var button = new Button { Content = title, Foreground = active ? Gold : Muted };
        button.Click += (_, _) => Run(async () =>
        {
            if (next == Pane.Vault && secret == null)
            {
                Dialogs.Protect(handle);
                // Windows Hello owns a separate window. Keep processing focus
                // changes while the provider waits, then relock if focus was lost.
                modal = true;
                IsEnabled = false;
                try
                {
                    var unlocked = await Task.Run(() => App.Profile.Vault.Unlock(handle));
                    IsEnabled = true;
                    if (!IsVisible || (!IsActive && !Activate()))
                    {
                        CryptographicOperations.ZeroMemory(unlocked);
                        Dismiss();
                        return;
                    }
                    secret = unlocked;
                    lockTimer.Start();
                }
                finally
                {
                    IsEnabled = true;
                    modal = false;
                }
            }
            if (next != Pane.Vault) Lock();
            pane = next;
            label = board;
            offset = 0;
            Search.Clear();
            Search.Focus();
            await LoadAsync();
        });
        Tabs.Children.Add(button);
    }

    private async Task LoadAsync()
    {
        int version = ++revision;
        Shelf.Children.Clear();
        items.Clear();
        Empty.Text = "Loading…";
        Status.Text = "";
        Next.Visibility = Previous.Visibility = Visibility.Collapsed;
        try
        {
            var boards = await Core.CallAsync(new { op = "boards" });
            if (version != revision) return;
            Tabs.Children.Clear();
            Tab("History", Pane.History);
            Tab("Pinned", Pane.Pinned);
            Tab("Staged", Pane.Staged);
            foreach (var board in boards.GetProperty("labels").EnumerateArray())
                if (board.GetString() is { Length: > 0 } name) Tab(name, Pane.Label, name);
            Tab("Vault", Pane.Vault);
            Tab("Slots", Pane.Slots);
            Tab("Activity", Pane.Activity);
            if (pane == Pane.Vault)
            {
                var generate = new Button { Content = "＋ Generate password", Foreground = Gold };
                generate.Click += (_, _) => Run(async () =>
                {
                    var value = Modal(() => Dialogs.Input("Password length", "24"));
                    if (value == null) return;
                    if (!int.TryParse(value, out int length)) throw new FormatException("Enter a password length.");
                    if (secret == null) return;
                    await Core.CallAsync(new { op = "generate", length });
                    Search.Clear();
                    Refresh();
                });
                Tabs.Children.Add(generate);
            }

            var response = await Core.CallAsync(pane switch
            {
                Pane.Vault => new { op = "vault", privateKey = secret },
                Pane.Activity => new { op = "audit" },
                Pane.Slots => new { op = "slots" },
                _ => (object)new { op = "list", board = pane switch
                    { Pane.Label => label, Pane.Pinned => "pinned", Pane.Staged => "staged", _ => "all" }, query = Search.Text, limit = Page + 1, offset }
            });
            if (version != revision) return;
            IEnumerable<JsonElement> results = response.GetProperty("items").EnumerateArray();
            if (pane is Pane.Activity or Pane.Slots or Pane.Vault)
                results = results.Where(row => row.EnumerateObject().Any(field =>
                    field.Value.ToString().Contains(Search.Text, StringComparison.OrdinalIgnoreCase))).Skip(offset);
            var page = results.Take(Page + 1).ToList();
            items.AddRange(page.Take(Page));
            Next.Visibility = page.Count > Page ? Visibility.Visible : Visibility.Collapsed;
            Previous.Visibility = offset > 0 ? Visibility.Visible : Visibility.Collapsed;
            Empty.Text = items.Count == 0 ? "No items here" : "";
            Status.Text = pane switch
            {
                Pane.Vault => "Locks after 60 seconds  •  Double-click or Enter to paste securely  •  Expires after 30 days",
                Pane.Activity => "Agent activity",
                Pane.Slots => "RAM-only agent slots",
                _ => "← →  Select      Enter  Paste      Ctrl+1–9  Quick paste      Right-click  Actions      Esc  Close"
            };
            for (int i = 0; i < items.Count; i++) Shelf.Children.Add(Card(items[i], i));
            Viewport.ScrollToLeftEnd();
            Select(0);
            await Thumbnails(version);
        }
        catch
        {
            if (version == revision) Empty.Text = "Unable to load this view.";
            throw;
        }
    }

    private static readonly Brush[] Dots = [Brushes.SkyBlue, Brushes.MediumAquamarine, Brushes.Plum, Brushes.SandyBrown, Brushes.LightPink];
    private Border Card(JsonElement row, int index)
    {
        string device = row.Text("device");
        string source = row.Text("source");
        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(row.GetProperty("created").GetInt64());
        string time = age.TotalDays >= 1 ? $"{(int)age.TotalDays}d" : age.TotalHours >= 1 ? $"{(int)age.TotalHours}h" :
            age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m" : "now";
        bool actionable = pane is not (Pane.Activity or Pane.Slots);
        string hint = actionable && index < 9 ? $"Ctrl+{index + 1}" : "";
        var layout = new DockPanel();
        void Line(string text, Dock dock, Brush brush)
        {
            var line = new TextBlock { Text = text, Foreground = brush, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            DockPanel.SetDock(line, dock);
            layout.Children.Add(line);
        }
        var color = Dots[device.Aggregate(0, (n, c) => (n * 31 + c) % Dots.Length)];
        Line($"●  {device}  {source}  {row.Text("agent")}  ·  {time}", Dock.Top, color);
        Line($"{hint}   {(row.Flag("pinned") ? "★ " : "")}{row.Text("label")}  {row.Text("kind")}", Dock.Bottom, Muted);
        if (row.Text("purpose") is { Length: > 0 } purpose) Line(purpose, Dock.Bottom, Gold);
        var body = pane switch
        {
            Pane.Vault => "••••••••••",
            Pane.Slots => row.Text("name"),
            Pane.Activity => row.Text("op"),
            _ => row.Text("text")
        };
        layout.Children.Add(new TextBlock { Text = body, Margin = new Thickness(0, 7, 0, 6), FontSize = 15,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis });
        var card = new Border { Width = 222, Height = 158, Background = new SolidColorBrush(Color.FromRgb(32, 45, 67)),
            BorderThickness = new Thickness(2), Padding = new Thickness(12), Margin = new Thickness(0, 0, 10, 0),
            CornerRadius = new CornerRadius(12), Child = layout };
        card.MouseLeftButtonDown += (_, e) =>
        {
            Select(index);
            if (e.ClickCount == 2 && actionable) Run(() => Paste(row));
        };
        card.MouseRightButtonDown += (_, _) => Select(index);
        // A full page would otherwise allocate 40 menus and hundreds of commands on every refresh.
        if (actionable) card.ContextMenuOpening += (_, e) =>
        {
            if (card.ContextMenu != null) return;
            e.Handled = true;
            var menu = card.ContextMenu = Actions(row);
            menu.PlacementTarget = card;
            menu.IsOpen = true;
        };
        return card;
    }

    private async Task Thumbnails(int version)
    {
        if (pane == Pane.Vault) return;
        for (int i = 0; i < Math.Min(items.Count, 9); i++)
        {
            if (items[i].Text("kind") != "png") continue;
            try
            {
                var reply = await Core.CallAsync(new { op = "get", id = items[i].Text("id") });
                if (version != revision) return;
                var thumb = await Task.Run(() => Decode(reply.GetProperty("item").GetProperty("data").GetBytesFromBase64()));
                if (version != revision) return;
                var panel = (DockPanel)((Border)Shelf.Children[i]).Child;
                panel.Children.RemoveAt(panel.Children.Count - 1);
                panel.Children.Add(new Image { Source = thumb, Stretch = Stretch.Uniform });
            }
            catch (Exception ex)
            {
                if (version != revision) return;
                Status.Text = "Preview unavailable. " + ex.Message;
            }
        }
    }

    private static BitmapImage Decode(byte[] png)
    {
        var span = png.AsSpan();
        if (span.Length < 24 || !span[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("Invalid PNG.");
        int w = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(span[16..]);
        int h = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(span[20..]);
        if (w <= 0 || h <= 0 || (long)w * h > 16777216) throw new InvalidDataException("Image exceeds preview limit.");
        using var stream = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        if (w > h) image.DecodePixelWidth = Math.Min(w, 360);
        else image.DecodePixelHeight = Math.Min(h, 240);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private ContextMenu Actions(JsonElement row)
    {
        var menu = new ContextMenu();
        string id = row.Text("id");
        bool vault = pane == Pane.Vault;
        void Add(string title, Func<Task> command)
        {
            var entry = new MenuItem { Header = title };
            entry.Click += (_, _) => Run(command);
            menu.Items.Add(entry);
        }
        Add("Paste here", () => Paste(row));
        if (vault)
        {
            if (row.Text("kind") != "password")
                Add("Not a secret → move to history", async () =>
                {
                    if (!Modal(() => Dialogs.Confirm("Make this item part of ordinary history, including any enabled sync and agent access?"))) return;
                    if (secret == null) return;
                    await Core.CallAsync(new { op = "rescue", privateKey = secret, id });
                    App.Refresh();
                });
        }
        else
        {
            Add("Paste literal plain text", () => Paste(row, "plain"));
            Add("Strip markup and paste", () => Paste(row, "strip"));
            Add("Copy for manual paste", async () =>
            {
                var response = await Core.CallAsync(new { op = "get", id });
                await io!.CopyAsync(response.GetProperty("item"));
                Dismiss();
            });
            Add(row.Flag("pinned") ? "Unpin" : "Pin", async () =>
            {
                if (Modal(() => Dialogs.Confirm("Change this item’s pin status?")))
                    await Edit(!row.Flag("pinned"), row.Text("label"));
            });
            Add("Edit board label…", async () =>
            {
                string? value = Modal(() => Dialogs.Input("Board label (blank removes)", row.Text("label")));
                if (value != null) await Edit(row.Flag("pinned"), value.Trim());
            });
            Add("Send to agent for 15 minutes", async () =>
            {
                if (!Modal(() => Dialogs.Confirm("Allow local agents to read this text for 15 minutes?"))) return;
                await Core.CallAsync(new { op = "grant", id });
                Status.Text = $"Shared for 15 minutes   ·   {id}";
            });
        }
        Add("Delete", () => Delete(row, vault));
        return menu;

        async Task Edit(bool pinned, string label)
        {
            await Core.CallAsync(new { op = "edit", id, pinned, label });
            App.Refresh();
        }
    }

    private async Task Paste(JsonElement row, string mode = "original")
    {
        if (pasting || !IsVisible || pane is Pane.Activity or Pane.Slots) return;
        pasting = true;
        try
        {
            int version = revision;
            var id = row.Text("id");
            var result = pane == Pane.Vault
                ? await Core.CallAsync(new { op = "reveal", id, privateKey = secret })
                : await Core.CallAsync(new { op = "get", id, mode });
            if (version != revision || !IsActive) return;
            Dismiss();
            await io!.PasteAsync(target, result.GetProperty("item"));
        }
        finally { pasting = false; }
    }

    private void Select(int index)
    {
        if (items.Count == 0) return;
        selected = Math.Clamp(index, 0, items.Count - 1);
        for (int i = 0; i < Shelf.Children.Count; i++)
            ((Border)Shelf.Children[i]).BorderBrush = selected == i ? Gold : Brushes.Transparent;
        ((Border)Shelf.Children[selected]).BringIntoView();
    }

    private void KeyPressed(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Dismiss();
        else if (e.OriginalSource is Button && e.Key == Key.Enter) return;
        else if (e.Key is Key.Left or Key.Right) Select(selected + (e.Key == Key.Right ? 1 : -1));
        else if (items.Count > 0 && e.Key == Key.Enter) Run(() => Paste(items[selected]));
        else if (e.Key is >= Key.D1 and <= Key.D9 && Keyboard.Modifiers == ModifierKeys.Control &&
            e.Key - Key.D1 < items.Count) Run(() => Paste(items[e.Key - Key.D1]));
        else return;
        e.Handled = true;
    }

    private void Scroll(object sender, MouseWheelEventArgs e)
    {
        var scroll = (ScrollViewer)sender;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset - e.Delta);
        e.Handled = true;
    }
}
