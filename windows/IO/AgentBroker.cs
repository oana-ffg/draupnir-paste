using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// The desktop side of agent requests: the foreground window and the guarded paste.
internal interface IAgentDesktop
{
    // "<executable>#<decimal HWND>" of the foreground window, or null when it cannot take a paste.
    string? ForegroundTarget();
    // Null when Windows refused the foreground hook.
    long? ForegroundGeneration { get; }
    uint ClipboardSequence { get; }
    CancellationToken Session { get; }
    Task AuditAsync(Guid id, string outcome, string? code);
    void AuditFailed(Exception error);
    // Paste text into the foreground window, which must still be target. Every agent paste is
    // offered as sensitive content. Throws PasteRefusedException, or OperationCanceledException
    // when the deadline passes or the agent hangs up first.
    Task<PasteOutcome> PasteAsync(string target, string text, long generation, uint sequence, DateTimeOffset deadline, CancellationToken token);
    // Added to `config` as on macOS: the shelf shortcut ("" when none is registered) and whether
    // capture is paused.
    string Shortcut { get; }
    bool CapturePaused { get; }
}

// Answers one agent request (docs/bridge.md, Desktop IPC). Every request except target goes to
// the agent entry point only. The core's injection envelope never leaves this process: the reply
// to the agent holds the paste status, never the text or the target.
internal static class AgentBroker
{
    // How far ahead a deadline may lie, as in the core.
    private static readonly TimeSpan MaxDeadline = TimeSpan.FromSeconds(60);

    // The managed gate can delay dispatch. Check the same session again on the
    // worker about to enter the native core, returning a refusal if it ended.
    internal delegate Task<string> AgentCall(string line, Func<string?> beforeDispatch);

    // token cancels when Draupnir shuts down or the agent hangs up.
    internal static async Task<string> RespondAsync(AgentRequest request, AgentCall core, IAgentDesktop desktop,
        Action changed, Action activity, TimeProvider clock, CancellationToken token)
    {
        // The session belongs to the accepted connection, even if the same HWND
        // is still in front. Compare tokens as well as checking cancellation because
        // the desktop exchanges the token source before cancelling its predecessor.
        var session = request.Session;
        bool Ended() => session.IsCancellationRequested || session != desktop.Session || token.IsCancellationRequested;

        string op;
        DateTimeOffset deadline;
        try
        {
            token.ThrowIfCancellationRequested();
            using var input = JsonDocument.Parse(request.Line, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = input.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Failure(CoreCode.Invalid, "The request must be a JSON object.");
            if (Envelope(root, clock.GetUtcNow()) is { } problem) return Failure(CoreCode.Invalid, problem);
            op = root.Text("op");
            long milliseconds = root.Number("deadline");
            if (milliseconds <= clock.GetUtcNow().ToUnixTimeMilliseconds()) return Failure(CoreCode.Expired, "The request deadline passed.");
            deadline = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (JsonException) { return Failure(CoreCode.Invalid, "The request is not valid JSON."); }
        if (Ended()) return SessionEnded();
        if (op == "target")
        {
            if (desktop.ForegroundGeneration == null)
                return Failure(PasteCode.TargetMismatch, "Foreground tracking is unavailable. Restart Draupnir before targeting a window.");
            var target = desktop.ForegroundTarget();
            if (Ended()) return SessionEnded();
            if (deadline <= clock.GetUtcNow()) return Failure(CoreCode.Expired, "The request deadline passed.");
            return target != null
                ? JsonSerializer.Serialize(new { ok = true, target })
                : Failure(PasteCode.TargetMismatch, "No window that can take a paste is in the foreground.");
        }

        var generation = desktop.ForegroundGeneration;
        uint sequence = op == "paste-once" ? desktop.ClipboardSequence : 0;
        // The core checks the deadline again when it gets the store lock. Never start a
        // desktop action from a late reply, even if the core completed successfully.
        var left = deadline - clock.GetUtcNow();
        if (left <= TimeSpan.Zero) return Failure(CoreCode.Expired, "The request deadline passed.");
        string reply;
        // An approval carries the only audit token. Even after disconnect, consume its reply
        // and record a refusal. AgentConnection bounds the pipe wait independently.
        try
        {
            if (Ended()) return SessionEnded();
            var pending = core(request.Line, () => Ended() ? SessionEnded() : null);
            reply = op == "paste-once" ? await pending : await pending.WaitAsync(left, clock, token);
        }
        // The core may still run the request after this reply, so its outcome is unknown, not refused.
        catch (TimeoutException) { return Failure(CoreCode.Error, "The request timed out and may still run. Check Activity before retrying."); }
        using var output = JsonDocument.Parse(reply);
        var result = output.RootElement;
        if (!result.TryGetProperty("inject", out var inject))
        {
            if (result.TryGetProperty("auditId", out _) || (op == "paste-once" && result.Flag("ok")))
                return Failure(CoreCode.Error, "Invalid paste approval.");
            if (result.Flag("ok"))
            {
                if (op is "stage" or "archive.restore") changed();
                else if (op is "slot.put" or "slot.delete") activity();
            }
            return op == "config" && result.Flag("ok") ? WithShellState(reply, desktop) : reply;
        }
        if (op != "paste-once" || !result.Flag("ok") || inject.ValueKind != JsonValueKind.True)
            return Aborted(CoreCode.Refused, "The paste was refused.", cleanupFailed: false);
        if (!Guid.TryParseExact(result.Text("auditId"), "D", out Guid auditId))
            return Aborted(CoreCode.Error, "Missing paste approval.", false);
        string delivery = "refused";
        string? code = CoreCode.Error;
        try
        {
            token.ThrowIfCancellationRequested();
            if (Ended()) throw new PasteRefusedException(PasteRefusal.Cancelled, "The session ended during approval.");
            if (deadline <= clock.GetUtcNow())
                throw new PasteRefusedException(PasteRefusal.Expired, "The request expired during approval.");
            if (generation == null || generation != desktop.ForegroundGeneration)
                throw new PasteRefusedException(PasteRefusal.TargetChanged, "The foreground changed during approval.");
            using var requestLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, session);
            requestLifetime.Token.ThrowIfCancellationRequested();
            var outcome = await desktop.PasteAsync(result.Text("target"), result.Text("text"), generation.Value, sequence, deadline, requestLifetime.Token);
            delivery = outcome.Delivery;
            code = null;
            return JsonSerializer.Serialize(new { ok = true, status = outcome.Status, delivery });
        }
        catch (PasteRefusedException ex)
        {
            code = ex.Code;
            if (ex.Reason == PasteRefusal.Cancelled) token.ThrowIfCancellationRequested();
            return Aborted(code, ex.AgentMessage, ex.CleanupFailed);
        }
        catch (OperationCanceledException)
        {
            bool expired = !token.IsCancellationRequested && !session.IsCancellationRequested && deadline <= clock.GetUtcNow();
            code = expired ? CoreCode.Expired : CoreCode.Refused;
            if (token.IsCancellationRequested) throw;
            return Aborted(code, expired ? "The request deadline passed before the paste." : "The paste was cancelled.", false);
        }
        finally
        {
            try { await desktop.AuditAsync(auditId, delivery, code); }
            catch (Exception ex) { desktop.AuditFailed(ex); }
            activity();
        }
    }

    // Why the common fields of a request are malformed, or null. They are checked before anything
    // is dispatched; the core checks them again.
    private static string? Envelope(JsonElement root, DateTimeOffset now)
    {
        if (root.Text("op").Length == 0) return "The request has no op.";
        string agent = root.Text("agent");
        if (agent.Length is < 1 or > 64 || !agent.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            return "agent must be 1–64 letters, digits, '.', '_' or '-'.";
        if (!Guid.TryParseExact(root.Text("requestId"), "D", out _)) return "requestId must be a UUID.";
        if (!root.TryGetProperty("deadline", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long deadline))
            return "deadline must be Unix milliseconds.";
        if (deadline > (now + MaxDeadline).ToUnixTimeMilliseconds()) return "The deadline is too far ahead.";
        return null;
    }

    private static string WithShellState(string reply, IAgentDesktop desktop)
    {
        var config = JsonNode.Parse(reply)!.AsObject();
        config["shortcut"] = desktop.Shortcut;
        config["capturePaused"] = desktop.CapturePaused;
        return config.ToJsonString();
    }

    internal static string Failure(string code, string error) => JsonSerializer.Serialize(new { ok = false, code, error });

    internal static string SessionEnded() => Aborted(CoreCode.Refused, "The session ended before the request could run.", false);

    // cleanupFailed: something had been written and the previous clipboard could not be put back.
    private static string Aborted(string code, string error, bool cleanupFailed) => cleanupFailed
        ? JsonSerializer.Serialize(new { ok = false, status = "aborted", code, error, clipboard = "restore_failed" })
        : JsonSerializer.Serialize(new { ok = false, status = "aborted", code, error });
}
