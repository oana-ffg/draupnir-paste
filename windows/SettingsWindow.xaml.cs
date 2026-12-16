using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Draupnir;

// A normal window, not a modal dialog: the hotkey keeps opening the shelf while it is open. Each
// control applies when it changes; only shortening retention asks first.
internal partial class SettingsWindow : Window
{
    private static SettingsWindow? open;
    private readonly Drawer drawer;
    private System.Threading.CancellationToken command;
    private readonly DispatcherTimer recordTimeout = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool busy, recording, showingShortcut;
    private int? retention;
    private long deviceRequest;
    private readonly System.Threading.CancellationTokenSource lifetime = new();
    private static Preferences Current => App.Preferences;
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0xA9, 0xB6, 0xCE));

    private SettingsWindow(Drawer drawer)
    {
        this.drawer = drawer;
        InitializeComponent();
        // Kept out of screenshots, as on macOS.
        try
        {
            Dialogs.Protect(new WindowInteropHelper(this).EnsureHandle());
            App.Problems.Clear("settings-exclusion");
        }
        catch (InvalidOperationException ex)
        {
            App.Problems.Report("settings-exclusion", CoreCode.Error, "Settings can appear in screenshots. " + ex.Message,
                App.Problems.Dismiss("settings-exclusion"));
        }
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
        Packaging.Text = Identity.Available ? "OCR identity package included." :
            "Local OCR uses bundled English and Danish models when Windows OCR is unavailable.";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        // Sync runs in the background; its status and a revocation show up here as they happen.
        timer.Tick += (_, _) => RefreshSync();
        void ProblemsChanged() => Dispatcher.InvokeAsync(ShowProblems);
        App.Problems.Changed += ProblemsChanged;
        // Task Manager and the Windows environment editor can change these while this window is open.
        Activated += (_, _) =>
        {
            ShowStartup();
            ShowCliPath();
        };
        recordTimeout.Tick += (_, _) => CancelRecording();
        Deactivated += (_, _) => CancelRecording();
        PreviewKeyDown += KeyRecorded;
        // Closing with an invalid device label keeps the window open to say why.
        Closing += (_, e) => e.Cancel = !Dispatcher.HasShutdownStarted && (busy || (App.Keys != null && !SaveFields()));
        Closed += (_, _) =>
        {
            CancelRecording();
            timer.Stop();
            App.Problems.Changed -= ProblemsChanged;
            open = null;
            lifetime.Cancel();
            lifetime.Dispose();
        };
        Loaded += async (_, _) =>
        {
            timer.Start();
            if (App.Keys != null) await ReadDaysAsync();
            await LoadDevicesAsync();
        };
        ShowProblems();
        ShowStartup();
        ShowCliPath();
        ShowShortcut();
        ShowStorage();
        RefreshSync();
    }

    internal static void CloseForRecovery()
    {
        if (open?.busy == true) throw new InvalidOperationException("Finish the current Settings action first.");
        open?.Close();
    }

    // Show the settings window, or bring the open one to the front.
    internal static void Open(Drawer drawer, bool shortcut = false, bool sync = false)
    {
        if (open == null)
        {
            open = new SettingsWindow(drawer);
            open.Show();
        }
        if (!Modal.Activate(open)) Dialogs.Attention("Use Alt+Tab to switch to Draupnir Settings.");
        if (sync) open.Sections.SelectedItem = open.SyncTab;
        if (shortcut)
        {
            open.Sections.SelectedIndex = 0;
            open.ShortcutChoice.BringIntoView();
            open.ShortcutChoice.Focus();
        }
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
            var text = new TextBlock { Margin = new Thickness(0), Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x9C, 0x8A)) };
            text.Inlines.Add(new Run(problem.Code) { FontWeight = FontWeights.SemiBold });
            text.Inlines.Add(new Run("  " + problem.Text));
            row.Children.Add(text);
            ProblemList.Children.Add(row);
        }
    }

    private async void Run(Func<Task> task)
    {
        if (busy) { Status.Text = "Finish the current action first."; return; }
        command = drawer.Session;
        busy = true;
        RefreshSync();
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

    private DesktopIO Desktop => drawer.Desktop;

    // Saves preferences at once. A failure keeps the saved ones and says why.
    private bool Save(Func<Preferences, Preferences> change)
    {
        try
        {
            App.Save(change(Current));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            Status.Text = "The setting could not be saved. " + ex.Message;
            return false;
        }
    }

    // The presets, then the saved shortcut when it is not one of them.
    private void ShowShortcut()
    {
        string saved;
        try { saved = Shortcut.Normalize(Current.Shortcut); }
        catch (FormatException) { saved = Current.Shortcut; }
        showingShortcut = true;
        ShortcutChoice.Items.Clear();
        foreach (var preset in Shortcut.Presets) ShortcutChoice.Items.Add(Shortcut.Display(preset));
        if (!Shortcut.Presets.Contains(saved)) ShortcutChoice.Items.Add(Shortcut.Display(saved));
        ShortcutChoice.SelectedItem = Shortcut.Display(saved);
        showingShortcut = false;
    }

    private void ShowShortcutNote(string text)
    {
        ShortcutNote.Text = text;
        ShortcutNote.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShortcutChosen(object sender, SelectionChangedEventArgs e)
    {
        if (!showingShortcut && ShortcutChoice.SelectedItem is string chosen &&
            Shortcut.Presets.FirstOrDefault(preset => Shortcut.Display(preset) == chosen) is string chord) UseShortcut(chord);
    }

    private void RetryShortcut(object sender, RoutedEventArgs e)
    {
        ShowShortcutNote("");
        drawer.RegisterShortcut();
    }

    // A shortcut Windows refuses leaves the saved one working and says why.
    private void UseShortcut(string name, bool suspended = false)
    {
        if (App.Keys == null)
        {
            if (suspended) drawer.RegisterShortcut();
            ShowShortcutNote("Resolve the startup problem before saving a different shortcut.");
            ShowShortcut();
            return;
        }
        try { drawer.ChangeShortcut(name); }
        catch (Win32Exception ex)
        {
            ShowShortcutNote($"{Shortcut.Display(name)} is unavailable. {Shortcut.Reason(ex)} Choose another shortcut.");
            if (suspended) drawer.RegisterShortcut();
            ShowShortcut();
            return;
        }
        if (Save(preferences => preferences with { Shortcut = name })) ShowShortcutNote("");
        else drawer.RegisterShortcut();
        ShowShortcut();
    }

    // The next key press with Ctrl, Alt or Win becomes the shortcut. The current one is off meanwhile,
    // so it can be recorded too.
    private void RecordShortcut(object sender, RoutedEventArgs e)
    {
        if (recording) return;
        recording = true;
        recordTimeout.Start();
        ShortcutChoice.IsEnabled = RetryShortcutButton.IsEnabled = false;
        drawer.SuspendShortcut();
        RecordButton.Content = "Type the shortcut…";
        ShowShortcutNote("Press the keys together, with Ctrl, Alt or Win. Esc cancels.");
    }

    private void KeyRecorded(object sender, KeyEventArgs e)
    {
        if (!recording) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return;
        if (key == Key.Escape)
        {
            CancelRecording();
            return;
        }
        StopRecording();
        string name;
        try { name = Shortcut.Name((int)Keyboard.Modifiers, KeyInterop.VirtualKeyFromKey(key)); }
        catch (FormatException ex)
        {
            ShowShortcutNote(ex.Message);
            drawer.RegisterShortcut();
            return;
        }
        UseShortcut(name, suspended: true);
    }

    // Esc, leaving Settings or closing it while recording brings the saved shortcut back.
    private void CancelRecording()
    {
        if (!recording) return;
        StopRecording();
        ShowShortcutNote("");
        drawer.RegisterShortcut();
    }

    private void StopRecording()
    {
        recording = false;
        recordTimeout.Stop();
        ShortcutChoice.IsEnabled = RetryShortcutButton.IsEnabled = true;
        RecordButton.Content = "Record shortcut…";
    }

    private void FieldLeft(object sender, KeyboardFocusChangedEventArgs e) => SaveFields();

    // The device label and the excluded apps apply when their field loses focus and when Settings
    // closes. Returns false when they were not saved; the message says why.
    private bool SaveFields()
    {
        string device = Device.Text.Trim();
        string[] denylist = Denylist.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (device.Length == 0 || Encoding.UTF8.GetByteCount(device) > 80)
        {
            Status.Text = "A device label has 1 to 80 bytes.";
            return false;
        }
        return (device == Current.Device && denylist.SequenceEqual(Current.Denylist)) ||
            Save(preferences => preferences with { Device = device, Denylist = denylist });
    }

    private void FullscreenClicked(object sender, RoutedEventArgs e)
    {
        if (!Save(preferences => preferences with { PauseFullscreen = Fullscreen.IsChecked == true })) Fullscreen.IsChecked = Current.PauseFullscreen;
    }

    private void UpdatesClicked(object sender, RoutedEventArgs e)
    {
        if (!Save(preferences => preferences with { Updates = Updates.IsChecked == true })) Updates.IsChecked = Current.Updates;
    }

    private void Update(object sender, RoutedEventArgs e) => Run(() => App.CheckUpdates(true));

    private static string Exe => Environment.ProcessPath ?? throw new InvalidOperationException("The app's own path is unknown.");

    // The registry's state, never a saved preference.
    private void ShowStartup()
    {
        StartupState state;
        bool legacy;
        try { state = StartWithWindows.Read(Exe).State; legacy = StartWithWindows.LegacyShortcut(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            StartAtSignIn.IsEnabled = false;
            StartupNote.Text = "The startup setting could not be read. " + ex.Message;
            StartupNote.Visibility = Visibility.Visible;
            return;
        }
        StartAtSignIn.IsChecked = state == StartupState.On;
        StartAtSignIn.IsEnabled = state is not (StartupState.Unknown or StartupState.DisabledInTaskManager);
        StartupNote.Text = state switch
        {
            StartupState.Unknown => "Windows has an unrecognized startup entry. Review Startup apps before changing it.",
            StartupState.DisabledInTaskManager => "Turned off in Task Manager › Startup apps. Turn it on there.",
            StartupState.OtherCopy => "Another copy of Draupnir starts with Windows. Checking this box starts this copy instead.",
            _ => ""
        };
        if (legacy) StartupNote.Text += " Check the existing Draupnir shortcut in the Startup folder. It can run independently.";
        StartupNote.Visibility = StartupNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Replacing a different copy is the only Run change requiring confirmation.
    private void ToggleStartup(object sender, RoutedEventArgs e)
    {
        bool on = StartAtSignIn.IsChecked == true;
        try
        {
            var registration = StartWithWindows.Read(Exe);
            if (on && registration.State == StartupState.OtherCopy &&
                !Dialogs.Confirm(this, $"Replace this startup command with the current copy?\n{registration.Command}\n\nNew command\n{Exe}"))
            {
                ShowStartup();
                return;
            }
            var result = StartWithWindows.Set(on, Exe, registration);
            Status.Text = !on ? "The startup command was removed." : result.State == StartupState.On
                ? "Draupnir starts when you sign in to Windows." : "The command was saved. Check its status in Startup apps.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status.Text = "The startup setting could not be changed. " + ex.Message;
        }
        ShowStartup();
    }

    // The PATH as it is now, never a saved preference.
    private void ShowCliPath()
    {
        if (!App.Installed)
        {
            CliPathButton.IsEnabled = false;
            CliPathNote.Text = "This copy was not installed with Draupnir's setup program. Add the folder that holds draupnir.exe to your PATH yourself.";
            return;
        }
        try
        {
            bool listed = App.CliPathListed;
            CliPathButton.IsEnabled = !listed;
            CliPathNote.Text = listed ? "The draupnir command is on your PATH." : "The draupnir command is not on your PATH, so terminals and agents cannot find it.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            CliPathButton.IsEnabled = true;
            CliPathNote.Text = "Could not check whether the draupnir command is on your PATH. " + ex.Message;
        }
    }

    // The explicit repair after the user removed the folder; updates never add it back.
    private void AddCliPath(object sender, RoutedEventArgs e)
    {
        try
        {
            App.AddCliPath();
            Status.Text = App.CliPathAdded;
        }
        catch (Win32Exception ex) { Status.Text = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException)
        {
            Status.Text = "The draupnir command could not be added to your PATH. " + ex.Message;
        }
        ShowCliPath();
    }

    private void SetUpVault(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await App.SetUpVaultAsync(this);
        Status.Text = App.VaultReady ? "The Sensitive Vault is ready." : "";
    });

    internal static void HistoryChanged()
    {
        if (open is { } window) _ = window.ReadDaysAsync();
    }

    private async Task ReadDaysAsync()
    {
        try
        {
            int days = (await Core.CallAsync(new { op = "retention" })).GetProperty("days").GetInt32();
            if (retention == null || Days.Text == retention.Value.ToString(CultureInfo.InvariantCulture))
                Days.Text = days.ToString(CultureInfo.InvariantCulture);
            else if (retention != days) Status.Text = $"Retention changed on another device. The current setting is {days} days (0 means unlimited).";
            retention = days;
        }
        catch (Exception ex) { Status.Text = "Could not read the retention setting. " + ex.Message; }
    }

    private void Retention(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!int.TryParse(Days.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int days) || days > 36500)
            throw new FormatException("Choose 0 to 36,500 days.");
        await App.Account.SerializedAsync(async () =>
        {
            int current = (await Core.CallAsync(new { op = "retention" })).GetProperty("days").GetInt32();
            if (days == current) return false;
            if (Draupnir.Retention.Shorter(current, days) && !Dialogs.Confirm(this,
                $"Change retention from {(current == 0 ? "unlimited" : current + " days")} to {days} days? Maintenance can expire older unpinned, unlabeled history. The change reaches other devices on sync."))
                return false;
            try { await Core.CallAsync(new { op = "retention", days, expectedDays = current }, command); }
            catch (CoreException ex) when (ex.Code == "stale" && ex.CurrentDays is int actual)
            {
                retention = actual;
                Days.Text = actual.ToString(CultureInfo.InvariantCulture);
                Status.Text = $"Retention changed to {actual} days (0 means unlimited). Nothing was saved. Review the current value and decide again.";
                return false;
            }
            retention = days;
            App.Refresh();
            Status.Text = "Retention saved.";
            return true;
        });
    });

    internal static void RefreshStorage() => open?.ShowStorage();

    private static StoragePaths CurrentFolders => new(Current.Blobs, Current.Archive);

    private void ShowStorage()
    {
        BlobsPath.Text = App.StorageKnown ? CurrentFolders.ImagesText : "Unconfirmed";
        ArchivePath.Text = App.StorageKnown ? CurrentFolders.ArchiveText ?? "Off. Expired history is deleted." : "Unconfirmed";
        ArchiveOff.IsEnabled = GrantButton.IsEnabled = App.StorageKnown && Current.Archive != null;
    }

    private void ChooseBlobs(object sender, RoutedEventArgs e) => Run(() => MoveStorageAsync(images: true));
    private void ChooseArchive(object sender, RoutedEventArgs e) => Run(() => MoveStorageAsync(images: false));
    private void TurnOffArchive(object sender, RoutedEventArgs e) => Run(() => MoveStorageAsync(images: false, disable: true));

    private async Task MoveStorageAsync(bool images, bool disable = false)
    {
        if (!await App.ReadStorageAsync()) return;
        var before = CurrentFolders;
        string? child = null;
        bool shared = false;
        if (!disable)
        {
            var picker = new OpenFolderDialog { Title = "Choose a parent folder for a private Draupnir subfolder" };
            if (Modal.ShowPicker(this, () => picker.ShowDialog(this)) != true) return;
            string parent = StorageFolder.Local(picker.FolderName);
            shared = SecureFolder.Shared(parent);
            child = Path.Combine(parent, images ? "Draupnir Images" : "Draupnir Archive");
            if (Path.Exists(child)) child = StorageFolder.Local(child);
        }
        var after = images ? before with { Blobs = child! } : before with { Archive = child };
        if (before.SameFolders(after)) return;
        var move = new StorageMove(before, after);
        move.Validate(StorageFolder.FinalPath(ProfileStore.DefaultRoot));
        if (child != null && Path.Exists(child)) SecureFolder.RequireEmptyPrivate(child);
        if (move.Disabling && !move.MayDisable(await ArchiveClient.SearchAsync("", 1, null)))
            throw new InvalidOperationException("The archive is not confirmed empty. Reconnect it or move it to another folder.");
        string question = $"Images now\n{before.ImagesText}\nImages after\n{after.ImagesText}\n\nArchive now\n{before.ArchiveText ?? "Off"}\nArchive after\n{after.ArchiveText ?? "Off"}\n\n" +
            (move.Disabling ? "Turn off archiving? Expired history will be deleted." :
            "Use this private folder? Files are copied and checked before the switch. Existing folder permissions stay unchanged.") +
            (shared ? "\nOther accounts may have access to the parent folder. Check its permissions before proceeding." : "");
        command.ThrowIfCancellationRequested();
        if (!Dialogs.Confirm(this, question)) return;
        await AuthenticateAsync();
        command.ThrowIfCancellationRequested();
        if (!await App.ReadStorageAsync()) return;
        if (!before.SameFolders(CurrentFolders))
            throw new InvalidOperationException("The storage folders changed. Review them and try again.");
        command.ThrowIfCancellationRequested();
        if (child != null)
        {
            string parent = Path.GetDirectoryName(child)!;
            if (!StorageFolder.Same(parent, StorageFolder.Local(parent)) || shared != SecureFolder.Shared(parent))
                throw new IOException("The destination changed. Review it and try again.");
            SecureFolder.Create(child);
            SecureFolder.RequireEmptyPrivate(child);
        }
        // A failure can arrive after the database switched. Reconcile both outcomes
        // before reporting what happened, without comparing to the picker spelling.
        string cleanup;
        try
        {
            var problems = await StoragePaths.ApplyAsync(after.Blobs, after.Archive, command);
            App.Problems.Cleanup("paths", problems);
            cleanup = string.Join(" ", problems.Select(problem => problem.Message));
        }
        catch (Exception ex)
        {
            if (!await App.ReadStorageAsync())
                throw new IOException("Check the storage problem before changing folders again. " + ex.Message, ex);
            if (!before.SameFolders(CurrentFolders))
                throw new IOException("Storage folders changed despite an error. Review the active folders. " + ex.Message, ex);
            throw;
        }
        if (!await App.ReadStorageAsync()) Status.Text = "Check the storage problem before changing folders again.";
        else Status.Text = ((before.SameFolders(CurrentFolders) ? "Storage folders unchanged." : "Storage folders updated.") + " " + cleanup).TrimEnd();
    }

    private void Grant(object sender, RoutedEventArgs e) => Run(async () =>
    {
        if (!Dialogs.Confirm(this, "Allow local agents to search and restore archived history for 15 minutes?")) return;
        await AuthenticateAsync();
        await Core.CallAsync(new { op = "grantArchive" }, command);
        App.RefreshActivity();
        Status.Text = "Archive access granted for 15 minutes.";
    });

    private void RefreshSync()
    {
        Updates.IsEnabled = App.Keys != null && !App.Account.Review && App.UpdatesUnavailable == null;
        bool paired = Current.SyncConfig != null;
        SyncTab.IsEnabled = StorageTab.IsEnabled = App.Keys != null && !busy;
        if (!App.SyncActive && Devices.Children.Count != 0)
        {
            deviceRequest++;
            Devices.Children.Clear();
        }
        NewSync.Visibility = paired ? Visibility.Collapsed : Visibility.Visible;
        Paired.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
        // A revoked device can only forget its pairing.
        var usable = App.SyncRevoked ? Visibility.Collapsed : Visibility.Visible;
        PairedActions.Visibility = usable;
        DeviceSection.Visibility = PairButton.Visibility = App.SyncActive ? Visibility.Visible : Visibility.Collapsed;
        NewSync.IsEnabled = PairedActions.IsEnabled = App.Keys != null && !App.Account.Review && !App.Account.Interrupted;
        Enrollment.Visibility = Current.EnrollmentDigest == null ? Visibility.Collapsed : Visibility.Visible;
        SyncStatus.Text = App.SyncRevoked ? "This device was revoked. Forget the pairing on this device to pair it again." : App.SyncStatus;
        SyncDevice.Text = paired ? $"{Origin(Current.SyncConfig!)}\nThis device  {Current.DeviceId}" : "";
        Enable.Content = Current.SyncEnabled ? "Disable sync" : "Enable sync";
        VaultButton.Content = App.Vault switch
        {
            VaultState.RestartRequired => "Restart to check Sensitive Vault",
            VaultState.NotSetUp => "Set up Sensitive Vault…",
            VaultState.Unverified when App.HelloNeedsReview => "Review recovered settings before checking Windows Hello",
            VaultState.Unverified => "Check Windows Hello again…",
            _ => "Reset Sensitive Vault…"
        };
        VaultButton.IsEnabled = App.Keys != null && App.Vault != VaultState.RestartRequired && !App.HelloNeedsReview;
    }

    // A configuration that cannot be read is dropped when settings load (Preferences.Validated).
    private static string Origin(string config) => SyncAccount.Origin(config) ?? throw new FormatException("That is not a pairing code.");

    // A vault that cannot be opened here cannot confirm anyone, so the Windows password does.
    private async Task AuthenticateAsync()
    {
        command.ThrowIfCancellationRequested();
        await VaultLock.VerifyUserAsync(App.Vault is VaultState.Ready or VaultState.Unverified ? App.Keys?.Vault : null, this, command);
        command.ThrowIfCancellationRequested();
    }

    private void Bootstrap(object sender, RoutedEventArgs e) => Run(async () =>
    {
        long generation = App.Account.Generation;
        string url = SyncAccount.ValidateOrigin(Worker.Text.Trim());
        if (!Dialogs.Confirm(this, $"Create a new encrypted history account for {url}?")) return;
        await AuthenticateAsync();
        await App.Account.EnrollAsync(url, join: false, generation, command);
        command.ThrowIfCancellationRequested();
        Dialogs.Enrollment(this, Desktop, Current.DeviceId!, Current.EnrollmentDigest!, command);
        Status.Text = "Enroll on the Worker before enabling sync.";
    });

    private void ShowEnrollment(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await AuthenticateAsync();
        if (Current.EnrollmentDigest is { } digest && Current.DeviceId is { } id)
            Dialogs.Enrollment(this, Desktop, id, digest, command);
    });

    // The pairing code (or a full configuration from a recovery copy) is only the input: the core
    // creates this device's own credential and returns the configuration to keep.
    private void Join(object sender, RoutedEventArgs e) => Run(async () =>
    {
        long generation = App.Account.Generation;
        var code = Dialogs.PairingInput(this)?.Trim();
        if (code == null || !Dialogs.Confirm(this, $"Join the synced history at {Origin(code)}? Sync stays off until you turn it on.")) return;
        await AuthenticateAsync();
        await App.Account.EnrollAsync(code, join: true, generation, command);
        Status.Text = "Paired. Turn on sync when you are ready.";
    });

    private void ToggleSync(object sender, RoutedEventArgs e) => Run(async () =>
    {
        long generation = App.Account.Generation;
        if (!Current.SyncEnabled)
        {
            if (!Dialogs.Confirm(this, $"Sync existing and future encrypted history with {Origin(Current.SyncConfig!)}?")) return;
            await AuthenticateAsync();
        }
        await App.Account.SetEnabledAsync(!Current.SyncEnabled, generation);
        Status.Text = Current.SyncEnabled ? "Sync enabled." : "Sync disabled.";
        if (App.SyncActive) await LoadDevicesAsync();
    });

    // A one-time pairing code, valid for ten minutes, shown as a QR code only.
    private void Pair(object sender, RoutedEventArgs e) => Run(async () =>
    {
        long generation = App.Account.Generation;
        if (!Dialogs.Confirm(this, "Create a one-time pairing code? The device that uses it gets access to your synced history.")) return;
        await AuthenticateAsync();
        var result = await App.Account.RequestAsync("pair", generation, session: command);
        command.ThrowIfCancellationRequested();
        Dialogs.Pairing(this, Desktop, result.Text("code"), DateTimeOffset.FromUnixTimeSeconds(result.Number("expires")), command);
        command.ThrowIfCancellationRequested();
        await LoadDevicesAsync();
    });

    private async void RefreshDevices(object sender, RoutedEventArgs e) => await LoadDevicesAsync();

    // The account's devices from the relay, each with Revoke. Loading never blocks other actions.
    private Task LoadDevicesAsync() => ShelfView.LoadIfVisibleAsync(open == this && IsVisible, LoadVisibleDevicesAsync);

    private async Task LoadVisibleDevicesAsync()
    {
        Devices.Children.Clear();
        long request = ++deviceRequest;
        if (!App.SyncActive) return;
        long generation = App.Account.Generation;
        bool Stale() => request != deviceRequest || !App.SyncActive || generation != App.Account.Generation || open != this;
        Devices.Children.Add(new TextBlock { Text = "Loading…", Foreground = Muted });
        try
        {
            var items = (await App.Account.RequestAsync("devices", generation, session: lifetime.Token)).GetProperty("items").EnumerateArray().ToList();
            if (Stale()) return;
            Devices.Children.Clear();
            foreach (var device in items.OrderByDescending(item => item.Flag("current") || IsThisDevice(item.Text("id"))))
                Devices.Children.Add(DeviceRow(device));
        }
        catch (Exception ex)
        {
            if (Stale()) return;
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
        long generation = App.Account.Generation;
        string question = self
            ? "Revoke this device? It stops syncing and forgets its pairing. Its history stays here. Unsent changes wait for the same account."
            : $"Revoke {name}? It can no longer sync. The history already on it stays there.";
        if (!Dialogs.Confirm(this, question, "Revoke", "Cancel")) return;
        await AuthenticateAsync();
        if (self) await App.Account.ForgetAsync(generation, id, command);
        else await App.Account.RequestAsync("revoke", generation, id, command);
        Status.Text = self ? "This device was revoked and its pairing forgotten." : $"{name} was revoked.";
        await LoadDevicesAsync();
    }

    private void Forget(object sender, RoutedEventArgs e) => Run(async () =>
    {
        await App.ForgetPairingAsync(this);
        if (Current.SyncConfig == null) Status.Text = "The pairing on this device was forgotten.";
    });
}
