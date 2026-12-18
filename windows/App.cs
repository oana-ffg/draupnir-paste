using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Velopack;
using Velopack.Locators;

namespace Draupnir;

internal sealed class App : Application
{
    internal const string StartupProblem = "startup";
    private const string VaultProblem = "vault", SyncProblem = "sync",
        MaintainProblem = "maintain-failed", UpdateFeedProblem = "updates", UpdatePackageProblem = "update-package", OldHelloKeyProblem = "old-hello-key", CliPathProblem = "cli-path",
        KeyRepairProblem = "key-repair", HelloCheckProblem = "hello-check";

    private static readonly ProfileStore store = new(ProfileStore.DefaultRoot, new UserDataProtector());
    private static Drawer drawer = null!;
    private static TrayIcon? tray;
    internal static AttentionOverlay Overlay { get; } = new(() => tray?.Update());
    internal static bool CloseMenuForShelf() => tray?.CloseMenuForShelf() == true;
    private static readonly DispatcherTimer syncTimer = new(), maintenanceTimer = new() { Interval = TimeSpan.FromHours(1) };
    private static readonly SyncSchedule sync = new(TimeProvider.System);
    private static bool updating, servicesStarted, preparing;
    private static FileStream? profileLock;

    internal static Problems Problems { get; } = new(TimeProvider.System);
    internal static Deletions Deletions { get; } = new(item => item.ApplyAsync(), Problems);
    private static readonly Preferences defaults = new();
    private static readonly SyncWake wake = new(TimeProvider.System);
    private static AccountCoordinator? account;
    internal static AccountCoordinator Account => account ?? throw new InvalidOperationException("Open the clipboard history first.");
    internal static Preferences Preferences => account?.Value ?? defaults;
    // Set once the history is open; null while startup is blocked by a problem.
    internal static Keys? Keys { get; private set; }
    internal static VaultState Vault { get; private set; }
    internal static bool VaultReady => Vault == VaultState.Ready;
    internal static string SyncStatus { get; private set; } = "Off";
    // What a newest-first catch-up has yet to bring, from the last sync that succeeded; null when no
    // clip is missing. The shelf shows a loading card for it while sync is active.
    internal static SyncLoading? SyncLoading { get; private set; }
    // Sync is turned on, paired, and the relay has not rejected this device.
    internal static bool SyncActive => Keys != null && account is { Active: true };
    internal static bool SyncRevoked => account is { Revoked: true };

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--ocr-worker"]) return ImageWorker.RunAsync().GetAwaiter().GetResult();
        if (args is ["--test-ocr"]) return ImageWorker.TestAsync().GetAwaiter().GetResult();
        VelopackApp.Build()
            // A package is applied only through CheckUpdates, after SignedUpdateSource verified it.
            .SetAutoApplyOnStartup(false)
            // Updates leave the PATH alone: the user may have removed the folder (CliPath).
            .OnAfterInstallFastCallback(_ => CliPath.Add(InstallFolder, install: true))
            .OnBeforeUninstallFastCallback(_ => Uninstall())
            .Run();
        // One instance per user, decided before anything touches the history database.
        using var owner = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(true, @"Local\Draupnir.Paste." + owner.User!.Value, out var first);
        if (!first && args is not ["--benchmark", ..]) return 0;
        // Avoid keeping a graphics driver context for a usually hidden shelf.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show("Draupnir stopped after an unexpected " + e.Exception.GetType().Name + ".", "Draupnir");
            e.Handled = true;
            app.Shutdown(1);
        };
        return app.Run();
    }

    // Installed by Velopack's setup, so it has an install folder and can update; not a portable copy.
    internal static bool Installed => VelopackLocator.Current is { CurrentlyInstalledVersion: not null, IsPortable: false };

    // The installed app's stable "current" folder, which also holds draupnir.exe across updates.
    private static string InstallFolder =>
        VelopackLocator.Current.AppContentDir ?? throw new InvalidOperationException("Velopack did not find the install folder.");

    // Undo what the app registered for this Windows user. Every step runs even when one fails.
    private static void Uninstall()
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("The app's own path is unknown.");
        var failures = new List<Exception>();
        foreach (var step in new Action[] { () => CliPath.Remove(InstallFolder), () => StartWithWindows.Remove(exe), Identity.Remove })
        {
            try { step(); }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count > 0) throw new AggregateException("Draupnir could not undo all of its registrations.", failures);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--benchmark", ..])
        {
            if (e.Args.Length > 2) Shutdown(2);
            else await Benchmark(e.Args.ElementAtOrDefault(1));
            return;
        }
        try
        {
            SecureFolder.Create(store.Root);
            try { profileLock = store.Lock(); }
            catch (IOException ex)
            {
                throw new IOException("Cannot lock this profile. Close Draupnir in any other Windows session and check the data folder.", ex);
            }
            drawer = new Drawer();
            MainWindow = drawer;
            tray = new TrayIcon(drawer);
            Problems.Changed += () => Current.Dispatcher.InvokeAsync(() => tray?.Update());
            Problems.Announce += problem => Current.Dispatcher.InvokeAsync(() => tray?.Balloon(problem.Text, warning: true));
            var review = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            review.Tick += (_, _) => Problems.Review();
            review.Start();
            var updates = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
            updates.Tick += async (_, _) => await CheckUpdates();
            updates.Start();
            await PrepareAsync();
            await CheckUpdates();
        }
        catch (Exception ex)
        {
            // Only the data folder, tray icon or shelf window can fail here, and without them
            // nothing else can show the problem.
            MessageBox.Show("Could not start Draupnir. " + ex.Message, "Draupnir", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    // Exercise the real drawer and SQLCipher without the user's profile, IPC or clipboard.
    private async Task Benchmark(string? reportPath)
    {
        // A later recovery can clear the problem before we take the sample.
        Problem? firstProblem = null;
        void RememberProblem() => firstProblem ??= Problems.Current.FirstOrDefault();
        void CheckProblems()
        {
            if (firstProblem is { } problem)
                throw new InvalidOperationException($"Benchmark failed ({problem.Key}): {problem.Text}");
        }

        Problems.Changed += RememberProblem;
        try
        {
            string root = Directory.CreateTempSubdirectory("DraupnirBenchmark-").FullName;
            var key = RandomNumberGenerator.GetBytes(32);
            await Core.CallAsync(new { op = "open", db = Path.Combine(root, "history.sqlite"), blobs = root, key, device = "Benchmark" });
            Keys = new(key, null, null);
            await Core.CallAsync(new { op = "capture", kind = "text", text = "Benchmark", source = "Benchmark" });
            drawer = new Drawer();
            var stopwatch = Stopwatch.StartNew();
            await drawer.OpenAsync();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            long open = stopwatch.ElapsedMilliseconds;
            CheckProblems();
            if (!drawer.IsVisible)
                throw new InvalidOperationException("Benchmark failed: the shelf did not become visible.");
            var cards = drawer.Shelf.Children;
            if (cards.Count != 1 || cards[0] is not FrameworkElement { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 })
                throw new InvalidOperationException($"Benchmark expected one visible card with positive dimensions (card count: {cards.Count}).");
            drawer.Dismiss();
            await Task.Delay(1500);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var rss = Process.GetCurrentProcess().WorkingSet64;
            CheckProblems();
            string report = $"open_ms={open} idle_bytes={rss}";
            reportPath ??= Path.Combine(root, "result.txt");
            using (var file = new StreamWriter(new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write)))
                file.Write(report);
            Console.WriteLine(report);
            Shutdown(rss > 100L * 1024 * 1024 ? 1 : 0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            Shutdown(1);
        }
        finally { Problems.Changed -= RememberProblem; }
    }

    // Before open there is exactly one writer. Never let a second problem action,
    // a stale Settings window or a partially completed move reopen the same core.
    private static async Task PrepareAsync(bool fresh = false)
    {
        if (preparing || Keys != null) throw new InvalidOperationException("The profile is already opening or open.");
        preparing = true;
        try
        {
            if (fresh && !Dialogs.Confirm(null, "Start with an empty clipboard history? Your history, keys, local images, settings and pairing " +
                "will move together to a dated recovery folder inside the data folder. External folders stay where they are. " +
                "Nothing is deleted. This device will be unpaired and capture paused. The old device may still need revocation from another device.",
                "Start fresh", "Cancel")) return;
            SettingsWindow.CloseForRecovery();
            if (account != null) account.Changed -= AccountChanged;
            account = null;
            Problems.Attach(null);
            string? aside;
            try { aside = fresh ? store.MoveAside(DateTime.Now, SecureFolder.Create) : store.ResumeMove(); }
            catch (Exception ex) when (ProfileError(ex))
            {
                Block(CoreCode.StorageUnavailable, "Recovery did not complete. Check the data folder and retry. " + ex.Message, Retry);
                drawer.RegisterShortcut();
                return;
            }
            if (aside != null)
            {
                foreach (var problem in Problems.Current) Problems.Clear(problem.Key);
                Notice("The old profile was moved to " + aside + ".");
            }
            Problems.Attach(store.Incidents);
            CheckCliPath();
            try
            {
                if (SecureFolder.Shared(store.Root))
                    Problems.Report("profile-access", CoreCode.Error, "Other accounts may have access to the profile folder. Check its permissions. " + store.Root);
                else Problems.Clear("profile-access");
            }
            catch (Exception ex)
            {
                Problems.Report("profile-access", CoreCode.Error, "Check the profile folder permissions. " + ex.Message);
            }
            try
            {
                store.MigrateLegacy();
                LoadPreferences();
            }
            catch (Exception ex) when (ProfileError(ex))
            {
                Block(CoreCode.StorageUnavailable, "Draupnir could not convert or read this profile. " + ex.Message, Retry);
                Problems.Report("legacy", ProblemCode.HistoryUnreadable, "Keep this profile aside and start with empty history.", StartFresh);
                drawer.RegisterShortcut();
                return;
            }
            Problems.Clear("legacy");
            drawer.RegisterShortcut();
            await OpenHistoryAsync();
        }
        finally { preparing = false; }
    }

    private static bool ProfileError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        CryptographicException or JsonException or InvalidDataException or InvalidOperationException or OverflowException;

    private static ProblemAction Retry => new("Try again", () => PrepareAsync());
    private static ProblemAction StartFresh => new("Start with an empty history…", () => PrepareAsync(fresh: true));

    private static void NeedsUpgrade()
    {
        const string message = "A newer version of Draupnir wrote this clipboard history. Update the app to open it.";
        if (UpdatesUnavailable == null)
            Block(CoreCode.NewerSchema, message, new("Check for updates", () => CheckUpdates(manual: true)));
        else
            Block(CoreCode.NewerSchema, message + " Automatic updates are unavailable in this copy. Install a newer signed release.",
                new("Open GitHub Releases", () =>
                {
                    Process.Start(new ProcessStartInfo(SignedUpdateSource.Releases) { UseShellExecute = true });
                    return Task.CompletedTask;
                }));
    }

    // Setup puts draupnir.exe on the user PATH once; say so only when that never happened. A
    // folder missing after that was removed by the user, who can add it again in Settings.
    private static void CheckCliPath()
    {
        if (!Installed) return;
        try
        {
            CliPath.RetryBroadcast();
            if (CliPathListed || CliPath.SetUp)
            {
                Problems.Clear(CliPathProblem);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.ComponentModel.Win32Exception)
        {
            Problems.Report(CliPathProblem, CoreCode.Error, "Could not verify or announce the CLI PATH setting. " + ex.Message,
                new("Check PATH again", () => { CheckCliPath(); return Task.CompletedTask; }));
            return;
        }
        Problems.Report(CliPathProblem, CoreCode.Error, "The draupnir command is not on your PATH, so terminals and agents cannot find it.",
            new("Add CLI to PATH", () =>
            {
                AddCliPath();
                Notice(CliPathAdded);
                return Task.CompletedTask;
            }));
    }

    internal const string CliPathAdded = "The draupnir command is on your PATH. Terminals opened from now on can use it.";

    // Add CLI to PATH, from the problem or Settings: also the user's choice to keep it there.
    internal static void AddCliPath()
    {
        CliPath.Add(InstallFolder);
        Problems.Clear(CliPathProblem);
    }

    // Whether the folder is on the PATH now. Only for an installed copy.
    internal static bool CliPathListed
    {
        get
        {
            var (found, error) = CliPath.Listed(InstallFolder);
            const string machine = "machine-path";
            if (error != null)
                Problems.Report(machine, CoreCode.Error, "Could not check the machine PATH. User PATH edits are still available. " + error,
                    Problems.Dismiss(machine));
            else Problems.Clear(machine);
            return found;
        }
    }

    private static void LoadPreferences()
    {
        account = new(store, Core.SyncAsync, TimeProvider.System);
        account.Changed += AccountChanged;
        AccountChanged();
    }

    private static void AccountChanged()
    {
        syncTimer.Stop();
        wake.Clear();
        sync.Reset();
        // Sync was turned off, stopped, revoked, forgotten or reconfigured: nothing arrives until
        // the next sync succeeds and says again what is still missing.
        if (SyncLoading != null)
        {
            SyncLoading = null;
            drawer.Refresh();
        }
        if (!Account.Active)
        {
            if (!Account.Revoked) Problems.Clear(SyncProblem);
            Problems.ReportGroup("sync", []);
        }
        SyncStatus = "Off";
        if (Account.Interrupted)
            Problems.Report("account", CoreCode.StorageUnavailable,
                "A pairing change is unresolved. Sync and maintenance are stopped. A remote credential may still exist.",
                new("Forget pairing…", () => ForgetPairingAsync(null)));
        else Problems.Clear("account");
        if (Account.Review)
            Problems.Report("settings", CoreCode.StorageUnavailable,
                Account.RecoveryNote + " Capture, sync and maintenance are paused.", new("Review recovered settings…", ReviewAsync));
        else Problems.Clear("settings");
        if (Account.StopCode is { } stop)
        {
            SyncStatus = stop switch
            {
                "not_enrolled" => "Enroll the device ID and fingerprint on the Worker, then enable sync again.",
                "update_required" => "Update Draupnir before enabling sync again.",
                "account_key_mismatch" => "The relay has a different account key. Verify the account, forget this pairing and pair again.",
                "account_mismatch" => "This history belongs to a different account. Forget this pairing and pair with the original account.",
                _ => "The sync request was invalid. Check the pairing and app version before enabling sync again."
            };
            ProblemAction review = new("Review sync…", () =>
            {
                SettingsWindow.Open(drawer, sync: true);
                return Task.CompletedTask;
            });
            Problems.Report("sync-stopped", stop, "Sync stopped. " + SyncStatus, stop == "update_required" && UpdatesUnavailable == null
                ? new("Check for updates", () => CheckUpdates(manual: true)) : review);
            return;
        }
        Problems.Clear("sync-stopped");
        if (Account.Revoked)
        {
            SyncStatus = "This device was revoked.";
            Problems.Report(SyncProblem, CoreCode.Unauthorized,
                "This device was revoked. Forget the pairing on this device to pair it again.",
                new("Forget pairing…", () => ForgetPairingAsync(null)));
        }
        else if (SyncActive) RequestSync(SyncTrigger.Now);
        else if (Account.Enrolling)
            SyncStatus = "Enroll the device ID and fingerprint on the Worker before enabling sync.";
    }

    internal static async Task ReviewAsync()
    {
        if (Keys == null) throw new InvalidOperationException("Open the clipboard history first.");
        if (Account.Interrupted) throw new InvalidOperationException("Resolve the interrupted pairing first.");
        var token = drawer.Session;
        if (!await ReadStorageAsync()) throw new IOException("Check the active storage folders before reviewing these settings.");
        var value = Preferences;
        var folders = new StoragePaths(value.Blobs, value.Archive);
        var origin = value.SyncConfig == null ? "None" : SyncAccount.Origin(value.SyncConfig);
        async Task<long> Days() => (await Core.CallAsync(new { op = "retention" }, token)).Number("days");
        long days = await Days();
        token.ThrowIfCancellationRequested();
        if (!Dialogs.Confirm(null, $"Review recovered settings\n\n{Account.RecoveryNote}\n\n" +
            $"Excluded apps\n{string.Join(", ", value.Denylist)}\n\nPairing\n{origin}\nImages\n{folders.ImagesText}\nArchive\n{folders.ArchiveText ?? "Off"}\n" +
            $"Retention\n{(days == 0 ? "Unlimited" : days + " days")}\n\nResume maintenance, including expiry? Capture, sync and automatic updates stay off until you enable them.",
            "Accept and resume maintenance", "Keep paused")) return;
        if (await Days() != days || !await ReadStorageAsync() || Preferences != value)
            throw new InvalidOperationException("Settings changed. Review them again.");
        token.ThrowIfCancellationRequested();
        Account.ConfirmReview();
        if (Vault == VaultState.Unverified) ReportUnverified("Windows Hello could not verify the saved key.");
        await MaintainAsync();
    }

    // Open the history. Each phase fails on its own: choosing the key copy and opening the
    // database leave the app running with a problem that says what to do; the services started
    // afterwards report their own failures and never undo an open history (AR-W14).
    private static async Task OpenHistoryAsync()
    {
        Keys keys;
        KeySelection? selection = null;
        bool created = false;
        try
        {
            if (store.MissingDatabase || !store.HasHistory && Preferences.SyncConfig != null)
            {
                Block(ProblemCode.HistoryUnreadable, "The history database is missing but other profile data remains. " +
                    "Restore the complete set and restart, or park it for recovery.", StartFresh);
                return;
            }
            bool exists = store.HasHistory;
            selection = await store.Keys.SelectAsync(HistoryCheck.For(store.Database));
            if (selection.Keys == null)
            {
                if (exists || selection.Damaged.Count > 0 || selection.Unopenable)
                {
                    Block(ProblemCode.HistoryUnreadable, selection.Unopenable ? "No copy of the history key file opens your clipboard history."
                        : selection.Damaged.Count > 0 ? "The key file of your clipboard history is damaged, and so are its backups."
                        : "The key file of your clipboard history is missing.", StartFresh);
                    return;
                }
                keys = store.Keys.Create(new Keys(RandomNumberGenerator.GetBytes(32), null, null));
                created = true;
            }
            else
            {
                keys = selection.Keys;
            }
        }
        catch (CoreException ex) when (ex.Code == CoreCode.NewerSchema) { NeedsUpgrade(); return; }
        catch (Exception ex) when (ex is CoreException || ProfileError(ex))
        {
            Block(ex is CoreException core ? core.Code : CoreCode.StorageUnavailable,
                "Draupnir could not check the key file of your clipboard history. " + ex.Message, Retry);
            return;
        }
        var (vault, lost) = await VaultOnOpenAsync(keys, selection);
        JsonElement reply;
        try
        {
            // The profile can have a short parent name. Resolve only the local profile:
            // a saved external drive may be offline and must not prevent opening history.
            if (!Directory.Exists(store.Images) && (StorageFolder.Same(Preferences.Blobs, store.Images) ||
                StorageFolder.Same(Preferences.Blobs, Path.Combine(StorageFolder.FinalPath(store.Root), "images"))))
                SecureFolder.Create(store.Images);
            reply = await Core.CallAsync(new { op = "open", db = store.Database, blobs = Preferences.Blobs, archive = Preferences.Archive,
                key = keys.Key, device = Preferences.Device, publicKey = vault == VaultState.Ready ? keys.PublicKey : null });
        }
        catch (CoreException ex) when (ex.Code == CoreCode.NewerSchema)
        {
            NeedsUpgrade();
            return;
        }
        catch (CoreException ex) when (ex.Code == CoreCode.Unauthorized)
        {
            Block(ProblemCode.HistoryUnreadable, "The history key file does not open this clipboard history.", StartFresh);
            return;
        }
        catch (Exception ex)
        {
            Block(ex is CoreException core ? core.Code : CoreCode.StorageUnavailable,
                "Draupnir could not open your clipboard history. " + ex.Message, Retry);
            return;
        }
        Keys = keys;
        Problems.Clear(StartupProblem);
        if (!created)
        {
            try { RepairKeys(selection); }
            catch (Exception ex) when (ProfileError(ex))
            {
                Problems.Report(KeyRepairProblem, CoreCode.StorageUnavailable, "The history opened but its key copies could not be repaired. " +
                    "Check disk space and restart. " + ex.Message, Problems.Dismiss(KeyRepairProblem));
            }
        }
        ShowVaultState(reply, vault, lost);
        Problems.ReportGroup("open", reply.Problems());
        try
        {
            await ReadStorageAsync();
            AccountChanged();
            bool starting = !servicesStarted;
            StartServices();
            if (created && Vault == VaultState.NotSetUp && Problems.Current.FirstOrDefault(problem => problem.Key == VaultProblem) is { } offer &&
                Dialogs.Confirm(null, "Set up the Sensitive Vault? It keeps passwords and keys you copy encrypted behind Windows Hello or your Windows password. " +
                    "Without it they stay on this computer only, masked in the history.", "Set up", "Not now"))
                await Problems.RunAsync(offer);
            if (starting)
            {
                await MaintainAsync();
                await Identity.RegisterAsync();
                Problems.Clear("services");
            }
        }
        catch (Exception ex)
        {
            // The history is open; only a service failed.
            Problems.Report("services", ex is CoreException core ? core.Code : CoreCode.Error,
                "Draupnir opened your history, but a background service failed to start. " + ex.Message, Problems.Dismiss("services"));
        }
    }

    // Make the chosen key copy current and say what was repaired. Newer key copies of a vault
    // reset that never committed are set aside, and their unused Windows Hello keys removed.
    private static void RepairKeys(KeySelection selection)
    {
        var kept = store.Keys.Commit(selection);
        foreach (var unused in selection.Superseded)
            if (unused.Vault?.HelloId is Guid id && id != selection.Keys!.Vault?.HelloId) DeleteHelloKey(id);
        if (kept.Count == 0 && selection.Damaged.Count == 0 && selection.Source == store.Keys.Path) return;
        Problems.Report(KeyRepairProblem, CoreCode.StorageUnavailable,
            $"The history key file was repaired from {Path.GetFileName(selection.Source)}." +
            (selection.Damaged.Count > 0 ? " Damaged copies: " + string.Join(", ", selection.Damaged) + "." : "") +
            (kept.Count > 0 ? " Copies that did not fit were set aside in the data folder: " + string.Join(", ", kept.Select(Path.GetFileName)) + "." : ""),
            Problems.Dismiss(KeyRepairProblem));
    }

    // How the vault opens: Ready only when this device holds the key the history is bound to and,
    // for Windows Hello, that key still exists (checked without a prompt). Otherwise the history
    // opens without a vault key, so new possible secrets stay masked in history (AR-W11).
    private static async Task<(VaultState State, string? Reason)> VaultOnOpenAsync(Keys keys, KeySelection? selection)
    {
        if (selection?.Fit == KeyFit.VaultMissing)
            return (VaultState.Lost, selection.VaultDamaged ? "Its key in the key file is damaged." : "The key file no longer holds its key.");
        if (selection?.Fit == KeyFit.VaultMismatch) return (VaultState.Lost, "The key file holds a different vault key than this history.");
        if (keys.Vault == null) return (VaultState.NotSetUp, null);
        if (keys.Vault.HelloId is not Guid id) return (VaultState.Ready, null);
        bool retry;
        try { retry = Account.TakeHelloRetry(id); }
        catch (Exception ex) when (ProfileError(ex))
        {
            return (VaultState.Unverified, "Could not clear the Windows Hello retry request. " + ex.Message);
        }
        return await VaultAccess.CheckHelloAsync(() => HelloVault.Exists(id),
            retry ? () => VaultLock.UnlockAsync(keys.Vault, null, drawer.Session) : null);
    }

    private static void Block(string code, string message, ProblemAction action)
    {
        Keys = null;
        Problems.Report(StartupProblem, code, message, action);
    }

    private static void ShowVaultState(JsonElement reply, VaultState expected, string? lost)
    {
        Problems.Clear(HelloCheckProblem);
        Vault = expected == VaultState.Ready && reply.Text("vault") != "ready" ? VaultState.Lost : expected;
        switch (Vault)
        {
            case VaultState.Ready:
                Problems.Clear(VaultProblem);
                break;
            case VaultState.Unverified:
                ReportUnverified(lost);
                break;
            case VaultState.NotSetUp:
                Problems.Report(VaultProblem, CoreCode.VaultUnavailable,
                    "The Sensitive Vault is not set up. Possible secrets are kept on this computer only, masked.",
                    new("Set up Sensitive Vault…", () => SetUpVaultAsync(null)));
                break;
            default:
                ReportVaultLost(lost ?? reply.Text("vaultReason"));
                break;
        }
    }

    internal static bool HelloNeedsReview => Vault == VaultState.Unverified && Account.Review;

    private static void ReportUnverified(string? reason)
    {
        string message = reason + " Vault entries are unchanged. New possible secrets stay masked on this computer.";
        if (HelloNeedsReview)
            Problems.Report(VaultProblem, CoreCode.VaultUnavailable, message + " Review recovered settings before checking Windows Hello again.");
        else
            Problems.Report(VaultProblem, CoreCode.VaultUnavailable, message, new("Check Windows Hello again…", () => SetUpVaultAsync(null)));
    }

    private static void ReportVaultLost(string reason) =>
        Problems.Report(VaultProblem, CoreCode.VaultUnavailable,
            "The Sensitive Vault cannot be opened on this computer. " + reason + " Its entries cannot be read; possible secrets are kept on " +
            "this computer only, masked. If you have an earlier copy of keys.dat, put it in the Draupnir data folder and restart Draupnir instead of resetting.",
            new("Reset Sensitive Vault…", () => SetUpVaultAsync(null)));

    internal static async Task VaultLostAsync(string reason)
    {
        if (Vault == VaultState.RestartRequired) return;
        await DisableVaultAsync(VaultState.Lost, reason);
    }

    private static async Task DisableVaultAsync(VaultState state, string reason)
    {
        Vault = state;
        drawer.LockVault();
        try { await Core.CallAsync(new { op = "vaultDisable" }); }
        catch (Exception ex)
        {
            // Never run capture with a public key we know cannot be decrypted.
            drawer.Stop();
            Problems.Report(VaultProblem, CoreCode.VaultUnavailable,
                "Could not disable the unusable vault. Clipboard services stopped. Restart Draupnir. " + ex.Message);
            return;
        }
        if (state == VaultState.Lost) ReportVaultLost(reason);
        else Problems.Report(VaultProblem, CoreCode.VaultUnavailable, reason);
    }

    // Create a new vault key pair behind Windows Hello or the Windows password and bind it to the
    // history (VaultTransition). The drawer's unlocked session ends either way.
    internal static async Task SetUpVaultAsync(Window? owner)
    {
        var keys = Keys ?? throw new InvalidOperationException("Open the clipboard history first.");
        if (Vault == VaultState.Unverified)
        {
            if (HelloNeedsReview) throw new InvalidOperationException("Review recovered settings before checking Windows Hello again.");
            var token = drawer.Session;
            if (!Dialogs.Confirm(owner, "Check the saved key with Windows Hello? No entries will be deleted. " +
                "Restart Draupnir after this check. If Windows cannot verify the key silently, it will ask once more at that launch.",
                "Check again", "Cancel")) return;
            token.ThrowIfCancellationRequested();
            using (await VaultLock.UnlockAsync(keys.Vault!, owner, token)) { }
            token.ThrowIfCancellationRequested();
            if (Vault != VaultState.Unverified || Keys != keys) return;
            Save(Preferences with { RetryHello = keys.Vault!.HelloId });
            Problems.Report(VaultProblem, CoreCode.VaultUnavailable,
                "Windows Hello verified the key. Restart Draupnir to enable the Sensitive Vault. Until then possible secrets stay masked locally.");
            Dialogs.Attention("Windows Hello verified the key. Restart Draupnir to enable the Sensitive Vault.");
            return;
        }
        drawer.LockVault();
        Keys? next;
        try { next = await vaultTransition.RunAsync(keys, Vault, new VaultSetup(owner, drawer.Session)); }
        catch (VaultCommitUncertainException ex)
        {
            await DisableVaultAsync(VaultState.RestartRequired, ex.Message);
            throw;
        }
        if (next == null) return;
        drawer.LockVault();
        Keys = next;
        Vault = VaultState.Ready;
        if (vaultTransition.BackupFailure is { } failure)
            Problems.Report(KeyRepairProblem, CoreCode.StorageUnavailable,
                "The new Sensitive Vault key is active, but its backup failed. Check storage and restart to repair it. " + failure.Message,
                Problems.Dismiss(KeyRepairProblem));
        Problems.Clear(VaultProblem);
    }

    private static readonly VaultTransition vaultTransition = new(store.Keys);

    private static void DeleteHelloKey(Guid id)
    {
        try { HelloVault.Delete(id); }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            Problems.Report(OldHelloKeyProblem, CoreCode.Error,
                "Windows could not remove an unused Windows Hello key of the Sensitive Vault. It can no longer open anything. " + ex.Message,
                Problems.Dismiss(OldHelloKeyProblem));
        }
    }

    // The steps of a vault setup or reset against the core, Windows Hello and dialogs.
    private sealed class VaultSetup(Window? owner, CancellationToken token) : IVaultSetup
    {
        public async Task<long> CountAsync() => (await Core.CallAsync(new { op = "vaultSummary" }, token)).GetProperty("count").GetInt64();

        public bool Confirm(VaultPlan plan)
        {
            token.ThrowIfCancellationRequested();
            string entries = plan.Entries == 1 ? "its 1 entry" : $"its {plan.Entries} entries";
            string message = plan.State switch
            {
                VaultState.Lost => $"Reset the Sensitive Vault? Its key is missing on this computer, so {entries} cannot be read. " +
                    $"Resetting permanently removes {entries} from this history. If you have an earlier copy of " +
                    "keys.dat, cancel, put it in the Draupnir data folder and restart Draupnir instead.",
                _ => $"Reset the Sensitive Vault? This deletes {entries} for good. New secrets use a new key."
            };
            return Dialogs.Confirm(owner, message, plan.Entries > 0 ? $"Delete {plan.Entries} and reset" : "Reset", "Cancel");
        }

        public Task<(VaultKey Private, byte[] Public)> KeypairAsync() => Core.KeypairAsync();

        public Task<WrappedKey> WrapAsync(VaultKey key)
        {
            token.ThrowIfCancellationRequested();
            return VaultLock.WrapAsync(key.Bytes, owner, token);
        }

        public Task CommitAsync(long expectedEntries, byte[] publicKey, VaultKey key) =>
            Core.ResetVaultAsync(expectedEntries, key, token);

        public void DeleteProviderKey(Guid id) => DeleteHelloKey(id);
    }

    private static readonly StorageReader storage = new();
    internal static bool StorageKnown => storage.Known;

    internal static async Task<bool> ReadStorageAsync()
    {
        var failure = await storage.RefreshAsync(StoragePaths.ReadAsync, Account.SetStorage);
        if (failure == null) Problems.Clear("storage-read");
        else Problems.Report("storage-read", CoreCode.StorageUnavailable, failure,
            new("Check folders again", async () => { await ReadStorageAsync(); }));
        SettingsWindow.RefreshStorage();
        return failure == null;
    }

    private static void StartServices()
    {
        if (servicesStarted) return;
        servicesStarted = true;
        drawer.Start();
        SystemEvents.PowerModeChanged += PowerChanged;
        syncTimer.Tick += async (_, _) => await SyncAsync();
        RequestSync(SyncTrigger.Now);
        maintenanceTimer.Tick += async (_, _) => await MaintainAsync();
        maintenanceTimer.Start();
    }

    // Clear temporary copies and unregister the icon while the shelf still owns its HWND.
    private static void StopDesktop()
    {
        account?.SetDesktopStopped(true);
        syncTimer.Stop();
        maintenanceTimer.Stop();
        drawer?.Stop();
        Deletions.DrainAsync().GetAwaiter().GetResult();
        tray?.Dispose();
        tray = null;
    }

    internal static void Quit()
    {
        StopDesktop();
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= PowerChanged;
        StopDesktop();
        profileLock?.Dispose();
        base.OnExit(e);
    }

    internal static void Save(Preferences value)
    {
        if (Keys == null) throw new InvalidOperationException("Finish opening or recovering the history first.");
        Account.Save(value);
    }

    // Slots, deliveries and grants affect only Activity. They never wake sync.
    public static void RefreshActivity() => Current.Dispatcher.InvokeAsync(drawer.RefreshActivity);

    // The history changed on this device.
    public static void Refresh() => Current.Dispatcher.InvokeAsync(() =>
    {
        drawer.Refresh();
        RequestSync(SyncTrigger.Change);
    });

    // A short message about something the person just did: in the drawer while it is open,
    // otherwise as a notification.
    internal static void Notice(string message) => Current.Dispatcher.InvokeAsync(() =>
    {
        if (drawer is { IsVisible: true }) drawer.Status.Text = message;
        else tray?.Balloon(message, warning: false);
    });

    private static void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Current.Dispatcher.InvokeAsync(() => RequestSync(SyncTrigger.Now));
    }

    // Expire, archive and clean up. Each call does a bounded batch; while more work waits, the
    // next batch follows a second later, otherwise in an hour.
    private static async Task MaintainAsync()
    {
        if (!Account.MaintenanceAllowed) return;
        maintenanceTimer.Stop();
        var next = TimeSpan.FromHours(1);
        try
        {
            var reply = await Core.FileWorkAsync(new { op = "maintain", syncEnabled = Account.PreservePending });
            var found = reply.Problems();
            Problems.Clear(MaintainProblem);
            Problems.ReportGroup("maintain", found);
            // The core retries a clip it cannot archive with its own backoff; repeating now would spin.
            if (reply.Flag("more") && !found.Any(problem => problem.Code == ProblemCode.ArchiveFailed)) next = TimeSpan.FromSeconds(1);
        }
        // Another maintenance pass or a storage move is running.
        catch (CoreException ex) when (ex.Code == CoreCode.Busy) { next = TimeSpan.FromSeconds(30); }
        catch (Exception ex)
        {
            Problems.Report(MaintainProblem, ex is CoreException core ? core.Code : CoreCode.Error, "History maintenance failed. " + ex.Message);
        }
        finally
        {
            maintenanceTimer.Interval = next;
            if (!Account.DesktopStopped) maintenanceTimer.Start();
        }
    }

    // Ask for a sync: when the shelf opens, after a local change, on resume and when sync is
    // turned on. The schedule decides when it runs.
    internal static void RequestSync(SyncTrigger trigger)
    {
        if (servicesStarted && SyncActive) Arm(sync.Request(trigger));
    }

    private static void Arm(TimeSpan? delay)
    {
        if (!SyncActive || delay is not { } wait) return;
        syncTimer.Stop();
        syncTimer.Interval = wake.Request(wait, Account.NotBefore);
        syncTimer.Start();
    }

    private static async Task SyncAsync()
    {
        syncTimer.Stop();
        if (!SyncActive) return;
        var remaining = wake.Remaining(Account.NotBefore);
        if (remaining > TimeSpan.Zero) { Arm(remaining); return; }
        wake.Clear();
        if (!sync.Start()) return;
        long generation = Account.Generation;
        SyncStatus = "Syncing…";
        try
        {
            var reply = await Account.RequestAsync("sync", generation);
            if (Superseded(generation)) return;
            var loading = SyncReport.Loading(reply);
            Problems.Clear(SyncProblem);
            Problems.ReportGroup("sync", SyncReport.Problems(reply, DateTimeOffset.UtcNow));
            SyncStatus = $"Last synced at {DateTime.Now:t}";
            SyncLoading = loading;
            drawer.Refresh();
            SettingsWindow.HistoryChanged();
            Arm(sync.Succeeded(reply.Flag("more"), SyncReport.RetryAfter(reply)));
        }
        catch (Exception ex)
        {
            if (Superseded(generation)) return;
            string code = ex is CoreException core ? core.Code : CoreCode.Error;
            var next = sync.Failed(code);
            if (code == "rate_limited") SyncStatus = $"Waiting until {Account.NotBefore.LocalDateTime:g} at the relay’s request.";
            else if (code == CoreCode.Busy) SyncStatus = "Waiting for another sync request to finish.";
            else
            {
                SyncStatus = $"Sync failed. Retrying in {next?.TotalSeconds:0} s.";
                Problems.Report(SyncProblem, ProblemCode.SyncFailing, "Sync is failing. " + ex.Message);
            }
            Arm(next);
        }
    }

    // The sync settings changed while this sync ran: its result belongs to the old settings.
    private static bool Superseded(long generation)
    {
        if (SyncActive && Account.Generation == generation) return false;
        var next = sync.Superseded();
        if (SyncActive) Arm(next);
        return true;
    }

    // Drop the account binding so this device can be paired again. The credential stays valid on
    // the relay until another device revokes it.
    internal static async Task ForgetPairingAsync(Window? owner)
    {
        long generation = Account.Generation;
        var token = drawer.Session;
        if (!Dialogs.Confirm(owner, "Forget pairing on this device? Its history stays here. Unsent changes wait for the same account. " +
            "Any remaining credential stays valid on the relay until another device revokes it.", "Forget", "Cancel")) return;
        await Account.ForgetAsync(generation, session: token);
    }

    // Why this copy cannot update itself, or null when it can.
    internal static string? UpdatesUnavailable =>
        UpdateTrust.Unavailable(UpdateTrust.EmbeddedKey, VelopackLocator.Current.CurrentlyInstalledVersion, VelopackLocator.Current.IsPortable);

    // Check the signed GitHub feed and, after the person agrees, install a verified package. Any
    // failed check leaves the installed version and a problem that names the check. A refused
    // package stays listed until a package verifies or no update is offered.
    internal static async Task CheckUpdates(bool manual = false)
    {
        if (updating || (!manual && !Preferences.Updates)) return;
        if (UpdatesUnavailable is { } reason)
        {
            if (manual) Notice(reason);
            return;
        }
        updating = true;
        try
        {
            var locator = VelopackLocator.Current;
            SignedUpdateSource source;
            UpdateManager manager;
            UpdateInfo? update;
            try
            {
                source = new SignedUpdateSource(UpdateTrust.EmbeddedKey!, locator.CurrentlyInstalledVersion!);
                manager = new UpdateManager(source);
                update = await manager.CheckForUpdatesAsync();
            }
            catch (Exception ex)
            {
                ReportUpdate(UpdateFeedProblem, ex);
                return;
            }
            Problems.Clear(UpdateFeedProblem);
            if (update == null)
            {
                Problems.Clear(UpdatePackageProblem);
                if (manual) Notice("This version is up to date.");
                return;
            }
            if (!Dialogs.Confirm(null, $"Download version {update.TargetFullRelease.Version} from GitHub and restart now?")) return;
            string package;
            try
            {
                string packages = locator.PackagesDir ?? throw new InvalidOperationException("Velopack has no packages folder.");
                package = Path.Combine(packages, update.TargetFullRelease.FileName);
                // Velopack applies a package already in its folder without downloading it, and so
                // without the checks in SignedUpdateSource; VerifyStaged also catches one it reused.
                File.Delete(package);
                await manager.DownloadUpdatesAsync(update);
                Problems.Clear(UpdatePackageProblem);
            }
            catch (Exception ex)
            {
                ReportUpdate(UpdatePackageProblem, ex);
                return;
            }
            try
            {
                StopDesktop();
                await Task.Run(() => source.VerifyStaged(update.TargetFullRelease, package));
                manager.ApplyUpdatesAndRestart(update);
            }
            catch (Exception ex)
            {
                ReportUpdate(UpdatePackageProblem, ex);
                account?.SetDesktopStopped(false);
                if (servicesStarted)
                {
                    maintenanceTimer.Start();
                    RequestSync(SyncTrigger.Now);
                }
                try { tray ??= new TrayIcon(drawer); }
                catch (Exception trayError)
                {
                    Problems.Report("tray", CoreCode.Error, "Restart Draupnir to restore the tray icon. " + trayError.Message);
                    Dialogs.Attention("The update stopped. Restart Draupnir to restore the tray icon.");
                }
                drawer.RegisterShortcut();
                if (servicesStarted) drawer.Start();
            }
        }
        catch (Exception ex)
        {
            Problems.Report("update-recovery", CoreCode.Error,
                "Update interrupted. Restart Draupnir to restore desktop services. " + ex.Message,
                Problems.Dismiss("update-recovery"));
        }
        finally { updating = false; }
    }

    // Every update failure can be retried; a refusal keeps the installed version.
    private static void ReportUpdate(string key, Exception ex) =>
        Problems.Report(key, CoreCode.Error, ex switch
        {
            UpdateRejectedException => "Update refused. " + ex.Message + " The installed version stays.",
            TimeoutException => "Update stopped. " + ex.Message + " Try again later.",
            _ => "Update failed. " + ex.Message
        }, new("Check again", () => CheckUpdates(manual: true)));
}
