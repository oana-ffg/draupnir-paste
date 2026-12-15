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
using Velopack.Sources;

namespace Draupnir;

internal sealed class App : Application
{
    internal const string StartupProblem = "startup";
    private const string VaultProblem = "vault", SyncProblem = "sync",
        OverdueProblem = "archive-overdue", MaintainProblem = "maintain", UpdateProblem = "updates", OldHelloKeyProblem = "old-hello-key";

    private static readonly ProfileStore store = new(ProfileStore.DefaultRoot, new UserDataProtector());
    private static Drawer drawer = null!;
    private static TrayIcon? tray;
    private static readonly DispatcherTimer syncTimer = new();
    private static int failures;
    private static bool syncing, updating, servicesStarted;

    internal static Problems Problems { get; } = new(TimeProvider.System);
    internal static Preferences Preferences { get; private set; } = new();
    // Set once the history is open; null while startup is blocked by a problem.
    internal static Keys? Keys { get; private set; }
    internal static bool VaultReady { get; private set; }
    internal static string SyncStatus { get; private set; } = "Off";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--ocr-worker"]) return OcrWorker.RunAsync().GetAwaiter().GetResult();
        if (args is ["--test-ocr"]) return OcrWorker.TestAsync().GetAwaiter().GetResult();
        VelopackApp.Build().OnBeforeUninstallFastCallback(_ => Identity.Remove()).Run();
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
            Problems.ReportGroup("open", Reported(reply));
            bool starting = !servicesStarted;
            StartServices();
            if (created && Problems.Current.FirstOrDefault(problem => problem.Key == VaultProblem) is { } vault && Dialogs.Confirm(null,
                "Set up the Sensitive Vault? It keeps passwords and keys you copy encrypted behind Windows Hello or your Windows password. " +
                "Without it they stay on this computer only, masked in the history.", "Set up", "Not now"))
                await Problems.RunAsync(vault);
            if (starting)
            {
                await Maintain();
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

    private static IEnumerable<(string Code, string Message)> Reported(JsonElement reply) =>
        reply.TryGetProperty("problems", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(problem => (problem.Text("code"), problem.Text("message"))).ToList()
            : [];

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
        ScheduleSync(1);
        var maintenance = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        maintenance.Tick += async (_, _) => await Maintain();
        maintenance.Start();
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
        if (changed)
        {
            failures = 0;
            ScheduleSync(1);
        }
    }

    // The history changed on this device.
    public static void Refresh() => Current.Dispatcher.InvokeAsync(() =>
    {
        drawer.Refresh();
        if (failures == 0) ScheduleSync(3);
    });

    // A short message about something the person just did: in the drawer while it is open,
    // otherwise as a notification.
    internal static void Notice(string message) => Current.Dispatcher.InvokeAsync(() =>
    {
        if (drawer is { IsVisible: true }) drawer.Status.Text = message;
        else tray?.Balloon(message, warning: false);
    });

    public static void Report(string message) => Current.Dispatcher.InvokeAsync(() =>
    {
        drawer.Status.Text = message;
        tray?.Balloon(message, warning: true);
    });

    private static void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Current.Dispatcher.InvokeAsync(() => ScheduleSync(1));
    }

    private static async Task Maintain()
    {
        try
        {
            var result = await Core.CallAsync(new { op = "maintain" });
            if (result.Text("warning") is { Length: > 0 } warning) Problems.Report(MaintainProblem, CoreCode.StorageUnavailable, warning);
            else Problems.Clear(MaintainProblem);
        }
        catch (Exception ex)
        {
            Problems.Report(MaintainProblem, ex is CoreException core ? core.Code : CoreCode.Error, "History maintenance failed. " + ex.Message);
        }
    }

    private static void ScheduleSync(int seconds)
    {
        syncTimer.Stop();
        if (!Preferences.SyncEnabled)
        {
            SyncStatus = "Off";
            Problems.Clear(SyncProblem);
            return;
        }
        syncTimer.Interval = TimeSpan.FromSeconds(seconds);
        syncTimer.Start();
    }

    private static async Task SyncAsync()
    {
        if (syncing || !Preferences.SyncEnabled) return;
        string? config = Preferences.SyncConfig;
        syncing = true;
        syncTimer.Stop();
        SyncStatus = "Syncing…";
        try
        {
            var reply = await Core.SyncAsync(new { op = "sync", config });
            if (!Preferences.SyncEnabled || config != Preferences.SyncConfig) return;
            failures = 0;
            Problems.Clear(SyncProblem);
            if (reply.Text("warning") is { Length: > 0 } warning) Problems.Report(OverdueProblem, ProblemCode.ArchiveOverdue, warning);
            else Problems.Clear(OverdueProblem);
            SyncStatus = $"Last synced at {DateTime.Now:t}";
            drawer.Refresh();
            ScheduleSync(reply.Flag("more") ? 2 : 60);
        }
        catch (Exception ex)
        {
            if (!Preferences.SyncEnabled || config != Preferences.SyncConfig) return;
            int seconds = Math.Min(900, 30 << Math.Min(failures++, 5));
            SyncStatus = $"Sync failed. Retrying in {seconds}s.";
            string code = ex is CoreException { Code: CoreCode.Unauthorized } ? CoreCode.Unauthorized : ProblemCode.SyncFailing;
            Problems.Report(SyncProblem, code, "Sync is failing. " + ex.Message);
            ScheduleSync(seconds);
        }
        finally { syncing = false; }
    }

    internal static async Task CheckUpdates(bool manual = false)
    {
        if (updating || (!manual && !Preferences.Updates)) return;
        updating = true;
        try
        {
            var manager = new UpdateManager(new GithubSource("https://github.com/oana-ffg/draupnir-paste", null, false));
            if (!manager.IsInstalled)
            {
                if (manual) Notice("Updates require a Velopack installation.");
                return;
            }
            var update = await manager.CheckForUpdatesAsync();
            Problems.Clear(UpdateProblem);
            if (update == null)
            {
                if (manual) Notice("This version is up to date.");
                return;
            }
            if (!Dialogs.Confirm(null, $"Download version {update.TargetFullRelease.Version} from GitHub and restart now?")) return;
            await manager.DownloadUpdatesAsync(update);
            StopDesktop();
            try { manager.ApplyUpdatesAndRestart(update); }
            catch
            {
                tray = new TrayIcon(drawer);
                drawer.RegisterShortcut();
                if (servicesStarted) drawer.Start();
                throw;
            }
        }
        catch (Exception ex)
        {
            Problems.Report(UpdateProblem, CoreCode.Error, "Update failed. " + ex.Message, Problems.Dismiss(UpdateProblem));
        }
        finally { updating = false; }
    }
}
