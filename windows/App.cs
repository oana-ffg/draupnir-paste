using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Velopack;
using Velopack.Sources;
using Forms = System.Windows.Forms;

namespace Draupnir;

internal sealed class App : Application
{
    internal static Profile Profile { get; private set; } = null!;
    public static Preferences Preferences => Profile.Settings;
    private static Drawer drawer = null!;
    private static Forms.NotifyIcon? tray;
    private static readonly DispatcherTimer syncTimer = new();
    private static int failures;
    private static bool syncing, updating;
    internal static string SyncStatus { get; private set; } = "Off";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--ocr-worker"]) return OcrWorker.RunAsync().GetAwaiter().GetResult();
        if (args is ["--test-ocr"]) return OcrWorker.TestAsync().GetAwaiter().GetResult();
        VelopackApp.Build().OnBeforeUninstallFastCallback(_ => Identity.Remove()).Run();
        using var owner = WindowsIdentity.GetCurrent();
        using var mutex = new Mutex(true, @"Local\Draupnir.Paste." + owner.User!.Value, out var first);
        if (!first && args is not ["--benchmark"]) return 0;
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
        try
        {
            if (e.Args is ["--benchmark"])
            {
                await Benchmark();
                return;
            }
            Profile = await Profile.LoadAsync();
            drawer = new Drawer();
            MainWindow = drawer;
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Show shelf", null, (_, _) => drawer.Toggle());
            menu.Items.Add("Pause or resume", null, (_, _) => drawer.Pause());
            menu.Items.Add("Settings…", null, (_, _) => drawer.Settings());
            menu.Items.Add("Quit", null, (_, _) => { drawer.Stop(); Shutdown(); });
            tray = new Forms.NotifyIcon
            {
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
                Text = "Draupnir Paste", ContextMenuStrip = menu, Visible = true
            };
            tray.DoubleClick += (_, _) => drawer.Toggle();
            drawer.Start();
            await Identity.RegisterAsync();
            SystemEvents.PowerModeChanged += PowerChanged;
            syncTimer.Tick += async (_, _) => await SyncAsync();
            ScheduleSync(1);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
            timer.Tick += async (_, _) => await Maintain();
            timer.Start();
            await Maintain();
            var updates = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
            updates.Tick += async (_, _) => await CheckUpdates();
            updates.Start();
            await CheckUpdates();
        }
        catch (OperationCanceledException) { Shutdown(); }
        catch (Exception ex)
        {
            if (e.Args is ["--benchmark"])
            {
                Console.Error.WriteLine(ex.GetType().Name);
                Shutdown(1);
                return;
            }
            MessageBox.Show("Could not start Draupnir. " + ex.Message, "Draupnir", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    // Exercise the real drawer and SQLCipher without the user's profile, IPC or clipboard.
    private async Task Benchmark()
    {
        string root = Directory.CreateTempSubdirectory("DraupnirBenchmark-").FullName;
        await Core.CallAsync(new { op = "open", db = Path.Combine(root, "history.sqlite"), blobs = root,
            key = RandomNumberGenerator.GetBytes(32), device = "Benchmark" });
        Profile = new([], [], new([], [], [], []), new());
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

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.PowerModeChanged -= PowerChanged;
        tray?.Dispose();
        drawer?.Stop();
        base.OnExit(e);
    }

    internal static void Save(Preferences settings)
    {
        var next = Profile with { Settings = settings };
        next.Save();
        bool changed = Preferences.SyncEnabled != settings.SyncEnabled || Preferences.SyncConfig != settings.SyncConfig;
        Profile = next;
        if (changed)
        {
            failures = 0;
            ScheduleSync(1);
        }
    }

    public static void Refresh() => Current.Dispatcher.InvokeAsync(() =>
    {
        drawer.Refresh();
        if (failures == 0) ScheduleSync(3);
    });

    public static void Report(string message) => Current.Dispatcher.InvokeAsync(() =>
    {
        drawer.Status.Text = message;
        tray?.ShowBalloonTip(5000, "Draupnir Paste", message, Forms.ToolTipIcon.Warning);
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
            if (result.Text("warning") is { Length: > 0 } warning) Report(warning);
        }
        catch (Exception ex) { Report("Maintenance failed. " + ex.Message); }
    }

    private static void ScheduleSync(int seconds)
    {
        syncTimer.Stop();
        if (!Preferences.SyncEnabled)
        {
            SyncStatus = "Off";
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
            var warning = reply.Text("warning");
            SyncStatus = warning.Length > 0 ? warning : $"Last synced at {DateTime.Now:t}";
            if (warning.Length > 0) Report(warning);
            drawer.Refresh();
            ScheduleSync(reply.Flag("more") ? 2 : 60);
        }
        catch (Exception ex)
        {
            if (!Preferences.SyncEnabled || config != Preferences.SyncConfig) return;
            int seconds = Math.Min(900, 30 << Math.Min(failures++, 5));
            SyncStatus = $"Sync failed ({ex.GetType().Name}). Retrying in {seconds}s.";
            if (failures == 1) Report(SyncStatus);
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
                if (manual) Report("Updates require a Velopack installation.");
                return;
            }
            var update = await manager.CheckForUpdatesAsync();
            if (update == null)
            {
                if (manual) MessageBox.Show("This version is up to date.", "Draupnir");
                return;
            }
            if (!Dialogs.Confirm($"Download version {update.TargetFullRelease.Version} from GitHub and restart now?")) return;
            await manager.DownloadUpdatesAsync(update);
            drawer.Stop();
            try { manager.ApplyUpdatesAndRestart(update); }
            catch
            {
                drawer.Start();
                throw;
            }
        }
        catch (Exception ex) { Report("Update failed. " + ex.Message); }
        finally { updating = false; }
    }
}
