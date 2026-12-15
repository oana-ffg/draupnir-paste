using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
internal static class WindowsTests
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2);

    internal static async Task RunAsync()
    {
        await JobAsync();
        await WindowAsync();
        await ClipboardAsync();
        await PipeAsync();
    }

    private static Process StartChild(string argument)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        if (System.IO.Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(WindowsTests).Assembly.Location);
        start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new Exception("Test worker did not start.");
    }

    private static async Task JobAsync()
    {
        using var child = StartChild("--job-child");
        try
        {
            using (WorkerJob.Attach(child))
            {
                Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ready" && !child.HasExited,
                    "the test worker is waiting on its pipe");
            }
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(child.HasExited, "closing the only job handle stops a blocked worker");
            WorkerJob.Stop(child.Kill, () => child.HasExited, ex => throw new Exception("stopping an exited child", ex));
        }
        finally { if (!child.HasExited) child.Kill(); }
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
        var blocker = window.InvokeAsync(() => { started.SetResult(); return release.Wait(Budget); }, default);
        await started.Task.WaitAsync(Budget);
        int writes = 0;
        var queued = window.InvokeAsync(() => ++writes, cancelled.Token);
        cancelled.Cancel();
        release.Set();
        await Reject<OperationCanceledException>(() => queued);
        Check(await blocker && await window.InvokeAsync(() => ++writes, default) == 1 && failures.Count == 0,
            "a cancelled job never executes on the Win32 message pump");
    }

    private static ClipboardData Text(string text) => new([(ClipboardFormats.Unicode, Content.Utf16.GetBytes(text + "\0"))]);

    private static string Unicode(ClipboardData data) =>
        Content.DecodeText(data.Formats.First(entry => entry.Format == ClipboardFormats.Unicode).Data);

    // The foreground frame delegates the read to another process with its own HWND.
    private sealed class ReadingTarget(Process helper) : IPasteTarget
    {
        public bool Elevated() => false;
        public void PrepareInput() { }
        public Task FocusAsync(bool activate, CancellationToken token) => Task.CompletedTask;
        public void Verify() { }

        public bool SendPaste()
        {
            helper.StandardInput.WriteLine("read");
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
        Check(await Console.In.ReadLineAsync() == "read", "the frame requested a paste");
        var text = await reader.LockedAsync(() =>
        {
            var formats = NativeClipboard.Formats().Select(f => f.Format).ToHashSet();
            Check(formats.IsSupersetOf([ClipboardFormats.Unicode, NativeClipboard.Protection.Exclude, NativeClipboard.Protection.Injected,
                NativeClipboard.Protection.History, NativeClipboard.Protection.Cloud]), "the delayed format and all markers were advertised");
            // SetLastError=true clears the incoming error, so inject after publication,
            // using the same verifier and actual Windows availability as NativeClipboard.Set.
            NativeClipboard.VerifyDelayed(ClipboardFormats.Unicode, lastError: 5);
            var read = NativeClipboard.Read(ClipboardFormats.Unicode, 4096L);
            Check(read.Status == ReadStatus.Data, "GetClipboardData completed the WM_RENDERFORMAT round trip");
            return Content.DecodeText(read.Data!);
        }, Budget, default);
        Check(text == "Draupnir test: pasted" && failures.IsEmpty, "the helper received the delayed text");
    }

    private static async Task HostedPasteAsync(ClipboardHost host, ClipboardSnapshot prior)
    {
        using var child = StartChild("--reader-child");
        try
        {
            Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)) == "ready",
                "the helper is ready before the offer is published");
            var outcome = await new PasteSession(host, PasteTimings.Default, TimeProvider.System,
                () => throw new Exception("unreleased key"))
                .RunAsync(prior, Text("Draupnir test: pasted"), true, new ReadingTarget(child), true, DateTimeOffset.MaxValue, default);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Check(child.ExitCode == 0 && outcome is { Status: "restored", Delivery: "delivered" },
                "the helper read the sensitive offer and its render advanced the expected generation");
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
        public void Destroyed() { }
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
        }, Budget, default);
        await host.CopyAsync(Text("Draupnir test: previous clipboard"), concealed: false, null, default);
        Check(Volatile.Read(ref owner.Renders) == 0, "explicit Copy never materializes the previous delayed text");
    }

    private static async Task ClipboardAsync()
    {
        var failures = new ConcurrentQueue<Exception>();
        var problems = new Problems(TimeProvider.System);
        ClipboardHost Host() => new(new ClipboardWindow(failures.Enqueue), problems, TimeProvider.System, failures.Enqueue, () => false);
        using var host = Host();
        using var reader = Host();
        var original = await host.SnapshotAsync(Budget, default);
        if (original.Unrestorable is { } reason)
        {
            original.Data.Wipe();
            throw new InvalidOperationException($"The clipboard could not be put back afterwards ({reason}), so the real-clipboard tests did not touch it.");
        }
        try
        {
            await ReplaceDelayedAsync(host, failures);
            await Reject<PasteRefusedException>(() => host.CopyAsync(Text("expired"), true, null, default, DateTimeOffset.UtcNow));
            await Reject<OperationCanceledException>(() => host.CopyAsync(Text("cancelled"), false, null, new CancellationToken(true)));
            var prior = await host.SnapshotAsync(Budget, default);
            Check(prior.Unrestorable == null && Unicode(prior.Data) == "Draupnir test: previous clipboard", "a plain copy is restorable");

            await HostedPasteAsync(host, prior);
            var after = await host.SnapshotAsync(Budget, default);
            Check(Unicode(after.Data) == "Draupnir test: previous clipboard", "the previous clipboard is back");
            Check((await reader.SnapshotAsync(Budget, default)).Unrestorable != null, "another owner cannot replay the protected restore");
            await reader.LockedAsync(() =>
            {
                foreach (uint flag in new[] { NativeClipboard.Protection.History, NativeClipboard.Protection.Cloud, NativeClipboard.Protection.Exclude })
                    Check(BitConverter.ToUInt32(NativeClipboard.Read(flag, 16L).Data!) == 0, "the restored bytes are protected");
                return true;
            }, Budget, default);
            await EarlyAndBusyAsync(host, reader, after);
            await host.CopyAsync(Text("Draupnir test: concealed"), true, null, default);
            var read = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(read.Clip == null && read.Skipped == null, "a concealed copy is skipped by clipboard tools");
            var timed = await host.SnapshotAsync(Budget, default);
            Check(timed.ConcealedUntil != null && Unicode(timed.Data) == "Draupnir test: concealed", "owned concealment survives a snapshot");
            var stale = host.Prepare(timed, Text("stale"), true);
            try
            {
                await reader.CopyAsync(Text("newer"), false, null, default);
                await Reject<PasteRefusedException>(() => host.PublishAsync(stale, DateTimeOffset.MaxValue, default));
                Check(Unicode((await reader.SnapshotAsync(Budget, default)).Data) == "newer", "a different clipboard owner wins");
            }
            finally { stale.Release(); }
            await host.CopyAsync(new ClipboardData([(NativeClipboard.Png, new byte[2048]),
                (NativeClipboard.MimePng, new byte[64])]), false, null, default);
            var alternatives = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(alternatives is { Clip.Kind: "png", Clip.Data.Length: >= 64 and <= 1024, Failures: 1 },
                "reserve GlobalSize before copying and try the other PNG encoding");
            await host.CopyAsync(new ClipboardData([(NativeClipboard.Png, new byte[64]),
                (NativeClipboard.MimePng, new byte[2048])]), false, null, default);
            var primary = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(primary is { Clip.Kind: "png", Alternate: null, Failures: 0 },
                "an oversized optional alternative leaves the primary successful");
            await host.CopyAsync(new ClipboardData([(NativeClipboard.Html, "broken header"u8.ToArray()),
                (ClipboardFormats.Unicode, Content.Utf16.GetBytes("plain\0"))]), false, null, default);
            var plain = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(plain is { Clip.Text: "plain", Failures: 1 }, "malformed HTML is counted without losing the text");
            foreach (uint value in new uint[] { 0, 1, 2 })
            {
                await host.CopyAsync(new ClipboardData([(NativeClipboard.Protection.History, BitConverter.GetBytes(value)),
                    (ClipboardFormats.Unicode, Content.Utf16.GetBytes("flagged\0"))]), false, null, default);
                var captured = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
                var snapshot = await reader.SnapshotAsync(Budget, default);
                Check((captured.Clip != null) == (value == 1) && (snapshot.Unrestorable == null) == (value == 1),
                    "capture and snapshot share the same opt-in rule for a foreign copy");
                snapshot.Data.Wipe();
            }
            await host.CopyAsync(Text(""), false, null, default);
            var empty = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(empty is { Clip: null, Skipped: null, Failures: 0 }, "empty Unicode text has no unsupported-format warning");
            await host.CopyAsync(Text(new string('a', Content.MaxText + 100)), false, null, default);
            var oversized = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(oversized is { Clip: null, Skipped: not null, Failures: 0 }, "oversized text is skipped only once");
            await host.CopyAsync(new ClipboardData([(NativeClipboard.Rtf, "broken"u8.ToArray()),
                (ClipboardFormats.Unicode, Content.Utf16.GetBytes("plain\0"))]), false, null, default);
            var malformed = await reader.LockedAsync(() => NativeClipboard.Capture(new(1024)), Budget, default);
            Check(malformed is { Clip.Kind: "text", Clip.Text: "plain", Failures: 1 }, "invalid RTF preserves plain text");
        }
        finally
        {
            await host.CopyAsync(original.Data, concealed: false, null, default);
            original.Data.Wipe();
        }
        Check(failures.Count == 0, "no clipboard failures: " + string.Join("; ", failures.Select(failure => failure.Message)));
    }

    private static async Task EarlyAndBusyAsync(ClipboardHost host, ClipboardHost reader, ClipboardSnapshot previous)
    {
        var offer = host.Prepare(previous, Text("never release this offer"), true);
        try
        {
            await host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
            var early = await reader.LockedAsync(() => NativeClipboard.Read(ClipboardFormats.Unicode, 4096L), Budget, default);
            Check(early.Status == ReadStatus.Unreadable && offer.ReadEarly && !await host.ArmAsync(offer, default),
                "a real pre-arm WM_RENDERFORMAT returns no bytes and withdraws input");
            Check(await host.SettleAsync(offer, Settlement.Restore, Budget) == SettleResult.Done, "early refusal restores");
        }
        finally { offer.Release(); }

        var prior = await host.SnapshotAsync(Budget, default);
        var late = host.Prepare(prior, Text("late"), true);
        try
        {
            await host.PublishAsync(late, DateTimeOffset.MaxValue, default);
            Check(await host.ArmAsync(late, default) && !await late.WaitForDeliveryAsync(TimeSpan.Zero), "the offer timed out");
            var read = await reader.LockedAsync(() => NativeClipboard.Read(ClipboardFormats.Unicode, 4096L), Budget, default);
            Check(read.Status == ReadStatus.Unreadable, "a late WM_RENDERFORMAT before restore returns no bytes");
            Check(await host.SettleAsync(late, Settlement.Restore, Budget) == SettleResult.Done, "timeout restores");
        }
        finally { late.Release(); }
        var held = host.Prepare(await host.SnapshotAsync(Budget, default), Text("held"), true);
        using var release = new ManualResetEventSlim();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await host.PublishAsync(held, DateTimeOffset.MaxValue, default);
            Check(await host.ArmAsync(held, default), "the second offer arms normally");
            var reading = reader.LockedAsync(() =>
            {
                var value = NativeClipboard.Read(ClipboardFormats.Unicode, 4096L);
                opened.SetResult();
                Check(release.Wait(TimeSpan.FromSeconds(10)), "the test released the reader");
                return value;
            }, Budget, default);
            await opened.Task.WaitAsync(Budget);
            try
            {
                Check(await host.SettleAsync(held, Settlement.Restore, TimeSpan.Zero) == SettleResult.Pending,
                    "an actual open reader defers cleanup");
            }
            finally { release.Set(); }
            Check(Content.DecodeText((await reading).Data!) == "held", "the armed reader obtained the offered data");
        }
        finally { release.Set(); held.Release(); }
        Check(Unicode((await host.SnapshotAsync(Budget, default)).Data) == "Draupnir test: previous clipboard",
            "the first free open resolves pending cleanup after the session released its buffers");

        uint old = host.Sequence;
        await reader.CopyAsync(Text("human copy"), false, null, default);
        await Reject<PasteRefusedException>(() => host.CopyAsync(Text("stale fallback"), true, old, default));
        Check(Unicode((await reader.SnapshotAsync(Budget, default)).Data) == "human copy",
            "the elevated fallback cannot overwrite a newer generation");
        await host.CopyAsync(Text("concealed"), true, null, default);
        await Reject<PasteRefusedException>(() => reader.CopyAsync(Text("fallback"), true, reader.Sequence, default));
        Check(Unicode((await host.SnapshotAsync(Budget, default)).Data) == "concealed",
            "the fallback refuses a foreign protected clipboard even when its generation still matches");
        await host.RevokeAsync();
        Check((await host.SnapshotAsync(Budget, default)).Data.Formats.Count == 0, "session lock clears a concealed copy");
    }

    private static async Task PipeAsync()
    {
        var problems = new Problems(TimeProvider.System);
        string name = "Draupnir.Tests." + Guid.NewGuid().ToString("N");
        using var before = new CancellationTokenSource();
        using var after = new CancellationTokenSource();
        int calls = 0;
        using (var server = new AgentPipe(name, () => before.IsCancellationRequested ? after.Token : before.Token, (request, _) =>
        {
            calls++;
            return Task.FromResult(request.Line.Replace("ping", "pong"));
        }, problems))
        {
            async Task Held(Action interrupt)
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(5000);
                await client.WriteAsync("ping"u8.ToArray());
                // Wait for the real listener to consume these bytes before ending the session.
                await Task.Run(client.WaitForPipeDrain).WaitAsync(Budget);
                interrupt();
                await client.WriteAsync("\n"u8.ToArray());
                var reply = JsonSerializer.Deserialize<JsonElement>(await Framing.ReadLineAsync(client, default).WaitAsync(Budget));
                Check(!reply.Flag("ok") && reply.Text("code") == CoreCode.Refused && reply.Text("status") == "aborted",
                    "a held Windows pipe receives a definite refusal");
            }
            await Held(before.Cancel);
            for (int connection = 0; connection < 2; connection++)
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(5000);
                await client.WriteAsync("""{"op":"ping"}"""u8.ToArray().Append((byte)'\n').ToArray());
                Check(await Framing.ReadLineAsync(client, default) == """{"op":"pong"}""", "the pipe answers one connection after another");
            }
            await Held(server.BeginShutdown);
        }
        Check(calls == 2 && problems.Current.Count == 0, "only fresh connections dispatch and session changes cause no problem");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new AgentPipe(name, () => default, async (_, token) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally
            {
                if (token.IsCancellationRequested) cancelled.SetResult();
                await audited.Task;
            }
            return "unexpected";
        }, problems);
        using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(5000);
            await client.WriteAsync("request\n"u8.ToArray());
            await started.Task.WaitAsync(Budget);
        }
        await cancelled.Task.WaitAsync(Budget);
        audited.SetResult();
        listener.Dispose();
        Check(problems.Current.All(item => item.Key == AgentPipe.ConnectionProblem), "the listener stopped after joining the responder");
    }
}
