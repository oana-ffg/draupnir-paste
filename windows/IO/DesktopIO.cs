using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Draupnir;

// The desktop side of the shell: capture, paste, copy and the local agent endpoint. Paste and copy
// run one at a time, off the UI thread.
internal sealed class DesktopIO : IAgentDesktop, IDisposable
{
    private const string ClipboardProblem = "clipboard", RestoreProblem = "clipboard-restore", KeysProblem = "stuck-keys",
        ShutdownProblem = "paste-shutdown", WorkerProblem = "image-worker";
    private readonly ClipboardHost clipboard;
    private readonly Capture capture;
    private readonly AgentPipe agents;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource stop = new();
    private readonly Func<string?> shortcut;
    private readonly ForegroundTracker? foreground;

    // Throws Win32Exception when Windows refuses the clipboard window or listener. shortcut names
    // the registered shelf hotkey for agents' config.
    internal DesktopIO(Func<string?> shortcut, ForegroundTracker? foreground)
    {
        this.shortcut = shortcut;
        this.foreground = foreground;
        string pipe = AgentPipe.UserPipe();
        clipboard = new ClipboardHost(Failed);
        capture = new Capture(clipboard, Failed);
        agents = new AgentPipe(pipe, (request, token) => AgentBroker.RespondAsync(request, Core.AgentAsync, this, App.Refresh, TimeProvider.System, token), App.Problems);
    }

    private static void Failed(Exception ex) =>
        App.Problems.Tally(ClipboardProblem, CoreCode.Error, count => count == 1
            ? "Clipboard access failed. " + ex.Message
            : $"Clipboard access failed {count} times. The last: {ex.Message}");

    // An image worker that could not be killed may keep running.
    internal static void WorkerFailed(Exception ex) =>
        App.Problems.Report(WorkerProblem, CoreCode.Error, "An image worker could not be stopped. " + ex.Message, App.Problems.Dismiss(WorkerProblem));

    private static void Report(PasteProblem problem)
    {
        if (problem == PasteProblem.RestoreFailed)
            App.Problems.Report(RestoreProblem, CoreCode.Error,
                "Draupnir could not put your previous clipboard back after a paste. Check the clipboard before you paste again.",
                App.Problems.Dismiss(RestoreProblem));
        else
            App.Problems.Report(KeysProblem, CoreCode.Error,
                "Windows did not release Ctrl or V after a paste. If a key seems stuck, press and release Ctrl and V.",
                App.Problems.Dismiss(KeysProblem));
    }

    private static Task OnInterface(Action action) => Application.Current.Dispatcher.InvokeAsync(action).Task;

    // The clipboard formats of a clip; images are converted to PNG and CF_DIBV5 in the worker.
    private async Task<ClipboardData> PayloadAsync(Content clip) =>
        NativeClipboard.Formats(clip, clip.Kind is "png" or "webp" or "jpeg" ? await ImageWorker.ConvertAsync(clip, WorkerFailed, stop.Token) : null);

    // A paste from the shelf. It never refuses: when the target cannot take a paste, the clip is
    // copied instead and the person is told to press Ctrl+V. Only an unrestorable clipboard is
    // refused (PasteRefusal.Unrestorable) unless acceptUnrestorable, so the shelf can ask inline.
    internal Task PasteAsync(WindowTarget? target, Content content, bool concealed, bool acceptUnrestorable, Action dismiss) => Task.Run(async () =>
    {
        var payload = await PayloadAsync(content);
        try
        {
            await gate.WaitAsync(stop.Token);
            ClipboardSnapshot? prior = null;
            try
            {
                if (target == null) throw new PasteRefusedException(PasteRefusal.NoTarget, "There is no window to paste into.");
                prior = await SnapshotAsync(stop.Token);
                if (prior.Unrestorable != null && !acceptUnrestorable) throw new PasteRefusedException(PasteRefusal.Unrestorable, prior.Unrestorable);
                await OnInterface(dismiss);
                var outcome = await new PasteSession(clipboard, PasteTimings.Default, Report)
                    .RunAsync(prior, payload, concealed, target, activate: true, stop.Token);
                if (!outcome.Delivered) App.Notice("The window did not take the paste in time. If nothing appeared, use Copy on the shelf.");
            }
            catch (PasteRefusedException ex) when (ex.Reason != PasteRefusal.Unrestorable)
            {
                await OnInterface(dismiss);
                await clipboard.CopyAsync(payload, concealed, stop.Token);
                string ready = ex.Reason == PasteRefusal.Elevated ? "Ready to paste: press Ctrl+V." : $"{ex.Message} Ready to paste: press Ctrl+V.";
                App.Notice(concealed ? ready + " It clears from the clipboard in 60 seconds." : ready);
            }
            finally
            {
                gate.Release();
                prior?.Data.Wipe();
            }
        }
        finally { payload.Wipe(); }
    });

    private async Task<ClipboardSnapshot> SnapshotAsync(CancellationToken token)
    {
        try { return await clipboard.SnapshotAsync(TimeSpan.FromSeconds(1), token); }
        catch (ClipboardBusyException ex) { throw new PasteRefusedException(PasteRefusal.ClipboardBusy, ex.Message); }
    }

    // An explicit Copy: a real copy that other clipboard tools see.
    internal Task CopyAsync(Content content) => CopyAsync(content, false);

    // A Copy of Vault, Private or other secret content: kept out of clipboard history and cleared
    // after 60 seconds if it is still on the clipboard.
    internal Task CopyConcealedAsync(Content content) => CopyAsync(content, true);

    private Task CopyAsync(Content content, bool concealed) => Task.Run(async () =>
    {
        var payload = await PayloadAsync(content);
        try
        {
            await gate.WaitAsync(stop.Token);
            try { await clipboard.CopyAsync(payload, concealed, stop.Token); }
            finally { gate.Release(); }
        }
        finally { payload.Wipe(); }
    });

    public long ForegroundGeneration => foreground?.Generation ?? 0;
    public string? ForegroundTarget() => WindowTarget.Foreground()?.Id;

    public string Shortcut => shortcut() ?? "";

    public bool CapturePaused => App.Preferences.Paused;

    // An agent paste-once. Unlike a shelf paste it refuses with a reason, and it never activates a
    // window: the target must already be in front.
    public async Task<PasteOutcome> PasteAsync(string target, string text, long generation, DateTimeOffset deadline, CancellationToken token)
    {
        var left = deadline - DateTimeOffset.UtcNow;
        if (left <= TimeSpan.Zero) throw new PasteRefusedException(PasteRefusal.Expired, "The request deadline passed before the paste.");
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(token);
        expiry.CancelAfter(left);
        var window = WindowTarget.Foreground();
        if (window == null || window.Id != target || foreground == null || generation != foreground.Generation)
            throw new PasteRefusedException(PasteRefusal.TargetChanged, "The target window is no longer in front.");
        var payload = NativeClipboard.Formats(new Content("text", text), null);
        try
        {
            await gate.WaitAsync(expiry.Token);
            ClipboardSnapshot? prior = null;
            try
            {
                prior = await SnapshotAsync(expiry.Token);
                if (prior.Unrestorable != null) throw new PasteRefusedException(PasteRefusal.Unrestorable, prior.Unrestorable);
                var timings = PasteTimings.Default.Within(deadline - DateTimeOffset.UtcNow);
                return await new PasteSession(clipboard, timings, Report).RunAsync(prior, payload, true, window.Pinned(() => generation == foreground.Generation), activate: false, expiry.Token);
            }
            finally
            {
                gate.Release();
                prior?.Data.Wipe();
            }
        }
        finally { payload.Wipe(); }
    }

    // Stop listening, let a running paste finish, then clear a concealed copy and close the window.
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        agents.Dispose();
        capture.Dispose();
        // A paste in progress restores the clipboard within about 7 seconds.
        if (!gate.Wait(TimeSpan.FromSeconds(7)))
            App.Problems.Report(ShutdownProblem, CoreCode.Error, "A paste was still running while Draupnir stopped. Check the clipboard.",
                App.Problems.Dismiss(ShutdownProblem));
        clipboard.Dispose();
    }
}
