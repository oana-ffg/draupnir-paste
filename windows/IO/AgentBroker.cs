using System;
using System.Collections.Generic;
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
    // Paste into the foreground window, which must still be target. Throws PasteRefusedException,
    // or OperationCanceledException when the deadline passes first.
    Task<PasteOutcome> PasteAsync(string target, string text, bool concealed, DateTimeOffset deadline, CancellationToken token);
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
    // Operations that can change what the shelf shows; read-only ones never refresh it.
    private static readonly HashSet<string> Changing = ["stage", "archive.restore", "paste-once"];

    // token cancels only when Draupnir shuts down.
    internal static async Task<string> RespondAsync(string request, Func<string, Task<string>> core, IAgentDesktop desktop,
        Action changed, CancellationToken token)
    {
        string op;
        long deadline;
        try
        {
            using var input = JsonDocument.Parse(request);
            var root = input.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Failure(CoreCode.Invalid, "The request must be a JSON object.");
            op = root.Text("op");
            deadline = root.Number("deadline");
        }
        catch (JsonException) { return Failure(CoreCode.Invalid, "The request is not valid JSON."); }
        if (op == "target")
            return desktop.ForegroundTarget() is { } target
                ? JsonSerializer.Serialize(new { ok = true, target })
                : Failure(CoreCode.NotFound, "No window that can take a paste is in the foreground.");

        string reply = await core(request).WaitAsync(token);
        using var output = JsonDocument.Parse(reply);
        var result = output.RootElement;
        if (!result.TryGetProperty("inject", out var inject))
        {
            if (result.Flag("ok") && Changing.Contains(op)) changed();
            return op == "config" && result.Flag("ok") ? WithShellState(reply, desktop) : reply;
        }
        if (!result.Flag("ok") || inject.ValueKind != JsonValueKind.True)
            return Aborted(CoreCode.Refused, "The paste was refused.");
        try
        {
            var outcome = await desktop.PasteAsync(result.Text("target"), result.Text("text"), result.Flag("concealed"),
                DateTimeOffset.FromUnixTimeMilliseconds(deadline), token);
            changed();
            return JsonSerializer.Serialize(new { ok = true, status = outcome.Status, delivery = outcome.Delivery });
        }
        catch (PasteRefusedException ex) { return Aborted(ex.Code, ex.Message); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Aborted(CoreCode.Expired, "The request deadline passed before the paste.");
        }
    }

    private static string WithShellState(string reply, IAgentDesktop desktop)
    {
        var config = JsonNode.Parse(reply)!.AsObject();
        config["shortcut"] = desktop.Shortcut;
        config["capturePaused"] = desktop.CapturePaused;
        return config.ToJsonString();
    }

    internal static string Failure(string code, string error) => JsonSerializer.Serialize(new { ok = false, code, error });

    private static string Aborted(string code, string error) => JsonSerializer.Serialize(new { ok = false, status = "aborted", code, error });
}
