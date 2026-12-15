using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
        await SessionAsync();
        Timings();
        await AgentAsync();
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
        Check(copy.SequenceEqual(expected), $"{description}: restored with exactly the expected formats skipped");
    }

    private static void Formats()
    {
        Restores(Listed("HTML Format", "Chromium internal source URL", "Chromium internal source RFH token", 13u, 16u, 1u, 7u),
            "Chrome text copy");
        Restores(Listed("PNG", 8u, 2u, 17u, "HTML Format", "Chromium Web Custom MIME Data Format"), "Chrome image copy", 2u, 17u);
        Restores(Listed("Object Descriptor", "Rich Text Format", "HTML Format", 13u, 1u, 7u, 16u, "Link Source", "Link Source Descriptor",
            "ObjectLink", "Hyperlink", 14u, 3u, "Embed Source", "Native", "OwnerLink", "DataObject", "Ole Private Data"),
            "Word copy", 3u, "DataObject", "Ole Private Data");
        Restores(Listed("DataObject", "Biff12", "Biff8", "XML Spreadsheet", "HTML Format", 13u, 1u, 7u, 16u, "Csv", "Rich Text Format",
            4u, 5u, "Link", 14u, 3u, 2u, 8u, 17u, "Ole Private Data"), "Excel copy", "DataObject", 3u, 2u, 17u, "Ole Private Data");
        Restores(Listed("DataObject", "Shell IDList Array", "DataObjectAttributes", "Preferred DropEffect", "Shell Object Offsets", 15u,
            "FileName", "FileNameW", "Ole Private Data"), "Explorer file copy", "DataObject", "Ole Private Data");
        Restores(Listed(2u, 8u, 17u), "Print Screen", 2u, 17u);
        Restores(Listed(17u, 2u, 8u, "PNG"), "Snipping Tool screenshot", 2u, 8u);
        Restores(Listed("DataObject", 13u, 1u, 16u, 7u, "Ole Private Data"), "WPF text box", "DataObject", "Ole Private Data");
        Restores(Listed(0x80u, 0x82u, 0x83u, 0x8Eu, 0x81u, 0x200u, 0x2FFu, 0x300u, 9u, 0x7FFFu), "display, private and GDI formats",
            0x80u, 0x82u, 0x83u, 0x8Eu, 0x200u, 0x2FFu, 0x300u, 9u, 0x7FFFu);
    }

    private sealed class Offer : IPasteOffer
    {
        private readonly TaskCompletionSource delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Armed { get; private set; }
        public Task Delivered => delivered.Task;
        public void Arm() => Armed = true;
        // A request before Arm is a clipboard monitor, not the paste.
        internal void Request()
        {
            if (Armed) delivered.TrySetResult();
        }
    }

    private sealed class Clipboard(SettleResult result) : IClipboardHost
    {
        internal Offer? Current { get; private set; }
        internal List<Settlement> Settled { get; } = [];
        internal bool Concealed { get; private set; }

        public Task<IPasteOffer> OfferAsync(ClipboardData payload, bool concealed, uint targetProcess, CancellationToken token)
        {
            Concealed = concealed;
            Current = new Offer();
            Current.Request();
            return Task.FromResult<IPasteOffer>(Current);
        }

        public Task<SettleResult> SettleAsync(IPasteOffer offer, ClipboardSnapshot prior, Settlement settlement, TimeSpan budget)
        {
            Check(offer == Current, "the offer that was made is settled");
            Settled.Add(settlement);
            return Task.FromResult(result);
        }

        public Task WaitClosedAsync(TimeSpan timeout) => Task.CompletedTask;
    }

    private sealed class Target(Clipboard clipboard) : IPasteTarget
    {
        internal Exception? Refuse { get; init; }
        internal bool Requests { get; init; } = true;
        internal bool Released { get; init; } = true;
        internal bool Sent { get; private set; }
        public bool Elevated() => false;
        public void PrepareInput() { }
        public uint ProcessId => 42;
        public Task FocusAsync(bool activate, CancellationToken token) => Task.CompletedTask;
        public void Verify()
        {
            if (Refuse is PasteRefusedException { Reason: PasteRefusal.TargetChanged }) throw Refuse;
        }

        public bool SendPaste()
        {
            if (Refuse is PasteRefusedException { Reason: PasteRefusal.InputBlocked }) throw Refuse;
            Check(clipboard.Current!.Armed, "the offer is armed before the keystroke");
            Sent = true;
            if (Requests) clipboard.Current.Request();
            return Released;
        }
    }

    private static readonly PasteTimings Quick = new(TimeSpan.FromMilliseconds(100), TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
    private static readonly ClipboardData Payload = new([(13, new byte[] { 0x61, 0, 0, 0 })]);

    private static async Task<(PasteOutcome? Outcome, Clipboard Clipboard, Target Target, List<PasteProblem> Problems)> PasteAsync(
        SettleResult result = SettleResult.Done, string? unrestorable = null, bool concealed = false, Exception? refuse = null,
        bool requests = true, bool released = true, CancellationToken token = default)
    {
        var clipboard = new Clipboard(result);
        var target = new Target(clipboard) { Refuse = refuse, Requests = requests, Released = released };
        var problems = new List<PasteProblem>();
        var prior = new ClipboardSnapshot(new([(13, new byte[] { 0x62, 0, 0, 0 })]), unrestorable);
        var outcome = await new PasteSession(clipboard, Quick, problems.Add).RunAsync(prior, Payload, concealed, target, activate: true, token);
        return (outcome, clipboard, target, problems);
    }

    private static async Task SessionAsync()
    {
        var (outcome, clipboard, _, problems) = await PasteAsync();
        Check(outcome is { Status: "restored", Delivery: "delivered" } && clipboard.Settled.SequenceEqual([Settlement.Restore]) && problems.Count == 0,
            "a requested paste restores the previous clipboard");
        (outcome, _, _, _) = await PasteAsync(requests: false);
        Check(outcome is { Status: "restored", Delivery: "not_requested" }, "a request before the keystroke does not count as delivery");
        (outcome, _, _, _) = await PasteAsync(SettleResult.Superseded);
        Check(outcome!.Status == "superseded", "a newer copy is never overwritten");
        (outcome, _, _, problems) = await PasteAsync(SettleResult.Failed);
        Check(outcome!.Status == "restore_failed" && problems.SequenceEqual([PasteProblem.RestoreFailed]), "a failed restore is reported, not aborted");
        (outcome, clipboard, _, _) = await PasteAsync(unrestorable: "file promise");
        Check(clipboard.Settled.SequenceEqual([Settlement.Keep]), "an accepted unrestorable paste keeps the clip");
        (outcome, clipboard, _, _) = await PasteAsync(unrestorable: "file promise", concealed: true);
        Check(clipboard.Concealed && clipboard.Settled.SequenceEqual([Settlement.Clear]), "a concealed clip is never left behind");
        (outcome, _, _, problems) = await PasteAsync(released: false);
        Check(outcome!.Status == "restored" && problems.SequenceEqual([PasteProblem.KeysStuck]), "stuck keys are reported and the paste completes");

        foreach (var refusal in new[] { PasteRefusal.TargetChanged, PasteRefusal.InputBlocked })
        {
            var refused = new PasteRefusedException(refusal, "refused");
            var clipboardRefused = new Clipboard(SettleResult.Done);
            var target = new Target(clipboardRefused) { Refuse = refused };
            var prior = new ClipboardSnapshot(new([]), null);
            await Reject<PasteRefusedException>(() => new PasteSession(clipboardRefused, Quick, _ => { })
                .RunAsync(prior, Payload, false, target, true, default));
            Check(!target.Sent && clipboardRefused.Settled.SequenceEqual([Settlement.Restore]), $"{refusal}: nothing typed, clipboard put back");
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledClipboard = new Clipboard(SettleResult.Done);
        var cancelledTarget = new Target(cancelledClipboard);
        await Reject<OperationCanceledException>(() => new PasteSession(cancelledClipboard, Quick, _ => { })
            .RunAsync(new(new([]), null), Payload, false, cancelledTarget, true, cancelled.Token));
        Check(!cancelledTarget.Sent && cancelledClipboard.Settled.SequenceEqual([Settlement.Restore]), "a cancelled paste puts the clipboard back");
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
        public long ForegroundGeneration { get; set; }
        internal string? Foreground { get; init; } = "notepad.exe#1234";
        internal Exception? Failure { get; init; }
        internal (string Target, string Text)? Pasted { get; private set; }
        public string? ForegroundTarget() => Foreground;
        public string Shortcut => "Alt+Win+V";
        public bool CapturePaused => true;

        public Task<PasteOutcome> PasteAsync(string target, string text, long generation, DateTimeOffset deadline, CancellationToken token)
        {
            Pasted = (target, text);
            return Failure != null ? Task.FromException<PasteOutcome>(Failure) : Task.FromResult(new PasteOutcome("restored", true));
        }
    }

    private const string Secret = "hunter2-correct-horse";
    private static readonly string Inject = JsonSerializer.Serialize(new { ok = true, inject = true, text = Secret, target = "notepad.exe#1234", concealed = false });

    private static async Task<(JsonElement Reply, string Raw, int Changed, int CoreCalls)> AskAsync(string request, string coreReply, Desktop desktop,
        CancellationToken token = default)
    {
        int changed = 0, calls = 0;
        string raw = await AgentBroker.RespondAsync(request, _ =>
        {
            calls++;
            return Task.FromResult(coreReply);
        }, desktop, () => changed++, TimeProvider.System, token);
        return (JsonSerializer.Deserialize<JsonElement>(raw), raw, changed, calls);
    }

    private static string Request(string op) => JsonSerializer.Serialize(new { op, agent = "review", requestId = Guid.NewGuid(), deadline = DateTimeOffset.UtcNow.AddSeconds(15).ToUnixTimeMilliseconds() });

    private static void Private(string raw, string description)
    {
        var reply = JsonSerializer.Deserialize<JsonElement>(raw);
        Check(!reply.TryGetProperty("inject", out _) && !reply.TryGetProperty("text", out _) && !reply.TryGetProperty("target", out _) &&
            !raw.Contains(Secret, StringComparison.Ordinal), description + ": the reply never carries the injection envelope");
    }

    private static async Task AgentAsync()
    {
        var (reply, _, _, calls) = await AskAsync(Request("target"), "unused", new Desktop());
        Check(reply.Flag("ok") && reply.Text("target") == "notepad.exe#1234" && calls == 0, "target is answered by the shell");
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
        Check(reply.Text("code") == CoreCode.NotFound, "no foreground window");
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

        foreach (var op in new[] { "slot.put", "slot.delete" })
        {
            (_, _, changed, _) = await AskAsync(Request(op), """{"ok":true}""", new Desktop());
            Check(changed == 1, "slot changes refresh Activity");
        }
        var desktop = new Desktop();
        var moved = await AgentBroker.RespondAsync(Request("paste-once"), _ =>
        {
            desktop.ForegroundGeneration += 2;
            return Task.FromResult(Inject);
        }, desktop, () => { }, TimeProvider.System, default);
        Check(desktop.Pasted == null && JsonSerializer.Deserialize<JsonElement>(moved).Text("code") == "target_mismatch",
            "leaving and returning during core approval invalidates the request");
        (reply, raw, changed, _) = await AskAsync(Request("paste-once"), Inject, desktop);
        Check(reply.Flag("ok") && reply.Text("status") == "restored" && reply.Text("delivery") == "delivered" && changed == 1,
            "a paste reports its status and delivery");
        Check(desktop.Pasted == ("notepad.exe#1234", Secret), "the desktop receives only target and text");
        Private(raw, "paste");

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
        Check(reply.Text("status") == "aborted" && reply.Text("code") == CoreCode.Expired, "a deadline that passes is expired");
        Private(raw, "expiry");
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
        var connection = AgentConnection.RespondAsync(disconnected.Task, async token =>
        {
            began.SetResult();
            try { return await blocked.Task.WaitAsync(token); }
            finally { if (token.IsCancellationRequested) closed.SetResult(); }
        }, default);
        await began.Task;
        disconnected.SetResult(0);
        await Reject<EndOfStreamException>(() => connection);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var stalled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var shutdown = new CancellationTokenSource();
        var waiting = AgentConnection.RespondAsync(new TaskCompletionSource<int>().Task, _ => stalled.Task, shutdown.Token);
        shutdown.Cancel();
        await Reject<OperationCanceledException>(() => waiting);
        stalled.SetResult("late");
        await Reject<OperationCanceledException>(() => AskAsync(Request("paste-once"), Inject,
            new Desktop { Failure = new OperationCanceledException() }, shutdown.Token));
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
        var bitmap = Content.WrapBitmap(dib);
        Check(BitConverter.ToInt32(bitmap, 10) == 14 + 124, "the worker accepts its own CF_DIBV5");
        Throws<ArgumentException>(() => Dib.V5(2, 2, pixels[..12]), "a short pixel buffer is rejected");
    }
}
