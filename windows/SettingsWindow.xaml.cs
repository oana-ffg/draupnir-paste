using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Draupnir;

internal partial class SettingsWindow : Window
{
    private readonly Shortcut shortcut;
    private readonly DesktopIO io;
    private bool busy;
    private static Preferences Current => App.Preferences;

    internal SettingsWindow(Shortcut shortcut, DesktopIO io)
    {
        this.shortcut = shortcut;
        this.io = io;
        InitializeComponent();
        ShortcutText.Text = Current.Shortcut;
        Device.Text = Current.Device;
        Denylist.Text = string.Join(", ", Current.Denylist);
        Fullscreen.IsChecked = Current.PauseFullscreen;
        Updates.IsChecked = Current.Updates;
        Archive.Text = Current.Archive ?? "";
        Blobs.Text = Current.Blobs;
        Packaging.Text = Identity.Available ? "OCR identity package included." :
            "Local OCR uses bundled English and Danish models when Windows OCR is unavailable.";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => SyncStatus.Text = App.SyncStatus;
        Closing += (_, e) => e.Cancel = busy;
        Closed += (_, _) => timer.Stop();
        Loaded += (_, _) =>
        {
            timer.Start();
            Run(async () => Days.Text = (await Core.CallAsync(new { op = "retention" })).GetProperty("days").ToString());
        };
        RefreshSync();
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
        catch (JsonException) { Status.Text = "Check your private pairing code."; }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally
        {
            busy = false;
            RefreshSync();
        }
    }

    private void SaveGeneral(object sender, RoutedEventArgs e) => Run(() =>
    {
        string device = Device.Text.Trim(), hotkey = ShortcutText.Text.Trim();
        if (device.Length == 0) throw new FormatException("Enter a device label.");
        if (!Dialogs.Confirm("Save capture preferences, shortcut and GitHub update settings?")) return Task.CompletedTask;
        string previous = Current.Shortcut;
        bool change = !previous.Equals(hotkey, StringComparison.OrdinalIgnoreCase);
        if (change) shortcut.Register(hotkey);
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
            if (change) shortcut.Register(previous);
            throw;
        }
        Status.Text = "Preferences saved.";
        return Task.CompletedTask;
    });

    private void Update(object sender, RoutedEventArgs e) => Run(() => App.CheckUpdates(true));

    private void Retention(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!int.TryParse(Days.Text, out int days) || days < 0 || days > 36500)
            throw new FormatException("Choose 0 to 36,500 days.");
        if (!Dialogs.Confirm("Change account-wide retention? Old unpinned and unlabeled items may expire.")) return;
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
        if (!Dialogs.Confirm($"Move encrypted images to {blobs} and set the archive to {archive ?? "off"}?")) return;
        await Core.CallAsync(new { op = "paths", blobs, archive });
        App.Save(Current with { Blobs = blobs, Archive = archive });
        Status.Text = "Storage folders updated.";
    });

    private void Grant(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Dialogs.Confirm("Allow local agents to search and restore archived history for 15 minutes?")) return;
        await Core.CallAsync(new { op = "grantArchive" });
        Status.Text = "Archive access granted for 15 minutes.";
    });

    private void RefreshSync()
    {
        bool paired = Current.SyncConfig != null;
        NewSync.Visibility = paired ? Visibility.Collapsed : Visibility.Visible;
        Paired.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
        Enrollment.Visibility = Current.EnrollmentDigest == null ? Visibility.Collapsed : Visibility.Visible;
        SyncStatus.Text = App.SyncStatus;
        SyncDevice.Text = paired ? $"{Origin(Current.SyncConfig!)}\nDevice ID  {Current.DeviceId}" : "";
        Enable.Content = Current.SyncEnabled ? "Disable sync" : "Enable sync";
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

    private async Task AuthenticateAsync()
    {
        var handle = new WindowInteropHelper(this).Handle;
        var key = await Task.Run(() => App.Profile.Vault.Unlock(handle));
        CryptographicOperations.ZeroMemory(key);
    }

    private void Bootstrap(object sender, RoutedEventArgs e) => Run(async () =>
    {
        string url = Validate(Worker.Text.Trim());
        if (!Dialogs.Confirm($"Create a new encrypted history account for {url}?")) return;
        await AuthenticateAsync();
        var result = await Core.SyncAsync(new { op = "bootstrap", url });
        var id = result.Text("deviceId");
        App.Save(Current with { DeviceId = id, EnrollmentDigest = result.Text("digest"), SyncConfig = result.Text("config"), SyncEnabled = false });
        Dialogs.Transfer(io, id, result.Text("digest"), false);
        Status.Text = "Enroll on the Worker before enabling sync.";
    });

    private void ShowEnrollment(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (Current.EnrollmentDigest is { } digest && Current.DeviceId is { } id)
            Dialogs.Transfer(io, id, digest, false);
        return Task.CompletedTask;
    });

    private void Join(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var config = Dialogs.Input("Paste a private pairing code", "", true)?.Trim();
        if (config == null || !Dialogs.Confirm($"Validate this device with {Origin(config)}? History sync will stay off.")) return;
        await AuthenticateAsync();
        var result = await Core.SyncAsync(new { op = "join", config });
        App.Save(Current with { DeviceId = result.Text("deviceId"), SyncConfig = config, SyncEnabled = false });
        Status.Text = "Paired. Enable sync when ready.";
    });

    private void ToggleSync(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Current.SyncEnabled)
        {
            if (!Dialogs.Confirm($"Sync existing and future encrypted history with {Origin(Current.SyncConfig!)}?")) return;
            await AuthenticateAsync();
        }
        App.Save(Current with { SyncEnabled = !Current.SyncEnabled });
        Status.Text = Current.SyncEnabled ? "Sync enabled." : "Sync disabled. A request already running may finish.";
    });

    private void Pair(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Dialogs.Confirm("Issue a new credential that grants access to your encrypted history?")) return;
        await AuthenticateAsync();
        var result = await Core.SyncAsync(new { op = "pair", config = Current.SyncConfig });
        Status.Text = $"Issued device ID  {result.Text("deviceId")}";
        Dialogs.Transfer(io, result.Text("deviceId"), result.Text("config"), true);
    });

    private void Revoke(object sender, RoutedEventArgs e) => Run(async () =>
    {
        var id = Dialogs.Input("Revoke device ID", "")?.Trim();
        if (id == null) return;
        if (!Guid.TryParseExact(id, "D", out _)) throw new FormatException("Enter a valid device ID.");
        if (!Dialogs.Confirm($"Revoke device {id}? It may still have local history.")) return;
        await AuthenticateAsync();
        await Core.SyncAsync(new { op = "revoke", config = Current.SyncConfig, deviceId = id });
        if (string.Equals(id, Current.DeviceId, StringComparison.OrdinalIgnoreCase)) ClearCredentials();
        Status.Text = "Device revoked.";
    });

    private void Forget(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (Dialogs.Confirm("Forget credentials on this device? This does not revoke them on the Worker. Keep another paired device for recovery."))
        {
            await AuthenticateAsync();
            ClearCredentials();
        }
    });

    private static void ClearCredentials() => App.Save(Current with { DeviceId = null, EnrollmentDigest = null, SyncConfig = null, SyncEnabled = false });
}
