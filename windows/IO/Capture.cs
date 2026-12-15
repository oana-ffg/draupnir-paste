using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Draupnir;

// Saves new copies made in other apps to the history (SHELLS §2). Copies made in Draupnir's own
// windows and copies from excluded apps are skipped quietly; every other skipped copy is counted
// in the problems list with its reason.
internal sealed class Capture : IDisposable
{
    internal const string SkippedProblem = "capture-skipped", FullscreenProblem = "fullscreen-check";
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);
    private readonly ClipboardHost clipboard;
    private readonly Action<Exception> failed;
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<uint> changes = Channel.CreateBounded<uint>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<(Content Image, string Source)> images =
        Channel.CreateBounded<(Content, string)>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });
    private readonly Task reading, recognizing;
    private uint lastRead;

    private sealed record Copy(ClipboardRead Read, string Source);

    internal Capture(ClipboardHost clipboard, Action<Exception> failed)
    {
        this.clipboard = clipboard;
        this.failed = failed;
        clipboard.Changed += Changed;
        reading = Task.Run(ReadLoop);
        recognizing = Task.Run(RecognizeLoop);
    }

    // Clipboard thread: only note the change; reading happens on the capture loop. Draupnir's own
    // pastes, restores and copies are skipped here, so the clipboard is not even opened while a
    // target app may be about to read it.
    private void Changed()
    {
        if (App.Preferences.Paused || WindowTarget.ProcessOf(NativeClipboard.Owner) == Environment.ProcessId) return;
        changes.Writer.TryWrite(NativeClipboard.Sequence);
    }

    private async Task ReadLoop()
    {
        try
        {
            await foreach (var sequence in changes.Reader.ReadAllAsync(stop.Token))
            {
                try
                {
                    var preferences = App.Preferences;
                    if (preferences.Paused || sequence == lastRead || (preferences.PauseFullscreen && Fullscreen())) continue;
                    var copy = await clipboard.LockedAsync(() => Read(sequence, preferences), ReadBudget, stop.Token);
                    if (copy == null) continue;
                    lastRead = sequence;
                    if (copy.Read.Skipped is { } reason) Skipped($"A copy from {copy.Source} was not saved: {reason}.");
                    else if (copy.Read.Clip is not { } clip) continue;
                    else if (clip.Kind is "png" or "webp" or "dib")
                    {
                        if (!images.Writer.TryWrite((clip, copy.Source)))
                            Skipped($"An image from {copy.Source} was not saved because the previous image was still being read.");
                    }
                    else await StoreAsync(clip, copy.Source, null);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (ClipboardBusyException) { Skipped("A copy was not saved because another app kept the clipboard open."); }
                catch (Exception ex) { Skipped("A copy was not saved. " + ex.Message); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    // Clipboard thread, clipboard open. Null: nothing to do (a newer change follows, or the copy
    // came from Draupnir itself or from an excluded app).
    private static Copy? Read(uint sequence, Preferences preferences)
    {
        if (NativeClipboard.Sequence != sequence) return null;
        nint owner = NativeClipboard.Owner;
        // Some apps copy without an owner window (OpenClipboard(NULL)); their copies are still saved.
        uint process = owner == 0 ? 0 : WindowTarget.ProcessOf(owner);
        if (process == Environment.ProcessId) return null;
        string source = (process == 0 ? null : WindowTarget.ProcessName(process)) ?? "Unknown";
        if (preferences.Denylist.Any(entry => entry.Equals(source, StringComparison.OrdinalIgnoreCase) ||
            entry.Equals(Path.GetFileNameWithoutExtension(source), StringComparison.OrdinalIgnoreCase))) return null;
        return new(NativeClipboard.Capture(), source);
    }

    // Only a full-screen state Windows itself reports counts. If Windows cannot say, copies are saved.
    private bool Fullscreen()
    {
        try
        {
            bool fullscreen = WindowTarget.FullscreenAppRunning();
            App.Problems.Clear(FullscreenProblem);
            return fullscreen;
        }
        catch (COMException ex)
        {
            App.Problems.Report(FullscreenProblem, CoreCode.Error,
                "Windows did not report whether a full-screen app is running, so copies are saved even in full-screen apps. " + ex.Message);
            return false;
        }
    }

    private async Task RecognizeLoop()
    {
        try
        {
            await foreach (var (clip, source) in images.Reader.ReadAllAsync(stop.Token))
            {
                try
                {
                    var (image, text) = await OcrWorker.ScanAsync(clip, failed, stop.Token);
                    await StoreAsync(image, source, text);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex) { Skipped($"An image from {source} was not saved. Check OCR support and image limits. " + ex.Message); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task StoreAsync(Content clip, string source, string? ocr)
    {
        if (stop.IsCancellationRequested) return;
        var reply = await Core.CallAsync(new { op = "capture", kind = clip.Kind, text = clip.Text, data = clip.Data, source, ocr });
        switch (reply.Text("class"))
        {
            case "private": App.Notice("Kept on this computer only, masked, as a possible secret."); break;
            case "secret": App.Notice("Moved to the Sensitive Vault."); break;
        }
        App.Refresh();
    }

    private static void Skipped(string message) =>
        App.Problems.Tally(SkippedProblem, CoreCode.Error, count => count == 1 ? message : $"{count} copies were not saved. The last: {message}");

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        clipboard.Changed -= Changed;
        stop.Cancel();
        if (!Task.WhenAll(reading, recognizing).Wait(TimeSpan.FromSeconds(3)))
            failed(new TimeoutException("Saving a copy did not stop in time."));
    }
}
