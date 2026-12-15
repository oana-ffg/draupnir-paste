using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.Versioning;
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
        await WindowAsync();
        await ClipboardAsync();
        await PipeAsync();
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

    // A target app in this process: Ctrl+V makes it read the whole clipboard on its own window.
    private sealed class ReadingTarget(ClipboardHost reader) : IPasteTarget
    {
        internal Task<ClipboardSnapshot>? Reading { get; private set; }
        public bool Elevated() => false;
        public void PrepareInput() { }
        public uint ProcessId => (uint)Environment.ProcessId;
        public Task FocusAsync(bool activate, CancellationToken token) => Task.CompletedTask;
        public void Verify() { }

        public bool SendPaste()
        {
            Reading = Task.Run(() => reader.SnapshotAsync(Budget, default));
            return true;
        }
    }

    private static async Task ClipboardAsync()
    {
        var failures = new List<Exception>();
        using var host = new ClipboardHost(failures.Add);
        using var reader = new ClipboardHost(failures.Add);
        var original = await host.SnapshotAsync(Budget, default);
        if (original.Unrestorable is { } reason)
        {
            original.Data.Wipe();
            throw new InvalidOperationException($"The clipboard could not be put back afterwards ({reason}), so the real-clipboard tests did not touch it.");
        }
        try
        {
            await host.CopyAsync(Text("Draupnir test: previous clipboard"), concealed: false, default);
            var prior = await host.SnapshotAsync(Budget, default);
            Check(prior.Unrestorable == null && Unicode(prior.Data) == "Draupnir test: previous clipboard", "a plain copy is restorable");

            var target = new ReadingTarget(reader);
            var problems = new List<PasteProblem>();
            var outcome = await new PasteSession(host, PasteTimings.Default, problems.Add)
                .RunAsync(prior, Text("Draupnir test: pasted"), concealed: false, target, activate: true, default);
            var received = await target.Reading!;
            Check(Unicode(received.Data) == "Draupnir test: pasted", "the target receives the clip through delayed rendering");
            Check(received.Data.Formats.Any(entry => entry.Format == NativeClipboard.Exclude), "the offer is hidden from clipboard tools");
            Check(outcome is { Status: "restored", Delivery: "delivered" } && problems.Count == 0, "the request counts as delivery");

            var after = await reader.SnapshotAsync(Budget, default);
            Check(Unicode(after.Data) == "Draupnir test: previous clipboard", "the previous clipboard is back");
            Check(after.Data.Formats.Any(entry => entry.Format == NativeClipboard.History && BitConverter.ToUInt32(entry.Data) == 0),
                "a restore stays out of Windows clipboard history");

            await host.CopyAsync(Text("Draupnir test: concealed"), concealed: true, default);
            var read = await reader.LockedAsync(NativeClipboard.Capture, Budget, default);
            Check(read.Clip == null && read.Skipped == null, "a concealed copy is skipped by clipboard tools");
            var empty = await host.SnapshotAsync(Budget, default);
            Check(empty.Data.Formats.Count == 0 && empty.Unrestorable == null, "a paste over a concealed copy leaves the clipboard empty afterwards");
        }
        finally
        {
            await host.CopyAsync(original.Data, concealed: false, default);
            original.Data.Wipe();
        }
        Check(failures.Count == 0, "no clipboard failures: " + string.Join("; ", failures.Select(failure => failure.Message)));
    }

    private static async Task PipeAsync()
    {
        var problems = new Problems(TimeProvider.System);
        string name = "Draupnir.Tests." + Guid.NewGuid().ToString("N");
        using (new AgentPipe(name, (request, _) => Task.FromResult(request.Replace("ping", "pong")), problems))
        {
            for (int connection = 0; connection < 2; connection++)
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                await client.ConnectAsync(5000);
                await client.WriteAsync("""{"op":"ping"}"""u8.ToArray().Append((byte)'\n').ToArray());
                Check(await Framing.ReadLineAsync(client, default) == """{"op":"pong"}""", "the pipe answers one connection after another");
            }
        }
        Check(problems.Current.Count == 0, "the pipe served both connections without problems");

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new AgentPipe(name, async (_, token) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { if (token.IsCancellationRequested) cancelled.SetResult(); }
            return "unexpected";
        }, problems);
        using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await client.ConnectAsync(5000);
            await client.WriteAsync("request\n"u8.ToArray());
            await started.Task.WaitAsync(Budget);
        }
        await cancelled.Task.WaitAsync(Budget);
    }
}
