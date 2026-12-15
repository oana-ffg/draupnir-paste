using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Draupnir;

// A normal window, not a modal dialog: the hotkey keeps opening the shelf while it is open.
internal partial class SettingsWindow : Window
{
    private static SettingsWindow? open;
    private readonly Drawer drawer;
    private readonly DesktopIO? io;
    private bool busy;
    private static Preferences Current => App.Preferences;
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0xA9, 0xB6, 0xCE));

    private SettingsWindow(Drawer drawer, DesktopIO? io)
    {
        this.drawer = drawer;
        this.io = io;
        InitializeComponent();
        // Kept out of screenshots, as on macOS.
        try { Dialogs.Protect(new WindowInteropHelper(this).EnsureHandle()); }
        catch (InvalidOperationException ex)
        {
            App.Problems.Report("settings-exclusion", CoreCode.Error, "Settings can appear in screenshots. " + ex.Message,
                App.Problems.Dismiss("settings-exclusion"));
        }
        ShortcutText.Text = Current.Shortcut;
        Device.Text = Current.Device;
        Denylist.Text = string.Join(", ", Current.Denylist);
        Fullscreen.IsChecked = Current.PauseFullscreen;
        Updates.IsChecked = Current.Updates;
        if (App.UpdatesUnavailable is { } reason)
        {
            Updates.IsEnabled = CheckNow.IsEnabled = false;
            UpdateNote.Text = reason;
            UpdateNote.Visibility = Visibility.Visible;
        }
        Archive.Text = Current.Archive ?? "";
        Blobs.Text = Current.Blobs;
        Packaging.Text = Identity.Available ? "OCR identity package included." :
            "Local OCR uses bundled English and Danish models when Windows OCR is unavailable.";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        // Sync runs in the background; its status and a revocation show up here as they happen.
        timer.Tick += (_, _) => RefreshSync();
        void ProblemsChanged() => Dispatcher.InvokeAsync(ShowProblems);
        App.Problems.Changed += ProblemsChanged;
        // Task Manager can change the startup state while this window is open.
        Activated += (_, _) => ShowStartup();
        Closing += (_, e) => e.Cancel = busy;
        Closed += (_, _) =>
        {
            timer.Stop();
            App.Problems.Changed -= ProblemsChanged;
            open = null;
        };
        Loaded += async (_, _) =>
        {
            timer.Start();
            if (App.Keys != null) Run(async () => Days.Text = (await Core.CallAsync(new { op = "retention" })).GetProperty("days").ToString());
            await LoadDevicesAsync();
        };
        ShowProblems();
        ShowStartup();
        RefreshSync();
    }

    // Show the settings window, or bring the open one to the front.
    internal static void Open(Drawer drawer, DesktopIO? io)
    {
        if (open == null)
        {
            open = new SettingsWindow(drawer, io);
            open.Show();
        }
        if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
        open.Activate();
    }

    private void ShowProblems()
    {
        ProblemList.Children.Clear();
        foreach (var problem in App.Problems.Current)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            if (problem.Action != null)
            {
                var action = new Button { Content = problem.Action.Label, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
                action.Click += async (_, _) => await App.Problems.RunAsync(problem);
                DockPanel.SetDock(action, Dock.Right);
                row.Children.Add(action);
            }
            row.Children.Add(new TextBlock { Text = problem.Text, Margin = new Thickness(0), Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9C, 0x8A)) });
            ProblemList.Children.Add(row);
        }
    }

    private async void Run(Func<Task> task)
    {
        if (busy) return;
        busy = true;
        Status.Text = "Working…";
        try
        {
            await task();
            if (Status.Text == "Working…") Status.Text = "";
        }
        catch (OperationCanceledException) { Status.Text = "Cancelled."; }
        catch (JsonException) { Status.Text = "That is not a pairing code."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            busy = false;
            RefreshSync();
        }
    }

    private DesktopIO Desktop => io ?? throw new InvalidOperationException("Clipboard access is not running.");

    private void SaveGeneral(object sender, RoutedEventArgs e) => Run(() =>
    {
        string device = Device.Text.Trim(), hotkey = ShortcutText.Text.Trim();
        if (device.Length == 0) throw new FormatException("Enter a device label.");
        if (!Dialogs.Confirm(this, "Save capture preferences, shortcut and GitHub update settings?")) return Task.CompletedTask;
        string previous = Current.Shortcut;
        bool change = !previous.Equals(hotkey, StringComparison.OrdinalIgnoreCase);
        if (change) drawer.ChangeShortcut(hotkey);
        try
        {
            App.Save(Current with
            {
                Shortcut = hotkey, Device = device, PauseFullscreen = Fullscreen.IsChecked == true,
                Denylist = Denylist.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                Updates = Updates.IsChecked == true
            });
        }
        catch
        {
            if (change) drawer.ChangeShortcut(previous);
            throw;
        }
        Status.Text = "Preferences saved.";
        return Task.CompletedTask;
    });

    private void Update(object sender, RoutedEventArgs e) => Run(() => App.CheckUpdates(true));

    private static string Exe => Environment.ProcessPath ?? throw new InvalidOperationException("The app's own path is unknown.");

    // The registry's state, never a saved preference.
    private void ShowStartup()
    {
        StartupState state;
        try { state = StartWithWindows.Read(Exe); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            StartAtSignIn.IsEnabled = false;
            StartupNote.Text = "The startup setting could not be read. " + ex.Message;
            StartupNote.Visibility = Visibility.Visible;
            return;
        }
        StartAtSignIn.IsChecked = state == StartupState.On;
        StartAtSignIn.IsEnabled = state != StartupState.DisabledInTaskManager;
        StartupNote.Text = state switch
        {
            StartupState.DisabledInTaskManager => "Turned off in Task Manager › Startup apps. Turn it on there.",
            StartupState.OtherCopy => "Another copy of Draupnir starts with Windows. Checking this box starts this copy instead.",
            _ => ""
        };
        StartupNote.Visibility = StartupNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Applies at once, without a confirmation.
    private void ToggleStartup(object sender, RoutedEventArgs e)
    {
        bool on = StartAtSignIn.IsChecked == true;
        try
        {
            StartWithWindows.Set(on, Exe);
            Status.Text = on ? "Draupnir starts when you sign in to Windows." : "Draupnir no longer starts with Windows.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status.Text = "The startup setting could not be changed. " + ex.Message;
        }
        ShowStartup();
    }

    private void SetUpVault(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await App.SetUpVaultAsync(this);
        Status.Text = App.VaultReady ? "The Sensitive Vault is ready." : "";
    });

    private void Retention(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!int.TryParse(Days.Text, out int days) || days < 0 || days > 36500)
            throw new FormatException("Choose 0 to 36,500 days.");
        if (!Dialogs.Confirm(this, "Change account-wide retention? Old unpinned and unlabeled items may expire.")) return;
        await Core.CallAsync(new { op = "retention", days });
        App.Refresh();
        Status.Text = "Retention saved.";
    });

    private void Paths(object sender, RoutedEventArgs e) => Run(async () =>
    {
        static string Local(string path)
        {
            if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                new DriveInfo(path[..1]).DriveType is not (DriveType.Fixed or DriveType.Removable))
                throw new FormatException("Select an absolute folder on a local disk.");
            return Path.GetFullPath(path);
        }
        string blobs = Local(Blobs.Text.Trim());
        string? archive = string.IsNullOrWhiteSpace(Archive.Text) ? null : Local(Archive.Text.Trim());
        if (!Dialogs.Confirm(this, $"Move encrypted images to {blobs} and set the archive to {archive ?? "off"}?")) return;
        // New folders are created private to this Windows user; existing ones keep their permissions.
        SecureFolder.Create(blobs);
        if (archive != null) SecureFolder.Create(archive);
        var reply = await Core.CallAsync(new { op = "paths", blobs, archive });
        App.Save(Current with { Blobs = blobs, Archive = archive });
        Status.Text = reply.Text("warning") is { Length: > 0 } warning ? "Storage folders updated. " + warning : "Storage folders updated.";
    });

    private void Grant(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Dialogs.Confirm(this, "Allow local agents to search and restore archived history for 15 minutes?")) return;
        await Core.CallAsync(new { op = "grantArchive" });
        Status.Text = "Archive access granted for 15 minutes.";
    });

    private void RefreshSync()
    {
        bool paired = Current.SyncConfig != null;
        NewSync.Visibility = paired ? Visibility.Collapsed : Visibility.Visible;
        Paired.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
        // A revoked device can only forget its pairing.
        var usable = App.SyncRevoked ? Visibility.Collapsed : Visibility.Visible;
        PairedActions.Visibility = DeviceSection.Visibility = usable;
        Enrollment.Visibility = Current.EnrollmentDigest == null ? Visibility.Collapsed : Visibility.Visible;
        SyncStatus.Text = App.SyncRevoked ? "This device was revoked. Forget the pairing on this device to pair it again." : App.SyncStatus;
        SyncDevice.Text = paired ? $"{Origin(Current.SyncConfig!)}\nThis device  {Current.DeviceId}" : "";
        Enable.Content = Current.SyncEnabled ? "Disable sync" : "Enable sync";
        VaultButton.Content = App.Keys?.Vault == null ? "Set up Sensitive Vault…" : "Reset Sensitive Vault…";
        VaultButton.IsEnabled = App.Keys != null;
    }

    private static string Origin(string config) => Validate(JsonSerializer.Deserialize<JsonElement>(config).Text("url"));

    private static string Validate(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath != "/" ||
            !url.GetLeftPart(UriPartial.Authority).Equals(address.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Enter an HTTPS origin without credentials, path or query.");
        return url.GetLeftPart(UriPartial.Authority);
    }

    private Task AuthenticateAsync() => VaultLock.VerifyUserAsync(App.Keys?.Vault, this);

    private void Bootstrap(object sender, RoutedEventArgs e) => Run(async () =>
    {
        string url = Validate(Worker.Text.Trim());
        if (!Dialogs.Confirm(this, $"Create a new encrypted history account for {url}?")) return;
        await AuthenticateAsync();
        var result = await Core.SyncAsync(new { op = "bootstrap", url });
        var id = result.Text("deviceId");
        App.Save(Current with { DeviceId = id, EnrollmentDigest = result.Text("digest"), SyncConfig = result.Text("config"), SyncEnabled = false });
        Dialogs.Enrollment(this, Desktop, id, result.Text("digest"));
        Status.Text = "Enroll on the Worker before enabling sync.";
    });

    private void ShowEnrollment(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (Current.EnrollmentDigest is { } digest && Current.DeviceId is { } id)
            Dialogs.Enrollment(this, Desktop, id, digest);
        return Task.CompletedTask;
    });

    // The pairing code (or a full configuration from a recovery copy) is only the input: the core
    // creates this device's own credential and returns the configuration to keep.
    private void Join(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var code = Dialogs.Input(this, "Paste the pairing code from your other device", "", true)?.Trim();
        if (code == null || !Dialogs.Confirm(this, $"Join the synced history at {Origin(code)}? Sync stays off until you turn it on.")) return;
        await AuthenticateAsync();
        var result = await Core.SyncAsync(new { op = "join", config = code });
        App.Save(Current with { DeviceId = result.Text("deviceId"), SyncConfig = result.Text("config"), EnrollmentDigest = null, SyncEnabled = false });
        Status.Text = "Paired. Turn on sync when you are ready.";
        await LoadDevicesAsync();
    });

    private void ToggleSync(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Current.SyncEnabled)
        {
            if (!Dialogs.Confirm(this, $"Sync existing and future encrypted history with {Origin(Current.SyncConfig!)}?")) return;
            await AuthenticateAsync();
        }
        App.Save(Current with { SyncEnabled = !Current.SyncEnabled });
        Status.Text = Current.SyncEnabled ? "Sync enabled." : "Sync disabled. A request already running may finish.";
    });

    // A one-time pairing code, valid for ten minutes, shown as a QR code only.
    private void Pair(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Dialogs.Confirm(this, "Create a one-time pairing code? The device that uses it gets access to your synced history.")) return;
        await AuthenticateAsync();
        var result = await Core.SyncAsync(new { op = "pair", config = Current.SyncConfig });
        Dialogs.Pairing(this, Desktop, result.Text("code"), DateTimeOffset.FromUnixTimeSeconds(result.Number("expires")));
        await LoadDevicesAsync();
    });

    private async void RefreshDevices(object sender, RoutedEventArgs e) => await LoadDevicesAsync();

    // The account's devices from the relay, each with Revoke. Loading never blocks other actions.
    private async Task LoadDevicesAsync()
    {
        Devices.Children.Clear();
        if (Current.SyncConfig is not { } config || App.SyncRevoked) return;
        Devices.Children.Add(new TextBlock { Text = "Loading…", Foreground = Muted });
        try
        {
            var items = (await Core.SyncAsync(new { op = "devices", config })).GetProperty("items").EnumerateArray().ToList();
            if (config != Current.SyncConfig) return;
            Devices.Children.Clear();
            foreach (var device in items.OrderByDescending(item => item.Flag("current") || IsThisDevice(item.Text("id"))))
                Devices.Children.Add(DeviceRow(device));
        }
        catch (Exception ex)
        {
            // Shown in place of the list; nothing else depends on it.
            Devices.Children.Clear();
            Devices.Children.Add(new TextBlock { Text = "The devices could not be loaded. " + ex.Message, Foreground = Muted });
        }
    }

    // Device IDs may come back in another letter case than the one stored here.
    private static bool IsThisDevice(string id) => string.Equals(id, Current.DeviceId, StringComparison.OrdinalIgnoreCase);

    private DockPanel DeviceRow(JsonElement device)
    {
        string id = device.Text("id");
        bool self = device.Flag("current") || IsThisDevice(id);
        string name = device.Text("label") is { Length: > 0 } label ? label : "Unnamed device";
        string seen = device.Number("lastSeen") is > 0 and var lastSeen ? "last seen " + When(lastSeen) : "last seen unknown";
        string added = device.Number("created") is > 0 and var created ? ", added " + When(created) : "";
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var revoke = new Button { Content = "Revoke…", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        revoke.Click += (_, _) => Run(() => RevokeAsync(id, name, self));
        DockPanel.SetDock(revoke, Dock.Right);
        row.Children.Add(revoke);
        row.Children.Add(new TextBlock { Text = $"{name}{(self ? "  ·  this device" : "")}\n{seen}{added}", Margin = new Thickness(0) });
        return row;
    }

    private static string When(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime.ToString("g");

    private async Task RevokeAsync(string id, string name, bool self)
    {
        string question = self
            ? "Revoke this device? It stops syncing and forgets its pairing. Its local history stays here."
            : $"Revoke {name}? It can no longer sync. The history already on it stays there.";
        if (!Dialogs.Confirm(this, question, "Revoke", "Cancel")) return;
        await AuthenticateAsync();
        await Core.SyncAsync(new { op = "revoke", config = Current.SyncConfig, deviceId = id });
        // Revoking this device also forgot the account in the core.
        if (self) App.ForgetCredentials();
        Status.Text = self ? "This device was revoked and its pairing forgotten." : $"{name} was revoked.";
        await LoadDevicesAsync();
    }

    private void Forget(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await App.ForgetPairingAsync(this);
        if (Current.SyncConfig == null) Status.Text = "The pairing on this device was forgotten.";
    });
}
