using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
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
        MaintainProblem = "maintain-failed", UpdateFeedProblem = "updates", UpdatePackageProblem = "update-package", OldHelloKeyProblem = "old-hello-key", CliPathProblem = "cli-path";

    private static readonly ProfileStore store = new(ProfileStore.DefaultRoot, new UserDataProtector());
    private static Drawer drawer = null!;
    private static TrayIcon? tray;
    private static readonly DispatcherTimer syncTimer = new(), maintenanceTimer = new() { Interval = TimeSpan.FromHours(1) };
    private static readonly SyncSchedule sync = new(TimeProvider.System);
    private static readonly HttpClient web = new();
    private static bool updating, servicesStarted;

    internal static Problems Problems { get; } = new(TimeProvider.System);
    internal static Preferences Preferences { get; private set; } = new();
    // Set once the history is open; null while startup is blocked by a problem.
    internal static Keys? Keys { get; private set; }
    internal static bool VaultReady { get; private set; }
    internal static string SyncStatus { get; private set; } = "Off";
    // Sync is turned on, paired, and the relay has not rejected this device.
    internal static bool SyncActive => Preferences.SyncEnabled && Preferences.SyncConfig != null && !sync.Revoked;
    internal static bool SyncRevoked => sync.Revoked;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--ocr-worker"]) return ImageWorker.RunAsync().GetAwaiter().GetResult();
        if (args is ["--test-ocr"]) return ImageWorker.TestAsync().GetAwaiter().GetResult();
        VelopackApp.Build()
            // A package is applied only through CheckUpdates, after SignedUpdateSource verified it.
            .SetAutoApplyOnStartup(false)
            // Updates leave the PATH alone: the user may have removed the folder (CliPath).
            .OnAfterInstallFastCallback(_ => CliPath.Add(InstallFolder))
            .OnBeforeUninstallFastCallback(_ => Uninstall())
            .Run();
        // One instance per user, decided before anything touches the history database.
        using var owner = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(true, @"Local\Draupnir.Paste." + owner.User!.Value, out var first);
        if (!first && args is not ["--benchmark"]) return 0;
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
        if (e.Args is ["--benchmark"])
        {
            await Benchmark();
            return;
        }
        try
        {
            SecureFolder.Create(store.Root);
            drawer = new Drawer();
            MainWindow = drawer;
            tray = new TrayIcon(drawer);
            Problems.Changed += () => Current.Dispatcher.InvokeAsync(() => tray?.Update());
            Problems.Announce += problem => Current.Dispatcher.InvokeAsync(() => tray?.Balloon(problem.Text, warning: true));
            bool migrated = Migrate();
            Preferences = LoadPreferences();
            CheckCliPath();
            var review = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            review.Tick += (_, _) => Problems.Review();
            review.Start();
            drawer.RegisterShortcut();
            var updates = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
            updates.Tick += async (_, _) => await CheckUpdates();
            updates.Start();
            if (migrated) await OpenHistoryAsync();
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
    private async Task Benchmark()
    {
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
            drawer.Dismiss();
            await Task.Delay(1500);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var rss = Process.GetCurrentProcess().WorkingSet64;
            File.WriteAllText(Path.Combine(root, "result.txt"), $"open_ms={open} idle_bytes={rss}");
            Console.WriteLine($"open_ms={open} idle_bytes={rss}");
            Shutdown(rss > 100L * 1024 * 1024 ? 1 : 0);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            Shutdown(1);
        }
    }

    // Split a legacy profile.dat. On failure the old file stays untouched and startup is blocked.
    private static bool Migrate()
    {
        try
        {
            store.MigrateLegacy();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or InvalidDataException)
        {
            Block(CoreCode.StorageUnavailable, "Your profile could not be converted to the new key and settings files. " + ex.Message,
                new("Try again", async () =>
                {
                    if (!Migrate()) return;
                    Preferences = LoadPreferences();
                    await OpenHistoryAsync();
                }));
            return false;
        }
    }

    // Setup puts draupnir.exe on the user PATH once; say so only when that never happened. A
    // folder missing after that was removed by the user, who can add it again in Settings.
    private static void CheckCliPath()
    {
        if (!Installed) return;
        try
        {
            if (CliPath.SetUp || CliPath.Listed(InstallFolder))
            {
                Problems.Clear(CliPathProblem);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Problems.Report(CliPathProblem, CoreCode.Error, "Could not check whether the draupnir command is on your PATH. " + ex.Message,
                Problems.Dismiss(CliPathProblem));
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
    internal static bool CliPathListed => CliPath.Listed(InstallFolder);

    private static Preferences LoadPreferences()
    {
        var loaded = store.LoadSettings();
        if (loaded.Value != null) return loaded.Value;
        if (loaded.Damaged.Count > 0)
            Problems.Report("settings", CoreCode.StorageUnavailable,
                "Your settings could not be read, so defaults are in use. Saving settings replaces them.", Problems.Dismiss("settings"));
        return new();
    }

    // Open the history. Every failure leaves the app running with a problem that says what to do.
    private static async Task OpenHistoryAsync()
    {
        try
        {
            var loaded = store.LoadKeys();
            var keys = loaded.Value;
            bool created = false;
            if (keys == null)
            {
                if (store.HasHistory || loaded.Damaged.Count > 0)
                {
                    Block(ProblemCode.HistoryUnreadable, loaded.Damaged.Count > 0
                        ? "The key file of your clipboard history is damaged, and so are its backups."
                        : "The key file of your clipboard history is missing.", StartFresh);
                    return;
                }
                keys = new Keys(RandomNumberGenerator.GetBytes(32), null, null);
                store.SaveKeys(keys);
                created = true;
            }
            else if (loaded.Source != ProfileSource.Primary) Notice("The history key file was damaged and has been restored from its backup.");
            if (Preferences.Blobs == store.Images) SecureFolder.Create(store.Images);
            var reply = await Core.CallAsync(new { op = "open", db = store.Database, blobs = Preferences.Blobs, archive = Preferences.Archive,
                key = keys.Key, device = Preferences.Device, publicKey = keys.PublicKey });
            Keys = keys;
            Problems.Clear(StartupProblem);
            ShowVaultState(reply);
            Problems.ReportGroup("open", reply.Problems());
            bool starting = !servicesStarted;
            StartServices();
            if (created && Problems.Current.FirstOrDefault(problem => problem.Key == VaultProblem) is { } vault && Dialogs.Confirm(null,
                "Set up the Sensitive Vault? It keeps passwords and keys you copy encrypted behind Windows Hello or your Windows password. " +
                "Without it they stay on this computer only, masked in the history.", "Set up", "Not now"))
                await Problems.RunAsync(vault);
            if (starting)
            {
                await MaintainAsync();
                await Identity.RegisterAsync();
            }
        }
        catch (CoreException ex) when (ex.Code == CoreCode.NewerSchema)
        {
            Block(ex.Code, "Your clipboard history was written by a newer version of Draupnir. Update the app to open it.",
                new("Check for updates", () => CheckUpdates(manual: true)));
        }
        catch (CoreException ex) when (ex.Code == CoreCode.Unauthorized)
        {
            Block(ProblemCode.HistoryUnreadable, "The history key file does not open this clipboard history.", StartFresh);
        }
        catch (Exception ex)
        {
            Block(ex is CoreException core ? core.Code : CoreCode.StorageUnavailable,
                "Draupnir could not open your clipboard history. " + ex.Message, new("Try again", OpenHistoryAsync));
        }
    }

    private static ProblemAction StartFresh => new("Start with an empty history…", async () =>
    {
        if (!Dialogs.Confirm(null, "Start with an empty clipboard history? The history that cannot be opened and its key files move " +
            "to a folder named “unreadable-…” in the Draupnir data folder. Nothing is deleted.", "Start fresh", "Cancel")) return;
        string aside = store.MoveAside(DateTime.Now, images: Preferences.Blobs == store.Images);
        Notice("The old history was moved to " + aside + ".");
        await OpenHistoryAsync();
    });

    private static void Block(string code, string message, ProblemAction action)
    {
        Keys = null;
        Problems.Report(StartupProblem, code, message, action);
    }

    private static void ShowVaultState(JsonElement reply)
    {
        VaultReady = reply.Text("vault") == "ready";
        if (VaultReady)
        {
            Problems.Clear(VaultProblem);
            return;
        }
        bool setUp = Keys?.Vault != null;
        Problems.Report(VaultProblem, CoreCode.VaultUnavailable, setUp
                ? "The Sensitive Vault is unavailable. " + reply.Text("vaultReason") + " Possible secrets are kept on this computer only, masked."
                : "The Sensitive Vault is not set up. Possible secrets are kept on this computer only, masked.",
            new(setUp ? "Reset Sensitive Vault…" : "Set up Sensitive Vault…", () => SetUpVaultAsync(null)));
    }

    // Create a new vault key pair behind Windows Hello or the Windows password and bind it to the
    // history. An existing vault and its entries are deleted after the person confirms.
    internal static async Task SetUpVaultAsync(Window? owner)
    {
        var keys = Keys ?? throw new InvalidOperationException("Open the clipboard history first.");
        if (keys.PublicKey != null)
        {
            long count = (await Core.CallAsync(new { op = "vaultSummary" })).Number("count");
            string entries = count == 1 ? "its 1 entry" : $"its {count} entries";
            if (!Dialogs.Confirm(owner, $"Reset the Sensitive Vault? This deletes {entries} for good. New secrets use a new key.", "Reset", "Cancel"))
                return;
        }
        var pair = await Core.CallAsync(new { op = "keypair" });
        byte[] secret = pair.GetProperty("privateKey").GetBytesFromBase64();
        WrappedKey wrapped;
        try { wrapped = await VaultLock.WrapAsync(secret, owner); }
        finally { CryptographicOperations.ZeroMemory(secret); }
        var next = keys with { PublicKey = pair.GetProperty("publicKey").GetBytesFromBase64(), Vault = wrapped };
        store.SaveKeys(next);
        Keys = next;
        await Core.CallAsync(new { op = "vaultReset", publicKey = next.PublicKey });
        VaultReady = true;
        Problems.Clear(VaultProblem);
        if (keys.Vault?.HelloId is Guid old)
        {
            try { HelloVault.Delete(old); }
            catch (CryptographicException ex)
            {
                Problems.Report(OldHelloKeyProblem, CoreCode.Error,
                    "Windows could not remove the Windows Hello key of the old vault. It can no longer open anything. " + ex.Message,
                    Problems.Dismiss(OldHelloKeyProblem));
            }
        }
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
        drawer?.Stop();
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
        base.OnExit(e);
    }

    internal static void Save(Preferences settings)
    {
        store.SaveSettings(settings);
        bool changed = Preferences.SyncEnabled != settings.SyncEnabled || Preferences.SyncConfig != settings.SyncConfig;
        Preferences = settings;
        Problems.Clear("settings");
        if (!changed) return;
        sync.Reset();
        Problems.Clear(SyncProblem);
        if (SyncActive) RequestSync(SyncTrigger.Now);
        else
        {
            syncTimer.Stop();
            SyncStatus = "Off";
            Problems.ReportGroup("sync", []);
        }
    }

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
        maintenanceTimer.Stop();
        var next = TimeSpan.FromHours(1);
        try
        {
            var reply = await Core.FileWorkAsync(new { op = "maintain", syncEnabled = SyncActive });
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
            maintenanceTimer.Start();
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
        if (delay is not { } wait) return;
        syncTimer.Stop();
        syncTimer.Interval = wait;
        syncTimer.Start();
    }

    private static async Task SyncAsync()
    {
        syncTimer.Stop();
        if (!SyncActive || Preferences.SyncConfig is not { } config || !sync.Start()) return;
        SyncStatus = "Syncing…";
        try
        {
            var reply = await Core.SyncAsync(new { op = "sync", config });
            if (Superseded(config)) return;
            Problems.Clear(SyncProblem);
            Problems.ReportGroup("sync", SyncReport.Problems(reply, DateTimeOffset.UtcNow));
            SyncStatus = $"Last synced at {DateTime.Now:t}";
            drawer.Refresh();
            Arm(sync.Succeeded(reply.Flag("more"), SyncReport.RetryAfter(reply)));
        }
        catch (Exception ex)
        {
            if (Superseded(config)) return;
            string code = ex is CoreException core ? core.Code : CoreCode.Error;
            var next = sync.Failed(code);
            if (sync.Revoked)
            {
                SyncStatus = "This device was revoked.";
                Problems.Report(SyncProblem, CoreCode.Unauthorized,
                    "This device was revoked, so it no longer syncs. Forget the pairing on this device to pair it again.",
                    new("Forget pairing…", () => ForgetPairingAsync(null)));
            }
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
    private static bool Superseded(string config)
    {
        if (Preferences.SyncEnabled && config == Preferences.SyncConfig) return false;
        var next = sync.Superseded();
        if (SyncActive) Arm(next);
        return true;
    }

    // Drop the account binding so this device can be paired again. The credential stays valid on
    // the relay until another device revokes it.
    internal static async Task ForgetPairingAsync(Window? owner)
    {
        if (!Dialogs.Confirm(owner, "Forget the pairing on this device? It stops syncing and can be paired again. Its local history stays. " +
            "Its credential stays valid on the relay until another device revokes it.", "Forget", "Cancel")) return;
        await Core.SyncAsync(new { op = "forgetAccount" });
        ForgetCredentials();
    }

    // The account is no longer bound here (forgotten, or this device revoked itself).
    internal static void ForgetCredentials() =>
        Save(Preferences with { DeviceId = null, EnrollmentDigest = null, SyncConfig = null, SyncEnabled = false });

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
                source = new SignedUpdateSource(UpdateTrust.EmbeddedKey!, locator.CurrentlyInstalledVersion!, web, UpdateDeadlines.Default);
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
            try
            {
                string packages = locator.PackagesDir ?? throw new InvalidOperationException("Velopack has no packages folder.");
                string package = Path.Combine(packages, update.TargetFullRelease.FileName);
                // Velopack applies a package already in its folder without downloading it, and so
                // without the checks in SignedUpdateSource; VerifyStaged also catches one it reused.
                File.Delete(package);
                await manager.DownloadUpdatesAsync(update);
                source.VerifyStaged(update.TargetFullRelease, package);
            }
            catch (Exception ex)
            {
                ReportUpdate(UpdatePackageProblem, ex);
                return;
            }
            Problems.Clear(UpdatePackageProblem);
            StopDesktop();
            try { manager.ApplyUpdatesAndRestart(update); }
            catch (Exception ex)
            {
                tray = new TrayIcon(drawer);
                drawer.RegisterShortcut();
                if (servicesStarted) drawer.Start();
                ReportUpdate(UpdatePackageProblem, ex);
            }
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
