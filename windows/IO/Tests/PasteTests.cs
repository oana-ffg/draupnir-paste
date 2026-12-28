using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// The restorability classifier on real-world clipboards, the paste state machine, the agent reply
// path and the CF_DIBV5 builder.
internal static class PasteTests
{
    internal static async Task RunAsync()
    {
        Formats();
        await TestRun.Portable($"{nameof(PasteTests)}.{nameof(StoppedClipboardAsync)}", StoppedClipboardAsync);
        await TestRun.Portable(nameof(TransactionTests), TransactionTests.RunAsync);
        Timings();
        await TestRun.Portable(nameof(AgentAsync), AgentAsync);
        await TestRun.Portable(nameof(HeldConnectionsAsync), HeldConnectionsAsync);
        await TestRun.Portable(nameof(WaitingForCoreAsync), WaitingForCoreAsync);
        await TestRun.Portable(nameof(IdleListenerAsync), IdleListenerAsync);
        await TestRun.Portable(nameof(WipeFramesAsync), WipeFramesAsync);
        await TestRun.Portable(nameof(ReplyDeadlineAsync), ReplyDeadlineAsync);
        await TestRun.Portable(nameof(SlowCoreAsync), SlowCoreAsync);
        var problems = new Problems(new ManualClock());
        var blocked = new TaskCompletionSource();
        AgentConnection.Drain(blocked.Task, problems, TimeSpan.Zero);
        blocked.SetResult();
        problems.Clear("agent-pipe"); // successful listener restart
        Check(problems.Current.SingleOrDefault()?.Action != null, "reconnecting agents cannot clear an uncertain audit warning");
        Bitmaps();
    }

    // Registered formats get numbers from 0xC000 up; the real numbers differ per session.
    private static List<(uint, string?)> Listed(params object[] formats)
    {
        uint next = 0xC100;
        return formats.Select(format => format is string name ? (next++, (string?)name) : (Convert.ToUInt32(format), (string?)null)).ToList();
    }

    private static void Restores(List<(uint Format, string? Name)> listed, string description, params object[] skipped)
    {
        var copy = ClipboardFormats.Plan(listed);
        var expected = listed.Where(entry => !skipped.Contains(entry.Name ?? (object)entry.Format)).Select(entry => entry.Format).ToList();
        if (expected.Contains(8u) && expected.Contains(17u))
        {
            Check(copy.IndexOf(17u) < copy.IndexOf(8u), "prefer DIBV5 when both encodings are present");
            expected.Sort();
            copy.Sort();
        }
        Check(copy.SequenceEqual(expected), $"{description}: restored with exactly the expected formats skipped");
    }

    private static void Formats()
    {
        ClipboardFormats.CheckDelayed(ClipboardFormats.Unicode, advertised: true, error: 5);
        Throws<System.ComponentModel.Win32Exception>(() => ClipboardFormats.CheckDelayed(13, false, 0),
            "an unadvertised format fails even without a last error");
        Throws<System.ComponentModel.Win32Exception>(() => ClipboardFormats.CheckDelayed(13, false, 5),
            "an unadvertised format fails with a last error");
        Restores(Listed("HTML Format", "Chromium internal source URL", "Chromium internal source RFH token", 13u, 16u, 1u, 7u),
            "Chrome text copy");
        Restores(Listed("PNG", 8u, 2u, 17u, "HTML Format", "Chromium Web Custom MIME Data Format"), "Chrome image copy", 2u);
        Restores(Listed("Object Descriptor", "Rich Text Format", "HTML Format", 13u, 1u, 7u, 16u, "Link Source", "Link Source Descriptor",
            "ObjectLink", "Hyperlink", 14u, 3u, "Embed Source", "Native", "OwnerLink", "DataObject", "Ole Private Data"),
            "Word copy", 3u, "DataObject", "Ole Private Data");
        Restores(Listed("DataObject", "Biff12", "Biff8", "XML Spreadsheet", "HTML Format", 13u, 1u, 7u, 16u, "Csv", "Rich Text Format",
            4u, 5u, "Link", 14u, 3u, 2u, 8u, 17u, "Ole Private Data"), "Excel copy", "DataObject", 3u, 2u, "Ole Private Data");
        Restores(Listed("DataObject", "Shell IDList Array", "DataObjectAttributes", "Preferred DropEffect", "Shell Object Offsets", 15u,
            "FileName", "FileNameW", "Ole Private Data"), "Explorer file copy", "DataObject", "Ole Private Data");
        Restores(Listed(2u, 8u, 17u), "Print Screen", 2u);
        Restores(Listed(17u, 2u, 8u, "PNG"), "Snipping Tool screenshot", 2u);
        Restores(Listed("DataObject", 13u, 1u, 16u, 7u, "Ole Private Data"), "WPF text box", "DataObject", "Ole Private Data");
        Restores(Listed(0x80u, 0x82u, 0x83u, 0x8Eu, 0x81u, 0x200u, 0x2FFu, 0x300u, 9u, 0x7FFFu), "display, private and GDI formats",
            0x80u, 0x82u, 0x83u, 0x8Eu, 0x200u, 0x2FFu, 0x300u, 9u, 0x7FFFu);
    }

    private static void Timings()
    {
        var normal = PasteTimings.Default.Within(TimeSpan.FromSeconds(30));
        Check(normal == PasteTimings.Default, "a distant deadline keeps the normal waits");
        var tight = PasteTimings.Default.Within(TimeSpan.FromSeconds(4.5));
        var total = tight.Delivery + tight.Settle + tight.Closed + tight.Restore;
        Check(total <= TimeSpan.FromSeconds(4.2) && tight.Restore >= TimeSpan.FromMilliseconds(250), "waits fit before the agent deadline");
        var late = PasteTimings.Default.Within(TimeSpan.FromMilliseconds(200));
        Check(late.Delivery == TimeSpan.FromMilliseconds(250) && late.Restore == TimeSpan.FromMilliseconds(250), "minimum waits remain");
    }

    private sealed class Desktop : IAgentDesktop
    {
        internal readonly List<(Guid Id, string Outcome, string? Code)> Reports = [];
        internal bool FailAudit, Reported;
        internal bool Requested = true;
        internal int Attempts, Activity;
        internal Func<Task>? BeforeAudit;
        internal Func<CancellationToken, Task<PasteOutcome>>? RunPaste;
        public async Task AuditAsync(Guid id, string outcome, string? code)
        {
            if (BeforeAudit != null) await BeforeAudit();
            Reports.Add((id, outcome, code));
            if (FailAudit) throw new IOException("audit unavailable");
        }
        public void AuditFailed(Exception error) => Reported = error is IOException;
        public uint ClipboardSequence => 1;
        public CancellationToken Session { get; set; }
        public long? ForegroundGeneration { get; set; } = 0;
        internal string? Foreground { get; init; } = "notepad.exe#1234";
        internal Exception? Failure { get; init; }
        internal (string Target, string Text)? Pasted { get; private set; }
        internal Action? Querying;
        public string? ForegroundTarget()
        {
            Querying?.Invoke();
            return Foreground;
        }
        public string Shortcut => "Alt+Win+V";
        public bool CapturePaused => true;

        public Task<PasteOutcome> PasteAsync(string target, string text, long generation, uint sequence, DateTimeOffset deadline, CancellationToken token)
        {
            Attempts++;
            Pasted = (target, text);
            if (RunPaste != null) return RunPaste(token);
            return Failure != null ? Task.FromException<PasteOutcome>(Failure) : Task.FromResult(new PasteOutcome("restored", Requested));
        }
    }

    private const string Secret = "hunter2-correct-horse";
    private static readonly Guid Audit = Guid.NewGuid();
    private static readonly string Inject = JsonSerializer.Serialize(new { ok = true, inject = true, auditId = Audit, text = Secret, target = "notepad.exe#1234", concealed = false });

    private static async Task<(JsonElement Reply, string Raw, int Changed, int CoreCalls)> AskAsync(string request, string coreReply, Desktop desktop,
        CancellationToken token = default)
    {
        int changed = 0, calls = 0;
        string raw = await AgentBroker.RespondAsync(new(request, desktop.Session), (_, _) =>
        {
            calls++;
            return Task.FromResult(coreReply);
        }, desktop, () => changed++, () => desktop.Activity++, TimeProvider.System, token);
        return (JsonSerializer.Deserialize<JsonElement>(raw), raw, changed, calls);
    }

    private static string Request(string op) => JsonSerializer.Serialize(new { op, agent = "review", requestId = Guid.NewGuid(), deadline = DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeMilliseconds() });

    private static void Private(string raw, string description)
    {
        var reply = JsonSerializer.Deserialize<JsonElement>(raw);
        Check(!reply.TryGetProperty("auditId", out _) && !raw.Contains(Audit.ToString()) && !reply.TryGetProperty("inject", out _) && !reply.TryGetProperty("text", out _) && !reply.TryGetProperty("target", out _) &&
            !raw.Contains(Secret, StringComparison.Ordinal), description + ": the reply never carries the injection envelope");
    }

    private static async Task StoppedClipboardAsync()
    {
        async Task Refusal(Action<TransactionTests.Fixture> arrange, int empties = 0, bool restoreFailed = false)
        {
            using var f = new TransactionTests.Fixture();
            arrange(f);
            var desktop = new Desktop { RunPaste = token => f.Flow.AgentPasteAsync(f.Target,
                new ClipboardData([(13u, new byte[] { 2 })]), f.Board.Sequence, f.Clock.Now.AddSeconds(5), token) };
            var (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject, desktop);
            Check(!reply.Flag("ok") && reply.Text("status") == "aborted" && reply.Text("code") == CoreCode.Refused &&
                !reply.TryGetProperty("delivery", out _) && !f.Target.Sent && f.Board.Empties == empties &&
                desktop.Reports.Single() == (Audit, "refused", CoreCode.Refused), "a stopped paste has a definite refusal and audit");
            Check(restoreFailed ? reply.Text("clipboard") == "restore_failed" && f.Board.Request(42) == null :
                !reply.TryGetProperty("clipboard", out _) && f.Board.Text == 1, "refusal includes only real cleanup failures");
            Private(raw, "shutdown");
        }

        await Refusal(f => f.Target.Focus = f.Host.BeginShutdown);
        await Refusal(f => f.Board.Stopped = true);
        await Refusal(f => f.Target.Focus = () => f.Board.Stopped = true);
        await Refusal(f => f.Board.AfterPublish = f.Host.BeginShutdown, empties: 2);
        await Refusal(f => f.Target.VerifyAction = () =>
        {
            if (f.Board.Owner is ClipboardHost.Offer { Armed: true }) f.Host.BeginShutdown();
        }, empties: 2);
        await Refusal(f => f.Board.AfterPublish = () => f.Board.Stopped = true, empties: 1, restoreFailed: true);
    }

    private static async Task AgentAsync()
    {
        var (reply, _, _, calls) = await AskAsync(Request("target"), "unused", new Desktop());
        Check(reply.Flag("ok") && reply.Text("target") == "notepad.exe#1234" && calls == 0, "target is answered by the shell");
        var clock = new ManualClock { Now = DateTimeOffset.UtcNow };
        var slow = new Desktop { Querying = () => clock.Now += TimeSpan.FromSeconds(30) };
        string late = await AgentBroker.RespondAsync(new(Request("target"), slow.Session), (_, _) => throw new Exception(), slow,
            () => { }, () => { }, clock, default);
        var expiredTarget = JsonSerializer.Deserialize<JsonElement>(late);
        Check(expiredTarget.Text("code") == CoreCode.Expired && !expiredTarget.TryGetProperty("target", out _),
            "a query that outlives its deadline cannot return a window");
        using var querying = new CancellationTokenSource();
        var rotated = new Desktop { Session = querying.Token };
        rotated.Querying = () => rotated.Session = default; // between exchanging the token and cancelling the old one
        (reply, _, _, calls) = await AskAsync(Request("target"), "unused", rotated);
        Check(reply.Text("code") == CoreCode.Refused && !reply.TryGetProperty("target", out _) && calls == 0,
            "a query crossing a session change cannot return the new foreground");
        foreach (string invalid in new[]
        {
            """{"op":"target","deadline":1}""",
            Request("target").Replace("review", "bad agent"),
            Request("target").Replace("requestId", "missing"),
            Request("target").Replace("{", """{"op":"history","""),
            JsonSerializer.Serialize(new { op = "target", agent = "review", requestId = Guid.NewGuid(), deadline = long.MaxValue })
        })
        {
            (reply, _, _, calls) = await AskAsync(invalid, "unused", new Desktop());
            Check(reply.Text("code") == CoreCode.Invalid && calls == 0, "target rejects malformed envelopes before dispatch");
        }
        foreach (var op in new[] { "target", "paste-once" })
        {
            var expired = JsonSerializer.Serialize(new { op, agent = "review", requestId = Guid.NewGuid(), deadline = long.MinValue });
            (reply, _, _, calls) = await AskAsync(expired, "unused", new Desktop());
            Check(reply.Text("code") == CoreCode.Expired && calls == 0, "an expired envelope cannot reach the desktop or core");
        }
        (reply, _, _, _) = await AskAsync(Request("target"), "unused", new Desktop { Foreground = null });
        Check(reply.Text("code") == PasteCode.TargetMismatch && !reply.Flag("ok"), "an unknown foreground cannot be targeted");
        var untracked = new Desktop { ForegroundGeneration = null };
        (reply, _, _, calls) = await AskAsync(Request("target"), "unused", untracked);
        Check(!reply.Flag("ok") && reply.Text("code") == PasteCode.TargetMismatch && !reply.TryGetProperty("target", out _) && calls == 0,
            "a live foreground HWND cannot be advertised without a working hook");
        (reply, _, _, _) = await AskAsync(Request("paste-once"), Inject, untracked);
        Check(untracked.Attempts == 0 && reply.Text("code") == PasteCode.TargetMismatch &&
            untracked.Reports.Single() == (Audit, "refused", PasteCode.TargetMismatch), "untracked paste fails with the same code");
        (reply, _, _, calls) = await AskAsync("{", "unused", new Desktop());
        Check(reply.Text("code") == CoreCode.Invalid && calls == 0, "malformed JSON is invalid");
        (reply, _, _, _) = await AskAsync("[1]", "unused", new Desktop());
        Check(reply.Text("code") == CoreCode.Invalid, "a request must be an object");
        (reply, _, _, _) = await AskAsync("""{"op":"history","deadline":"soon"}""", """{"ok":true,"items":[]}""", new Desktop());
        Check(reply.Text("code") == CoreCode.Invalid, "all requests require a valid envelope");

        var (_, raw, changed, _) = await AskAsync(Request("history"), """{"ok":true,"items":[]}""", new Desktop());
        Check(raw == """{"ok":true,"items":[]}""" && changed == 0, "read-only replies pass through without a refresh");
        (_, _, changed, _) = await AskAsync(Request("stage"), """{"ok":true,"id":"a"}""", new Desktop());
        Check(changed == 1, "staging refreshes the shelf");
        (_, _, changed, _) = await AskAsync(Request("stage"), """{"ok":false,"code":"refused","error":"no"}""", new Desktop());
        Check(changed == 0, "a refused stage changes nothing");
        (reply, _, changed, _) = await AskAsync(Request("config"), """{"ok":true,"retentionDays":30}""", new Desktop());
        Check(reply.Number("retentionDays") == 30 && reply.Text("shortcut") == "Alt+Win+V" && reply.Flag("capturePaused") && changed == 0,
            "config adds the shortcut and capture state, as on macOS");
        (_, raw, _, _) = await AskAsync(Request("config"), """{"ok":false,"code":"busy","error":"later"}""", new Desktop());
        Check(raw == """{"ok":false,"code":"busy","error":"later"}""", "a failed config passes through");

        var slotRead = new Desktop { Failure = new ClipboardStoppedException("pump stopped") };
        (reply, _, changed, _) = await AskAsync(Request("slot.get"), """{"ok":true,"text":"stored"}""", slotRead);
        Check(reply.Text("text") == "stored" && changed == 0 && slotRead.Attempts == 0 && slotRead.Reports.Count == 0,
            "a slot read is a core operation even when the clipboard is unavailable");
        foreach (var op in new[] { "slot.put", "slot.delete" })
        {
            var slot = new Desktop();
            (_, _, changed, _) = await AskAsync(Request(op), """{"ok":true}""", slot);
            Check(changed == 0 && slot.Activity == 1, "slot changes refresh only Activity");
        }
        var restored = new Desktop();
        (_, _, changed, _) = await AskAsync(Request("archive.restore"), """{"ok":true}""", restored);
        Check(changed == 1 && restored.Activity == 0, "archive restoration refreshes history once");
        using var beforeLock = new CancellationTokenSource();
        var locked = new Desktop { Session = beforeLock.Token };
        var lockedReply = await AgentBroker.RespondAsync(new(Request("paste-once"), locked.Session), (_, _) =>
        {
            locked.Session = default;
            beforeLock.Cancel();
            return Task.FromResult(Inject);
        }, locked, () => throw new Exception("Paste scheduled sync"), () => { }, TimeProvider.System, default);
        Check(locked.Attempts == 0 && locked.Reports.Single() == (Audit, "refused", "refused") &&
            JsonSerializer.Deserialize<JsonElement>(lockedReply).Text("code") == CoreCode.Refused,
            "locking during approval invalidates the paste even if the foreground did not change");
        var desktop = new Desktop();
        var moved = await AgentBroker.RespondAsync(new(Request("paste-once"), desktop.Session), (_, _) =>
        {
            desktop.ForegroundGeneration += 2;
            return Task.FromResult(Inject);
        }, desktop, () => throw new Exception("Paste scheduled sync"), () => { }, TimeProvider.System, default);
        Check(desktop.Pasted == null && JsonSerializer.Deserialize<JsonElement>(moved).Text("code") == "target_mismatch",
            "leaving and returning during core approval invalidates the request");
        (reply, raw, changed, _) = await AskAsync(Request("paste-once"), Inject, desktop);
        Check(reply.Flag("ok") && reply.Text("status") == "restored" && reply.Text("delivery") == "delivered" && changed == 0 && desktop.Activity == 1,
            "a paste reports its status and delivery");
        Check(desktop.Pasted == ("notepad.exe#1234", Secret), "the desktop receives only target and text");
        Private(raw, "paste");
        Check(desktop.Reports.SequenceEqual([(Audit, "refused", "target_mismatch"), (Audit, "delivered", (string?)null)]),
            "approval is separate from shell delivery and refusal");
        var auditFailure = new Desktop { FailAudit = true, Requested = false };
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject, auditFailure);
        Check(reply.Flag("ok") && auditFailure.Reported && auditFailure.Attempts == 1 &&
            auditFailure.Reports.Single() == (Audit, "not_requested", (string?)null), "an audit failure never repeats or misreports input");
        Private(raw, "audit failure");
        using var lost = new CancellationTokenSource();
        var disconnectedDesktop = new Desktop();
        await Reject<OperationCanceledException>(() => AgentBroker.RespondAsync(new(Request("paste-once"), disconnectedDesktop.Session), (_, _) =>
        {
            lost.Cancel();
            return Task.FromResult(Inject);
        }, disconnectedDesktop, () => throw new Exception("Paste scheduled sync"), () => { }, TimeProvider.System, lost.Token));
        Check(disconnectedDesktop.Attempts == 0 && disconnectedDesktop.Reports.Single() == (Audit, "refused", "refused"),
            "an approval arriving after disconnect is audited without input");
        var missing = new Desktop();
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject.Replace(Audit.ToString(), "bad"), missing);
        Check(!reply.Flag("ok") && missing.Attempts == 0, "missing or corrupt audit tokens fail closed");
        (reply, raw, _, _) = await AskAsync(Request("config"), JsonSerializer.Serialize(new { ok = true, auditId = Audit }), missing);
        Private(raw, "misplaced audit token");

        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject,
            new Desktop { Failure = new PasteRefusedException(PasteRefusal.Elevated, "The target window runs as administrator.") });
        Check(!reply.Flag("ok") && reply.Text("status") == "aborted" && reply.Text("code") == CoreCode.Refused, "an elevated target is refused");
        Private(raw, "refusal");
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject,
            new Desktop { Failure = new PasteRefusedException(PasteRefusal.Unrestorable, Secret) });
        Check(reply.Text("code") == "unrestorable" && !raw.Contains(Secret), "clipboard format names stay local");
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject,
            new Desktop { Failure = new PasteRefusedException(PasteRefusal.ClipboardBusy, "busy") });
        Check(reply.Text("code") == CoreCode.Busy, "a busy clipboard is retryable");
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject, new Desktop { Failure = new OperationCanceledException() });
        Check(reply.Text("status") == "aborted" && reply.Text("code") == CoreCode.Refused, "shutdown before expiry is a refusal");
        Private(raw, "shutdown");
        var interrupted = new Desktop { Failure = new PasteRefusedException(PasteRefusal.Cancelled, Secret, SettleResult.Failed) };
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject, interrupted);
        Check(reply.Text("code") == CoreCode.Refused && reply.Text("clipboard") == "restore_failed" &&
            interrupted.Reports.Single() == (Audit, "refused", CoreCode.Refused), "failed cleanup preserves cancellation in reply and audit");
        Private(raw, "cancel after publishing");
        desktop = new Desktop();
        (reply, raw, _, _) = await AskAsync(Request("paste-once"), """{"ok":true,"inject":false,"text":"x","target":"y"}""", desktop);
        Check(reply.Text("code") == CoreCode.Refused && desktop.Pasted == null, "only inject:true pastes");
        Private(raw, "not injected");

        (reply, raw, _, _) = await AskAsync(Request("paste-once"), Inject,
            new Desktop { Failure = new PasteRefusedException(PasteRefusal.TargetChanged, Secret, SettleResult.Failed) });
        Check(reply.Text("code") == "target_mismatch" && reply.Text("clipboard") == "restore_failed", "cleanup failure accompanies a refusal");
        Private(raw, "cleanup");
        var blocked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = AgentConnection.RespondAsync(AgentConnection.ObserveAsync(disconnected.Task), async token =>
        {
            began.SetResult();
            try { return await blocked.Task.WaitAsync(token).Bounded("responder cancellation"); }
            finally { if (token.IsCancellationRequested) closed.SetResult(); }
        }, default);
        await began.Task.Bounded("responder start");
        disconnected.SetResult(0);
        await Reject<EndOfStreamException>(() => connection);
        await closed.Task.Bounded("responder close");
        var broken = await AgentConnection.ObserveAsync(Task.FromException<int>(new IOException("already closed")));
        Check(broken == PeerEnd.Broken, "a completed peer fault is observed without rethrowing during cleanup");
        Throws<InvalidDataException>(() => AgentConnection.CheckClose(PeerEnd.ExtraInput), "a second request is rejected");
        foreach (bool stopping in new[] { false, true })
            await DisconnectDuringApprovalAsync(stopping);
        using var shutdown = new CancellationTokenSource();
        shutdown.Cancel();
        await Reject<OperationCanceledException>(() => AskAsync(Request("paste-once"), Inject,
            new Desktop { Failure = new OperationCanceledException() }, shutdown.Token));
    }

    private static NamedPipeServerStream TestPipe(string name) =>
        new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            AgentConnection.BufferSize, AgentConnection.BufferSize);

    private static async Task HeldConnectionsAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            // The five-argument constructor requests 0/0. Report the actual quotas
            // on this Windows version without depending on them for any exchange.
            using var defaults = new NamedPipeServerStream(Guid.NewGuid().ToString("N"), PipeDirection.InOut,
                1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Console.WriteLine($"[portable] Default pipe buffers in={defaults.InBufferSize} out={defaults.OutBufferSize}, " +
                $"agent requests {AgentConnection.BufferSize} each way");
        }

        foreach (var op in new[] { "paste-once", "target", "slot.put", "slot.get", "slot.delete", "stage" })
        {
            var sessions = new DesktopSessions();
            using var stop = new CancellationTokenSource();
            string name = Guid.NewGuid().ToString("N");
            using var pipe = TestPipe(name);
            int dispatches = 0, changes = 0;
            var desktop = new Desktop { Session = sessions.Agent, Querying = () => dispatches++ };
            void Transition(bool leaving)
            {
                sessions.Change(leaving);
                desktop.Session = sessions.Agent;
            }

            Task<string> Answer(AgentRequest request, CancellationToken token) => AgentBroker.RespondAsync(request, (_, _) =>
            {
                dispatches++;
                return Task.FromResult(op == "paste-once" ? Inject : """{"ok":true}""");
            }, desktop, () => changes++, () => desktop.Activity++, TimeProvider.System, token);

            async Task Exchange(string boundary, Action? duringRead)
            {
                string exchange = $"{op} / {boundary}";
                Console.WriteLine($"[portable] Held pipe {exchange}");
                int before = dispatches, audits = desktop.Reports.Count, attempts = desktop.Attempts;
                int refreshes = changes + desktop.Activity;
                using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                var accepted = AgentConnection.AcceptAsync(pipe, () => desktop.Session, stop.Token);
                await client.ConnectAsync().Bounded($"{exchange} connect");
                var connection = await accepted.Bounded($"{exchange} accept");
                var frame = JsonNode.Parse(Request(op))!.AsObject();
                if (op.StartsWith("slot.", StringComparison.Ordinal)) frame["name"] = "note";
                if (op is "paste-once" or "stage" or "slot.put") frame["text"] = "a note";
                if (op is "paste-once" or "stage" or "slot.put" or "slot.delete") frame["purpose"] = "session check";
                if (op == "paste-once") frame["target"] = desktop.Foreground;
                // Exercise backpressure even on platforms with large socket buffers.
                if (op == "stage") frame["text"] = new string('x', Framing.Limit / 2);
                // Even an overlapped write can need a reader before it completes.
                // Withhold the terminator so the request cannot dispatch until the boundary.
                var serving = connection.ServeAsync(Answer);
                string raw;
                try
                {
                    await client.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(frame)).AsTask().Bounded($"{exchange} write frame");
                    Check(!serving.IsCompleted, "the incomplete request is still in flight");
                    duringRead?.Invoke();
                    await client.WriteAsync("\n"u8.ToArray()).AsTask().Bounded($"{exchange} write terminator");
                    raw = await Framing.ReadLineAsync(client, default).Bounded($"{exchange} read reply");
                }
                finally
                {
                    client.Dispose();
                    await serving.Bounded($"{exchange} join server");
                    await Task.Run(pipe.Disconnect).Bounded($"{exchange} disconnect");
                }

                var reply = JsonSerializer.Deserialize<JsonElement>(raw);
                if (duringRead == null)
                {
                    Check(reply.Flag("ok") && dispatches == before + 1, $"fresh {op} after rotation runs exactly once");
                    return;
                }
                Check(!reply.Flag("ok") && reply.Text("code") == CoreCode.Refused && reply.Text("status") == "aborted" &&
                    dispatches == before && desktop.Attempts == attempts && desktop.Reports.Count == audits &&
                    changes + desktop.Activity == refreshes && !desktop.Reported,
                    $"{op} held across {boundary} must be refused without dispatch, audit or refresh");
                Private(raw, boundary);
            }

            await Exchange("lock, disconnect or suspend", () => Transition(leaving: true));
            await Exchange("fresh while locked", null);
            await Exchange("unlock, reconnect or resume", () => Transition(leaving: false));
            await Exchange("fresh after return", null);
            // The desktop exchanges the source before it signals cancellation.
            using var replacement = new CancellationTokenSource();
            await Exchange("session exchange", () => desktop.Session = replacement.Token);
            await Exchange("shutdown", stop.Cancel);
        }
    }

    private static async Task WaitingForCoreAsync()
    {
        // Hold the real managed gate. Both delegates return synthetic replies before
        // P/Invoke, so even a failed guard cannot reach native code.
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = Core.AgentAsync(Request("stage"), () =>
        {
            entered.SetResult();
            Check(release.Wait(TestRun.Limit), "the first request was released");
            return AgentBroker.SessionEnded();
        });
        var sessions = new DesktopSessions();
        var desktop = new Desktop { Session = sessions.Agent };
        int calls = 0;
        string Dispatch()
        {
            calls++;
            return Inject;
        }
        Task<string> Submit() => AgentBroker.RespondAsync(new(Request("paste-once"), desktop.Session),
            (line, beforeDispatch) => Core.AgentAsync(line, () => beforeDispatch() ?? Dispatch()),
            desktop, () => throw new Exception("unexpected refresh"), () => desktop.Activity++, TimeProvider.System, default);

        Task<string> pending;
        try
        {
            await entered.Task.Bounded("enter core gate");
            pending = Submit();
            Check(!pending.IsCompleted, "the second request is waiting at the gate");
            sessions.Change(leaving: false);
            desktop.Session = sessions.Agent;
        }
        finally
        {
            release.Set();
            await blocker.Bounded("release core gate");
        }
        var result = JsonSerializer.Deserialize<JsonElement>(await pending.Bounded("stale dispatch after core gate"));
        Check(result.Text("code") == CoreCode.Refused && result.Text("status") == "aborted" &&
            calls == 0 && desktop.Attempts == 0 && desktop.Activity == 0 && desktop.Reports.Count == 0,
            "a session change at the managed gate prevents native dispatch, approval and audit");
        var fresh = JsonSerializer.Deserialize<JsonElement>(await Submit().Bounded("fresh dispatch after core gate"));
        Check(fresh.Flag("ok") && calls == 1 && desktop.Attempts == 1 && desktop.Reports.Single() == (Audit, "delivered", null),
            "a fresh request through the same gate is dispatched and audited once");
    }

    private static async Task IdleListenerAsync()
    {
        using var idle = new CancellationTokenSource();
        using var fresh = new CancellationTokenSource();
        string name = Guid.NewGuid().ToString("N");
        using var pipe = TestPipe(name);
        var rearmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepting = AgentConnection.AcceptAsync(pipe, () =>
        {
            if (!idle.IsCancellationRequested) return idle.Token;
            rearmed.TrySetResult();
            return fresh.Token;
        }, default);
        idle.Cancel();
        await rearmed.Task.Bounded("rearm cancelled accept");
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync().Bounded("connect after rearm");
        var connection = await accepting.Bounded("accept after rearm");
        var serving = connection.ServeAsync((request, _) => Task.FromResult(request.Session == fresh.Token ? "fresh" : "stale"));
        try
        {
            await Framing.WriteLineAsync(client, "request", default).Bounded("write after rearm");
            string reply = await Framing.ReadLineAsync(client, default).Bounded("read reply after rearm");
            Check(reply == "fresh", "an idle listener accepts the next session's first request");
        }
        finally
        {
            client.Dispose();
            await serving.Bounded("join rearmed server");
        }
    }

    private static async Task DisconnectDuringApprovalAsync(bool stopping)
    {
        var peer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var approval = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var desktop = new Desktop { BeforeAudit = () => { auditing.SetResult(); return commit.Task; } };
        var connection = AgentConnection.RespondAsync(AgentConnection.ObserveAsync(peer.Task), async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            return await AgentBroker.RespondAsync(new(Request("paste-once"), desktop.Session), (_, _) => approval.Task, desktop,
                () => { }, () => { }, TimeProvider.System, token);
        }, stop.Token);
        if (stopping) stop.Cancel();
        else peer.SetException(new IOException("broken pipe"));
        await cancelled.Task.Bounded("approval cancellation");
        approval.SetResult(Inject);
        await auditing.Task.Bounded("audit after disconnect");
        bool held = !connection.IsCompleted;
        commit.SetResult();
        if (stopping) await Reject<OperationCanceledException>(() => connection);
        else await Reject<IOException>(() => connection);
        Check(held && desktop.Attempts == 0 && desktop.Reports.Single() == (Audit, "refused", CoreCode.Refused),
            "the connection must join an approved request and its final audit on disconnect or shutdown");
    }

    private sealed class ObservedStream(byte[] data) : MemoryStream(data)
    {
        internal Memory<byte> Frame { get; private set; }
        internal ReadOnlyMemory<byte> Reply { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            Reply = buffer;
            return ValueTask.CompletedTask;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Frame.IsEmpty) Frame = buffer;
            return base.ReadAsync(buffer, token);
        }
    }

    private static async Task WipeFramesAsync()
    {
        foreach (bool truncated in new[] { false, true })
        {
            using var stream = new ObservedStream(Content.Utf8.GetBytes(Secret + (truncated ? "" : "\n")));
            if (truncated) await Reject<EndOfStreamException>(() => Framing.ReadLineAsync(stream, default));
            else Check(await Framing.ReadLineAsync(stream, default) == Secret, "framed request survives decoding");
            Check(!stream.Frame.IsEmpty && !stream.Frame.Span.ContainsAnyExcept((byte)0),
                "a completed or rejected frame leaves no plaintext in the pipe buffer");
            await Framing.WriteLineAsync(stream, Secret, default);
            Check(!stream.Reply.IsEmpty && !stream.Reply.Span.ContainsAnyExcept((byte)0), "reply bytes are wiped after writing");
        }
    }

    private static async Task SlowCoreAsync()
    {
        // The deadline passes while the core still holds the request: it may yet run,
        // so the reply must leave the outcome open (exit 75 in the CLI), not claim a refusal.
        var clock = new ManualClock { Now = DateTimeOffset.UtcNow };
        var running = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = AgentBroker.RespondAsync(new(Request("stage"), default), (_, _) => running.Task, new Desktop(),
            () => { }, () => { }, clock, default);
        Check(!pending.IsCompleted, "the broker waits for the core");
        clock.AdvanceTo(clock.Now.AddSeconds(16));
        var reply = JsonSerializer.Deserialize<JsonElement>(await pending.Bounded("slow core reply"));
        Check(reply.Text("code") == CoreCode.Error, "a request still inside the core has an unknown outcome");
        running.SetResult("""{"ok":true}""");
    }

    private static async Task ReplyDeadlineAsync()
    {
        var clock = new ManualClock { Now = DateTimeOffset.UtcNow };
        string request = Request("target");
        clock.Now += TimeSpan.FromSeconds(30);
        string expired = await AgentBroker.RespondAsync(new(request, default), (_, _) => throw new Exception(), new Desktop(),
            () => { }, () => { }, clock, default);
        using var pipe = new MemoryStream();
        var peer = new TaskCompletionSource<PeerEnd>();
        TimeSpan budget = default;
        clock.Scheduled = due => budget = due;
        var writing = AgentConnection.ReplyAsync(pipe, expired, peer.Task, clock);
        Check(JsonSerializer.Deserialize<JsonElement>(pipe.ToArray()).Text("code") == CoreCode.Expired && !writing.IsCompleted,
            "even a request past its deadline can write a refusal and wait for EOF");
        Check(budget == TimeSpan.FromSeconds(1), "only a second is reserved for reply and EOF");
        clock.AdvanceTo(clock.Now.AddSeconds(1));
        await Reject<OperationCanceledException>(() => writing);
    }

    private static void Bitmaps()
    {
        // Top-down rows: red, then green with half alpha.
        byte[] pixels = [0, 0, 255, 255, 0, 0, 255, 255, 0, 255, 0, 128, 0, 255, 0, 128];
        var dib = Dib.V5(2, 2, pixels);
        int Field(int offset) => BitConverter.ToInt32(dib, offset);
        Check(dib.Length == 124 + 16 && Field(0) == 124 && Field(4) == 2 && Field(8) == 2 && Field(16) == 3 && (uint)Field(52) == 0xFF000000 &&
            Field(56) == 0x73524742, "CF_DIBV5 header with alpha and sRGB");
        Check(dib.AsSpan(124, 8).SequenceEqual(pixels.AsSpan(8, 8)) && dib.AsSpan(132, 8).SequenceEqual(pixels.AsSpan(0, 8)), "rows are bottom-up");
        var bitmap = Content.BitmapHeader(dib);
        Check(BitConverter.ToInt32(bitmap, 10) == 14 + 124, "the worker accepts its own CF_DIBV5");
        Throws<ArgumentException>(() => Dib.V5(2, 2, pixels[..12]), "a short pixel buffer is rejected");
    }
}
