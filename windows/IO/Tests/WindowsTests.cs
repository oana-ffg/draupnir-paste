using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// The few tests that need the real Windows clipboard and named pipes. They use their own hidden
// windows and a uniquely named pipe, and put back whatever was on the clipboard before; they refuse
// to start over a clipboard they could not put back.
[SupportedOSPlatform("windows")]
internal static partial class WindowsTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    internal static async Task RunAsync()
    {
        var failures = new List<string>();
        // If a clipboard operation stalls, unwind to the guard before moving on
        // to independent pipes. Never start a second owner over outstanding work.
        async Task Section(string name, Func<Task> run, bool clipboard = false)
        {
            try { await TestRun.Group("native", name, run); }
            catch (Exception ex) when (!clipboard || ex is not TestTimeoutException)
            {
                failures.Add(name);
                Console.WriteLine($"[native] FAILED {name} - {Describe(ex)}{Environment.NewLine}{ex.StackTrace}");
            }
        }

        await Section("worker job", JobAsync);
        await Section("interrupted worker job attachment", InterruptedJobAsync);
        await Section("window and clipboard queue", WindowAsync);
        await Section("clipboard guard and final restore", () => ClipboardAsync((name, run) => Section(name, run, clipboard: true)));
        await Section("agent pipe sessions", PipeAsync);
        await Section("agent pipe disconnect", DisconnectAsync);
        Check(failures.Count == 0, "Failed native sections: " + string.Join(", ", failures));
    }

    // Only assertion messages are ours. In particular a refusal can name a foreign format.
    private static string Describe(Exception error) => error switch
    {
        TestTimeoutException timeout => timeout.Message,
        PasteRefusedException refusal => $"refused={refusal.Reason} cleanup={refusal.Cleanup}",
        Win32Exception native => $"Win32 error {native.NativeErrorCode}",
        _ when error.GetType() == typeof(Exception) => error.Message,
        _ => error.GetType().Name
    };

    // No names or contents, and no clipboard open that could block a reader or force a render.
    private static void Trace(ClipboardWindow window, string operation, ClipboardHost.Placed placement)
    {
        nint opener = NativeClipboard.OpenWindow;
        uint process = opener == 0 ? 0 : WindowTarget.ProcessOf(opener);
        string formats;
        try { formats = string.Join(",", NativeClipboard.FormatIds()); }
        catch (Win32Exception ex) { formats = Describe(ex); }
        var state = placement is ClipboardHost.Offer offer
            ? $"armed={offer.Armed} early={offer.ReadEarly} invalidated={offer.Invalidated}" : "";
        Console.WriteLine($"[clipboard] {operation} {placement.GetType().Name} recorded={placement.Generation} " +
            $"observed={NativeClipboard.Sequence} owner={NativeClipboard.Owner:X} ours={window.Handle:X} " +
            $"unverified={placement.Unverified} gone={placement.Gone} opener={opener:X} openerPid={process} " +
            $"formats=[{formats}] {state}");
    }

    private static async Task JobAsync()
    {
        using var child = TestRun.StartChild("--job-child");
        try
        {
            using (WorkerJob.Attach(child))
            {
                Check(await child.StandardOutput.ReadLineAsync().Bounded("helper ready") == "ready" && !child.HasExited,
                    "the test worker is waiting on its pipe");
            }
            await child.WaitForExitAsync().Bounded("helper exit");
            Check(child.HasExited, "closing the only job handle stops a blocked worker");
            WorkerJob.Stop(child.Kill, () => child.HasExited, ex => throw new Exception("stopping an exited child", ex));
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    private static async Task InterruptedJobAsync()
    {
        using var child = TestRun.StartChild("--job-child");
        using var stop = new CancellationTokenSource();
        Microsoft.Win32.SafeHandles.SafeFileHandle? job = null;
        try
        {
            Check(await child.StandardOutput.ReadLineAsync().Bounded("worker ready") == "ready", "the worker is waiting");
            Throws<OperationCanceledException>(() => ImageProcess.Attach(child,
                ex => throw new Exception("worker termination failed", ex), stop.Token, process =>
                {
                    job = WorkerJob.Attach(process);
                    stop.Cancel();
                    return job;
                }), "interrupted worker launch");
            Check(job is { IsClosed: true }, "the native job handle closes even if launch is cancelled");
        }
        finally { job?.Dispose(); }
    }

    private static async Task WindowAsync()
    {
        var failures = new List<Exception>();
        using var window = new ClipboardWindow(failures.Add);
        var stale = new WindowTarget(window.Handle, (uint)Environment.ProcessId, "test.exe", 0);
        Throws<PasteRefusedException>(() => stale.Elevated(), "a live HWND with the wrong process start time is refused before input");
        using var cancelled = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var blocker = window.InvokeAsync(() => { started.SetResult(); return release.Wait(TestRun.Limit); }, default);
        await started.Task.Bounded("window queue start");
        int writes = 0;
        var queued = window.InvokeAsync(() => ++writes, cancelled.Token);
        cancelled.Cancel();
        release.Set();
        await Reject<OperationCanceledException>(() => queued);
        Check(await blocker.Bounded() && await window.InvokeAsync(() => ++writes, default).Bounded() == 1 && failures.Count == 0,
            "a cancelled job never executes on the Win32 message pump");
    }

    private static ClipboardData Text(string text) => new([(ClipboardFormats.Unicode, Content.Utf16.GetBytes(text + "\0"))]);

    private static string Unicode(ClipboardData data) =>
        Content.DecodeText(data.Formats.First(entry => entry.Format == ClipboardFormats.Unicode).Data);

    // The foreground frame delegates the read to another process with its own HWND.
    private sealed class ReadingTarget(Process helper, uint format) : IPasteTarget
    {
        public bool Elevated() => false;
        public void PrepareInput() { }
        public Task FocusAsync(bool activate, CancellationToken token) => Task.CompletedTask;
        public void Verify() { }

        public bool SendPaste()
        {
            helper.StandardInput.WriteLine(format);
            helper.StandardInput.Flush();
            return true;
        }
    }

    internal static async Task ReadAsHelperAsync()
    {
        var failures = new ConcurrentQueue<Exception>();
        using var reader = new ClipboardHost(new ClipboardWindow(failures.Enqueue), new Problems(TimeProvider.System),
            TimeProvider.System, failures.Enqueue, () => false);
        Console.WriteLine("ready");
        var command = await Task.Run(Console.ReadLine).Bounded("wait for paste command");
        Check(uint.TryParse(command, out uint requested), "the frame requested a paste");
        await reader.LockedAsync(() =>
        {
            uint offered = requested is Bitmap or ClipboardFormats.Dib ? ClipboardFormats.DibV5 : ClipboardFormats.Unicode;
            var formats = NativeClipboard.Formats().Select(f => f.Format).ToHashSet();
            Check(formats.IsSupersetOf([offered, requested, NativeClipboard.Protection.Exclude, NativeClipboard.Protection.Injected,
                NativeClipboard.Protection.History, NativeClipboard.Protection.Cloud]), "the delayed format and all markers were advertised");
            // SetLastError=true clears the incoming error, so inject after publication,
            // using the same verifier and actual Windows availability as NativeClipboard.Set.
            NativeClipboard.VerifyDelayed(offered, lastError: 5);
            CheckHelperRead(requested);
            return true;
        }, Budget, default).Bounded();
        Check(failures.IsEmpty, "no helper clipboard errors");
    }

    private static async Task HostedPasteAsync(ClipboardHost host, ClipboardSnapshot prior,
        uint requested = ClipboardFormats.Unicode)
    {
        using var child = TestRun.StartChild("--reader-child");
        try
        {
            Check(await child.StandardOutput.ReadLineAsync().Bounded("helper ready") == "ready",
                "the helper is ready before the offer is published");
            Console.WriteLine($"[clipboard] Expected helper PID {child.Id} requested={requested}");
            var payload = requested is Bitmap or ClipboardFormats.Dib
                ? Picture() : Text("Draupnir test: pasted");
            var outcome = await new PasteSession(host, PasteTimings.Default, TimeProvider.System,
                () => throw new Exception("unreleased key"))
                .RunAsync(prior, payload, true, new ReadingTarget(child, requested), true, DateTimeOffset.MaxValue, default).Bounded("hosted paste");
            Console.WriteLine($"[clipboard] Hosted outcome {outcome.Status} delivery={outcome.Delivery}");
            await child.WaitForExitAsync().Bounded("helper exit");
            Check(child.ExitCode == 0 && outcome is { Status: "restored", Delivery: "delivered" },
                "the helper read the sensitive offer and the host recognized its rendered generation");
        }
        finally { if (!child.HasExited) child.Kill(); }
    }

    private sealed class DelayedOwner : IClipboardOwner
    {
        internal int Renders;
        public void Render(uint format)
        {
            Interlocked.Increment(ref Renders);
            NativeClipboard.Set(format, Content.Utf16.GetBytes("previous delayed text\0"));
        }
        public void RenderAll() => Interlocked.Increment(ref Renders);
    }

    private static async Task ReplaceDelayedAsync(ClipboardHost host, ConcurrentQueue<Exception> failures)
    {
        var window = new ClipboardWindow(failures.Enqueue);
        using var previous = new ClipboardHost(window, new Problems(TimeProvider.System), TimeProvider.System, failures.Enqueue, () => false);
        var owner = new DelayedOwner();
        await previous.LockedAsync(() =>
        {
            NativeClipboard.Empty();
            window.Owner = owner;
            NativeClipboard.Set(NativeClipboard.Register("Draupnir.Tests.Delayed"), null);
            return true;
        }, Budget, default).Bounded();
        await host.CopyAsync(Text("Draupnir test: previous clipboard"), concealed: false, null, default).Bounded();
        Check(Volatile.Read(ref owner.Renders) == 0, "explicit Copy never materializes the previous delayed text");
    }

    private static async Task ClipboardAsync(Func<string, Func<Task>, Task> section)
    {
        var failures = new ConcurrentQueue<Exception>();
        ClipboardHost Host(out Problems problems)
        {
            var window = new ClipboardWindow(failures.Enqueue);
            problems = new Problems(TimeProvider.System);
            return new(window, problems, TimeProvider.System, failures.Enqueue, () => false)
            {
                Trace = (operation, placement) => Trace(window, operation, placement)
            };
        }

        // Give each section independent owners, pending cleanups and synthetic inputs.
        // A failed offer must never become the next section's prior clipboard.
        Task Test(string name, Func<ClipboardHost, ClipboardHost, Task> test, bool checkProblems = false) => section(name, async () =>
        {
            Problems hostProblems, readerProblems;
            using (var host = Host(out hostProblems))
            using (var reader = Host(out readerProblems))
                await test(host, reader);
            if (checkProblems)
            {
                Check(hostProblems.Current.Count == 0, "unexpected host problems: " + string.Join(",", hostProblems.Current.Select(p => p.Key)));
                Check(readerProblems.Current.Count == 0, "unexpected reader problems: " + string.Join(",", readerProblems.Current.Select(p => p.Key)));
            }
        });

        Task Synthesis(string name, Func<ClipboardData> prepare, bool foreign = false,
            uint requested = ClipboardFormats.Unicode) =>
            Test(name, (host, reader) => SynthesisAsync(host, reader, prepare(), foreign, requested), checkProblems: true);

        using var guard = Host(out _);
        var original = await guard.SnapshotAsync(Budget, default).Bounded();
        if (original.Unrestorable != null)
        {
            original.Data.Wipe();
            throw new Exception("Cannot restore this clipboard. Skipping real-clipboard tests without writing.");
        }
        try
        {
            await Test("copy over a delayed owner", async (host, _) =>
            {
                await ReplaceDelayedAsync(host, failures);
                await Reject<PasteRefusedException>(() => host.CopyAsync(Text("expired"), true, null, default, DateTimeOffset.UtcNow));
                await Reject<OperationCanceledException>(() => host.CopyAsync(Text("cancelled"), false, null, new CancellationToken(true)));
                var prior = await host.SnapshotAsync(Budget, default).Bounded();
                Check(prior.Unrestorable == null && Unicode(prior.Data) == "Draupnir test: previous clipboard", "a plain copy is restorable");
            });
            await Test("hosted paste and protected restore", HostedRestoreAsync);
            await Test("delayed bitmap", BitmapAsync);
            await Synthesis("eager PNG and CF_DIBV5 restore", Picture);
            await Synthesis("foreign paletted CF_DIB restore", Paletted, foreign: true);
            await Synthesis("own paletted CF_DIB-only copy and restore", Paletted);
            await Synthesis("foreign CF_ENHMETAFILE restore", Metafile, foreign: true);
            foreach (var (name, format) in new[] { ("CF_TEXT", Ansi), ("CF_DIB", ClipboardFormats.Dib), ("CF_BITMAP", Bitmap) })
                await Synthesis($"helper reads synthesized {name}", () => Text("prior"), requested: format);
            await Test("early reader", EarlyAsync);
            await Test("late reader", LateAsync);
            await Test("held reader and pending cleanup", HeldAsync);
            await Test("clipboard ownership changes", OwnershipAsync, checkProblems: true);
            await Test("revocation after rendered offer release", ReleasedOfferAsync, checkProblems: true);
            await Test("fallback and session lock", FallbackAsync);
            await Test("concealed copy and supersession", ConcealedAsync);
            await Test("capture image budgets", CaptureImageAsync);
            await Test("capture protection", CaptureProtectionAsync);
            await Test("capture text formats", CaptureTextAsync);
            await section("concealed copy after window destruction", LostOwnerAsync);
        }
        finally
        {
            try { await guard.CopyAsync(original.Data, concealed: false, null, default).Bounded(); }
            finally { original.Data.Wipe(); }
        }
        Check(failures.IsEmpty, "clipboard window errors: " + string.Join(", ", failures.Select(Describe)));
    }

    private static async Task LostOwnerAsync()
    {
        var failures = new ConcurrentQueue<Exception>();
        var problems = new Problems(TimeProvider.System);
        var window = new ClipboardWindow(failures.Enqueue);
        using var host = new ClipboardHost(window, problems, TimeProvider.System, failures.Enqueue, () => false);
        await host.CopyAsync(Text("Draupnir test: window loss"), true, null, default).Bounded();
        Check(problems.Current.Count == 0, "the live window verified its copy");
        window.Dispose();
        Trace(window, "destroyed", (ClipboardHost.Placed)window.Owner!);
        Check(window.OwnerWindow == 0 && !window.DefinitelyEmpty && window.FormatIds().Contains(ClipboardFormats.Unicode),
            "destroying the owner leaves the eager text format on the clipboard");
        host.Dispose();
        Check(problems.Current is [{ Key: ClipboardHost.RestoreProblem }] &&
            failures.ToArray() is [ClipboardStoppedException], "loss of the clipboard window must warn once");
    }

    private static async Task<ClipboardSnapshot> PreviousAsync(ClipboardHost host)
    {
        await host.CopyAsync(Text("Draupnir test: previous clipboard"), false, null, default).Bounded();
        var prior = await host.SnapshotAsync(Budget, default).Bounded();
        Check(prior.Unrestorable == null && prior.Sequence == host.Sequence, "the copied clipboard has a stable generation");
        return prior;
    }

    private static async Task HostedRestoreAsync(ClipboardHost host, ClipboardHost reader)
    {
        var prior = await PreviousAsync(host);
        await HostedPasteAsync(host, prior);
        var after = await host.SnapshotAsync(Budget, default).Bounded();
        Check(Unicode(after.Data) == "Draupnir test: previous clipboard", "the previous clipboard is back");
        Check((await reader.SnapshotAsync(Budget, default).Bounded()).Unrestorable != null, "another owner cannot replay the protected restore");
        await reader.LockedAsync(() =>
        {
            foreach (uint flag in new[] { NativeClipboard.Protection.History, NativeClipboard.Protection.Cloud, NativeClipboard.Protection.Exclude })
                Check(BitConverter.ToUInt32(NativeClipboard.Read(flag, 16L).Data!) == 0, "the restored bytes are protected");
            return true;
        }, Budget, default).Bounded();
    }

    private static async Task BitmapAsync(ClipboardHost host, ClipboardHost reader)
    {
        byte[] bitmap = Dib.V5(1, 1, [1, 2, 3, 255]);
        var offer = host.Prepare(await PreviousAsync(host), new([(ClipboardFormats.DibV5, bitmap)]), true);
        try
        {
            await host.PublishAsync(offer, DateTimeOffset.MaxValue, default).Bounded();
            Check(await host.ArmAsync(offer, default).Bounded() && host.Current(offer), "the delayed bitmap arms after synthesis");
            var read = await reader.LockedAsync(() => NativeClipboard.Read(ClipboardFormats.DibV5, 4096L), Budget, default).Bounded();
            Check(read.Status == ReadStatus.Data && read.Data.AsSpan().StartsWith(bitmap), "the reader received the offered bitmap");
            Check(await host.SettleAsync(offer, Settlement.Restore, Budget).Bounded() == SettleResult.Done, "bitmap paste restores");
        }
        finally { offer.Release(); }
    }

    private static async Task ReleasedOfferAsync(ClipboardHost host, ClipboardHost reader)
    {
        var offer = host.Prepare(await PreviousAsync(host), Text("released"), true);
        try
        {
            await host.PublishAsync(offer, DateTimeOffset.MaxValue, default).Bounded();
            Check(await host.ArmAsync(offer, default).Bounded(), "the offer is armed before release");
            var read = await reader.LockedAsync(() => NativeClipboard.Read(ClipboardFormats.Unicode, 4096L), Budget, default).Bounded();
            Check(read.Status == ReadStatus.Data && Content.DecodeText(read.Data!) == "released",
                "the delayed text is on the clipboard before release");
        }
        finally { offer.Release(); }
        await host.RevokeAsync().Bounded();
        Check(offer.Result == SettleResult.Cleared && NativeClipboard.DefinitelyEmpty,
            "revocation removes every format even after the caller wiped the offer");
    }

    private static async Task OwnershipAsync(ClipboardHost host, ClipboardHost reader)
    {
        await host.CopyAsync(Text("first"), true, null, default).Bounded();
        await reader.CopyAsync(Text("other window"), false, null, default).Bounded();
        await host.RevokeAsync().Bounded();
        Check(Unicode((await reader.SnapshotAsync(Budget, default).Bounded()).Data) == "other window",
            "a foreign owner survives revocation");
        await host.CopyAsync(Text("concealed"), true, null, default).Bounded();
        await host.RevokeAsync().Bounded();
        Check((await host.SnapshotAsync(Budget, default).Bounded()).Data.Formats.Count == 0,
            "revocation clears a new concealed copy after regaining ownership");
    }

    private static async Task ConcealedAsync(ClipboardHost host, ClipboardHost reader)
    {
        await host.CopyAsync(Text("Draupnir test: concealed"), true, null, default).Bounded();
        var read = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(read.Clip == null && read.Skipped == null, "a concealed copy is skipped by clipboard tools");
        var timed = await host.SnapshotAsync(Budget, default).Bounded();
        Check(timed.ConcealedUntil != null && Unicode(timed.Data) == "Draupnir test: concealed", "owned concealment survives a snapshot");
        var stale = host.Prepare(timed, Text("stale"), true);
        try
        {
            await reader.CopyAsync(Text("newer"), false, null, default).Bounded();
            await Reject<PasteRefusedException>(() => host.PublishAsync(stale, DateTimeOffset.MaxValue, default));
            Check(Unicode((await reader.SnapshotAsync(Budget, default).Bounded()).Data) == "newer", "a different clipboard owner wins");
        }
        finally { stale.Release(); }
    }

    private static async Task CaptureImageAsync(ClipboardHost host, ClipboardHost reader)
    {
        await host.CopyAsync(new ClipboardData([(NativeClipboard.Png, new byte[2048]),
            (NativeClipboard.MimePng, new byte[64])]), false, null, default).Bounded();
        var alternatives = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(alternatives is { Clip.Kind: "png", Clip.Data.Length: >= 64 and <= 1024, Failures: 1 },
            "reserve GlobalSize before copying and try the other PNG encoding");
        await host.CopyAsync(new ClipboardData([(NativeClipboard.Png, new byte[64]),
            (NativeClipboard.MimePng, new byte[2048])]), false, null, default).Bounded();
        var primary = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(primary is { Clip.Kind: "png", Alternate: null, Failures: 0 },
            "an oversized optional alternative leaves the primary successful");
    }

    private static async Task CaptureProtectionAsync(ClipboardHost host, ClipboardHost reader)
    {
        foreach (uint value in new uint[] { 0, 1, 2 })
        {
            await host.CopyAsync(new ClipboardData([(NativeClipboard.Protection.History, BitConverter.GetBytes(value)),
                (ClipboardFormats.Unicode, Content.Utf16.GetBytes("flagged\0"))]), false, null, default).Bounded();
            var captured = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
            var snapshot = await reader.SnapshotAsync(Budget, default).Bounded();
            Check((captured.Clip != null) == (value == 1) && (snapshot.Unrestorable == null) == (value == 1),
                "capture and snapshot share the same opt-in rule for a foreign copy");
            snapshot.Data.Wipe();
        }
    }

    private static async Task CaptureTextAsync(ClipboardHost host, ClipboardHost reader)
    {
        await host.CopyAsync(new ClipboardData([(NativeClipboard.Html, "broken header"u8.ToArray()),
            (ClipboardFormats.Unicode, Content.Utf16.GetBytes("plain\0"))]), false, null, default).Bounded();
        var plain = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(plain is { Clip.Text: "plain", Failures: 1 }, "malformed HTML is counted without losing the text");
        await host.CopyAsync(Text(""), false, null, default).Bounded();
        var empty = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(empty is { Clip: null, Skipped: null, Failures: 0 }, "empty Unicode text has no unsupported-format warning");
        await host.CopyAsync(Text(new string('a', Content.MaxText + 100)), false, null, default).Bounded();
        var oversized = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(oversized is { Clip: null, Skipped: not null, Failures: 0 }, "oversized text is skipped only once");
        await host.CopyAsync(new ClipboardData([(NativeClipboard.Rtf, "broken"u8.ToArray()),
            (ClipboardFormats.Unicode, Content.Utf16.GetBytes("plain\0"))]), false, null, default).Bounded();
        var malformed = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default).Bounded();
        Check(malformed is { Clip.Kind: "text", Clip.Text: "plain", Failures: 1 }, "invalid RTF preserves plain text");
    }

    private static async Task EarlyAsync(ClipboardHost host, ClipboardHost reader)
    {
        var offer = host.Prepare(await PreviousAsync(host), Text("never release this offer"), true);
        try
        {
            await host.PublishAsync(offer, DateTimeOffset.MaxValue, default).Bounded();
            var early = await reader.LockedAsync(() => NativeClipboard.Read(ClipboardFormats.Unicode, 4096L), Budget, default).Bounded();
            Check(early.Status == ReadStatus.Unreadable && offer.ReadEarly && !await host.ArmAsync(offer, default).Bounded(),
                "a real pre-arm WM_RENDERFORMAT returns no bytes and withdraws input");
            Check(await host.SettleAsync(offer, Settlement.Restore, Budget).Bounded() == SettleResult.Done, "early refusal restores");
        }
        finally { offer.Release(); }
    }

    private static async Task LateAsync(ClipboardHost host, ClipboardHost reader)
    {
        var prior = await PreviousAsync(host);
        var late = host.Prepare(prior, Text("late"), true);
        try
        {
            await host.PublishAsync(late, DateTimeOffset.MaxValue, default).Bounded();
            Check(await host.ArmAsync(late, default).Bounded() && !await late.WaitForDeliveryAsync(TimeSpan.Zero).Bounded(), "the offer timed out");
            var read = await reader.LockedAsync(() => NativeClipboard.Read(ClipboardFormats.Unicode, 4096L), Budget, default).Bounded();
            Check(read.Status == ReadStatus.Unreadable, "a late WM_RENDERFORMAT before restore returns no bytes");
            Check(await host.SettleAsync(late, Settlement.Restore, Budget).Bounded() == SettleResult.Done, "timeout restores");
        }
        finally { late.Release(); }
    }

    private static async Task HeldAsync(ClipboardHost host, ClipboardHost reader)
    {
        var held = host.Prepare(await PreviousAsync(host), Text("held"), true);
        using var release = new ManualResetEventSlim();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await host.PublishAsync(held, DateTimeOffset.MaxValue, default).Bounded();
            Check(await host.ArmAsync(held, default).Bounded(), "the held-reader offer arms normally");
            var reading = reader.LockedAsync(() =>
            {
                var value = NativeClipboard.Read(ClipboardFormats.Unicode, 4096L);
                opened.SetResult();
                Check(release.Wait(TestRun.Limit), "the test released the reader");
                return value;
            }, Budget, default);
            await opened.Task.Bounded("held reader open");
            try
            {
                Check(await host.SettleAsync(held, Settlement.Restore, TimeSpan.Zero).Bounded() == SettleResult.Pending,
                    "an actual open reader defers cleanup");
            }
            finally { release.Set(); }
            Check(Content.DecodeText((await reading.Bounded("held reader finish")).Data!) == "held", "the armed reader obtained the offered data");
        }
        finally { release.Set(); held.Release(); }
        Check(Unicode((await host.SnapshotAsync(Budget, default).Bounded()).Data) == "Draupnir test: previous clipboard",
            "the first free open resolves pending cleanup after the session released its buffers");
    }

    private static async Task FallbackAsync(ClipboardHost host, ClipboardHost reader)
    {
        uint old = host.Sequence;
        await reader.CopyAsync(Text("human copy"), false, null, default).Bounded();
        await Reject<PasteRefusedException>(() => host.CopyAsync(Text("stale fallback"), true, old, default));
        Check(Unicode((await reader.SnapshotAsync(Budget, default).Bounded()).Data) == "human copy",
            "the elevated fallback cannot overwrite a newer generation");
        await host.CopyAsync(Text("concealed"), true, null, default).Bounded();
        await Reject<PasteRefusedException>(() => reader.CopyAsync(Text("fallback"), true, reader.Sequence, default));
        Check(Unicode((await host.SnapshotAsync(Budget, default).Bounded()).Data) == "concealed",
            "the fallback refuses a foreign protected clipboard even when its generation still matches");
        await host.RevokeAsync().Bounded();
        Check((await host.SnapshotAsync(Budget, default).Bounded()).Data.Formats.Count == 0, "session lock clears a concealed copy");
    }

    private static async Task PipeAsync()
    {
        var problems = new Problems(TimeProvider.System);
        string name = "Draupnir.Tests." + Guid.NewGuid().ToString("N");
        var sessions = new DesktopSessions();
        int calls = 0;
        using (var server = new AgentPipe(name, () => sessions.Agent, (request, _) =>
        {
            calls++;
            return Task.FromResult(request.Line.Replace("ping", "pong"));
        }, problems))
        {
            async Task Held(Action interrupt)
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync().Bounded("agent pipe connect");
                await client.WriteAsync("ping"u8.ToArray()).AsTask().Bounded("agent pipe write");
                // Wait for the real listener to consume these bytes before ending the session.
                await Task.Run(client.WaitForPipeDrain).Bounded("held pipe drain");
                interrupt();
                await client.WriteAsync("\n"u8.ToArray()).AsTask().Bounded("agent pipe write");
                var reply = JsonSerializer.Deserialize<JsonElement>(await Framing.ReadLineAsync(client, default).Bounded("held pipe reply"));
                Check(!reply.Flag("ok") && reply.Text("code") == CoreCode.Refused && reply.Text("status") == "aborted",
                    "a held Windows pipe receives a definite refusal");
            }
            foreach (bool leaving in new[] { true, false })
            {
                await Held(() => sessions.Change(leaving));
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync().Bounded("agent pipe connect");
                await client.WriteAsync("""{"op":"ping"}"""u8.ToArray().Append((byte)'\n').ToArray()).AsTask().Bounded("agent pipe write");
                Check(await Framing.ReadLineAsync(client, default).Bounded("fresh pipe reply") == """{"op":"pong"}""", "a fresh connection works both while locked and after unlock");
            }
            await Held(server.BeginShutdown);
        }
        Check(calls == 2 && problems.Current.Count == 0, "only fresh connections dispatch and session changes cause no problem");
    }

    private static async Task DisconnectAsync()
    {
        var problems = new Problems(TimeProvider.System);
        string name = "Draupnir.Tests." + Guid.NewGuid().ToString("N");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new AgentPipe(name, () => default, async (_, token) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token).Bounded("disconnect cancellation"); }
            finally
            {
                if (token.IsCancellationRequested) cancelled.SetResult();
                await audited.Task.Bounded("join audit");
            }
            return "unexpected";
        }, problems);
        try
        {
            using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await client.ConnectAsync().Bounded("agent pipe connect");
                await client.WriteAsync("request\n"u8.ToArray()).AsTask().Bounded("agent pipe write");
                await started.Task.Bounded("start responder");
            }
            await cancelled.Task.Bounded("detect disconnect");
        }
        finally { audited.SetResult(); }
        listener.Dispose();
        Check(problems.Current.All(item => item.Key == AgentPipe.ConnectionProblem), "the listener stopped after joining the responder");
    }
}
