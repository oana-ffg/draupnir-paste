using Microsoft.Win32;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Draupnir;

// The desktop side of the shell: capture, paste, copy and the local agent endpoint. Paste and copy
// run one at a time, off the UI thread (PasteFlow).
internal sealed class DesktopIO : IAgentDesktop, IDisposable
{
    private const string ClipboardProblem = "clipboard", KeysProblem = "stuck-keys", ShutdownProblem = "paste-shutdown",
        WorkerProblem = "image-worker";
    private readonly ClipboardHost clipboard;
    private readonly PasteFlow flow;
    private readonly Capture capture;
    private readonly AgentPipe agents;
    private readonly CancellationTokenSource stop = new();
    private readonly DesktopSessions sessions = new();
    private readonly Func<string?> shortcut;
    private readonly ForegroundTracker? foreground;

    // Throws Win32Exception when Windows refuses the clipboard window or listener. shortcut names
    // the registered shelf hotkey for agents' config; foreground, when Windows reports foreground
    // changes, lets an agent paste fail when its window lost the foreground at any point.
    internal DesktopIO(Func<string?> shortcut, ForegroundTracker? foreground)
    {
        this.shortcut = shortcut;
        this.foreground = foreground;
        string pipe = AgentPipe.UserPipe();
        clipboard = new ClipboardHost(new ClipboardWindow(Failed), App.Problems, TimeProvider.System, Failed, Capture.OwnerExcluded);
        flow = new PasteFlow(clipboard, TimeProvider.System, KeysStuck);
        capture = new Capture(clipboard);
        SystemEvents.SessionSwitch += SessionChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        agents = new AgentPipe(pipe, () => Session, (request, token) => AgentBroker.RespondAsync(request,
            Core.AgentAsync, this, App.Refresh, App.RefreshActivity, TimeProvider.System, token), App.Problems);
    }

    private void SessionChanged(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            Revoke();
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect)
            sessions.Change(leaving: false);
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Revoke();
        else if (e.Mode == PowerModes.Resume) sessions.Change(leaving: false);
    }

    private async void Revoke()
    {
        sessions.Change(leaving: true);
        try { await clipboard.RevokeAsync(); }
        catch (Exception ex) { Failed(ex); }
    }

    private static void Failed(Exception ex) =>
        App.Problems.Tally(ClipboardProblem, CoreCode.Error, count => count == 1
            ? "Clipboard access failed. " + ex.Message
            : $"Clipboard access failed {count} times. The last: {ex.Message}");

    // An image worker that could not be killed may keep running.
    internal static void WorkerFailed(Exception ex) =>
        App.Problems.Report(WorkerProblem, CoreCode.Error, "An image worker could not be stopped. " + ex.Message, App.Problems.Dismiss(WorkerProblem));

    private static void KeysStuck() =>
        App.Problems.Report(KeysProblem, CoreCode.Error,
            "Windows did not release Ctrl or V after a paste. If a key seems stuck, press and release Ctrl and V.",
            App.Problems.Dismiss(KeysProblem));

    private static async Task<ClipboardData> PayloadAsync(Content clip, CancellationToken token) =>
        NativeClipboard.Payload(clip, clip.Kind is "png" or "webp" or "jpeg" ? await ImageWorker.ConvertAsync(clip, WorkerFailed, token) : null);

    // Take this on the UI thread, before fetching or converting the clip.
    internal readonly record struct PasteIntent(uint Sequence, long Generation, CancellationToken Session);
    internal PasteIntent Intent() => new(clipboard.Sequence, foreground?.HumanGeneration ?? 0, sessions.Human);

    internal Task PasteAsync(WindowTarget? target, Content content, bool concealed, (uint Sequence, string Reason)? consent,
        PasteIntent intent, Action dismiss) => Task.Run(async () =>
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, intent.Session);
        var payload = await PayloadAsync(content, request.Token);
        var outcome = await flow.PasteAsync(target, payload, concealed, consent, intent.Sequence,
            () => Application.Current.Dispatcher.InvokeAsync(() =>
            {
                request.Token.ThrowIfCancellationRequested();
                if (intent.Generation != (foreground?.HumanGeneration ?? 0))
                    throw new PasteRefusedException(PasteRefusal.TargetChanged, "The foreground changed during paste preparation.");
                dismiss();
            }, System.Windows.Threading.DispatcherPriority.Normal, request.Token).Task, request.Token);
        if (outcome == null)
        {
            const string ready = "The window runs as administrator, so the clip was copied instead. Press Ctrl+V.";
            App.Notice(concealed ? ready + " It clears from the clipboard in 60 seconds." : ready);
        }
        else App.Notice("Paste requested. Check the destination.");
    });

    // Capture the session before scheduling preparation. A lock, caller cancellation or
    // shutdown invalidates the entire operation, including the final clipboard write.
    internal Task CopyAsync(Content content, CancellationToken token = default) =>
        CopyAsync(content, false, token, null);

    internal Task CopyConcealedAsync(Content content, CancellationToken token = default, DateTimeOffset? expires = null) =>
        CopyAsync(content, true, token, expires);

    private Task CopyAsync(Content content, bool concealed, CancellationToken token, DateTimeOffset? expires)
    {
        var current = sessions.Human;
        return Task.Run(async () =>
        {
            using var request = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, current, token);
            await flow.CopyAsync(ct => PayloadAsync(content, ct), concealed, request.Token, expires);
        }, token);
    }

    public Task AuditAsync(Guid id, string outcome, string? code) =>
        Core.CallAsync(new { op = "auditOutcome", auditId = id, outcome, code });

    public void AuditFailed(Exception error) =>
        App.Problems.Tally("paste-audit", error is CoreException core ? core.Code : CoreCode.Error,
            count => $"The outcome of {count} agent paste request(s) could not be recorded. Check the destination before retrying.");

    public uint ClipboardSequence => clipboard.Sequence;
    public CancellationToken Session => sessions.Agent;
    public long? ForegroundGeneration => foreground?.Generation;

    public string? ForegroundTarget() => WindowTarget.Foreground()?.Id;

    public string Shortcut => shortcut() ?? "";

    public bool CapturePaused => App.Preferences.Paused;

    // An agent paste-once (PasteFlow.AgentPasteAsync). It refuses with a reason and never
    // activates a window: the target must be in front from the request until the keystroke.
    public async Task<PasteOutcome> PasteAsync(string target, string text, long generation, uint sequence, DateTimeOffset deadline, CancellationToken token)
    {
        var left = deadline - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) throw new PasteRefusedException(PasteRefusal.Expired, "The request deadline passed before the paste.");
        var window = WindowTarget.Foreground();
        if (window == null || window.Id != target || foreground == null || generation != foreground.Generation)
            throw new PasteRefusedException(PasteRefusal.TargetChanged, "The target window is no longer in front.");
        var pinned = window.Pinned(() => foreground.Generation == generation);
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token, stop.Token);
        expiry.CancelAfter(left);
        return await flow.AgentPasteAsync(pinned, NativeClipboard.Payload(new Content("text", text), null), sequence, deadline, expiry.Token);
    }

    // Stop listening, let a running paste finish, then settle the clipboard and close its window.
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        agents.BeginShutdown();
        SystemEvents.SessionSwitch -= SessionChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
        clipboard.BeginShutdown();
        stop.Cancel();
        agents.Dispose();
        capture.Dispose();
        // A paste in progress restores the clipboard within about 7 seconds; one waiting on this
        // thread to hide the shelf stops at once.
        if (!flow.Drain(TimeSpan.FromSeconds(7)))
            App.Problems.Report(ShutdownProblem, CoreCode.Error, "A paste was still running while Draupnir stopped. Check the clipboard.",
                App.Problems.Dismiss(ShutdownProblem));
        clipboard.Dispose();
    }
}
