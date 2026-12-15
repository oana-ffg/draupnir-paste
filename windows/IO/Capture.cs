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
// in the problems list with its reason. Text is saved at once. Images wait in a queue limited by
// their total size, and are stored with their preview and OCR text, or as private clips when the
// text cannot be read, so an image is never lost to OCR.
internal sealed class Capture : IDisposable
{
    internal const string SkippedProblem = "capture-skipped", FullscreenProblem = "fullscreen-check", OcrProblem = "ocr";
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);
    private readonly ClipboardHost clipboard;
    private readonly Action<Exception> failed;
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<uint> changes = Channel.CreateBounded<uint>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<Copy> images = Channel.CreateUnbounded<Copy>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly ByteBudget queued = new(128 * 1024 * 1024);
    private readonly Task reading, recognizing;
    private uint lastRead;

    // Created is when the copy was read, in Unix seconds, so a slow image keeps its place.
    private sealed record Copy(Content Clip, string Source, long Created);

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
                    var read = await clipboard.LockedAsync(() => Read(sequence, preferences), ReadBudget, stop.Token);
                    if (read == null) continue;
                    lastRead = sequence;
                    var (result, source) = read.Value;
                    if (result.Skipped is { } reason) Skipped($"A copy from {source} was not saved: {reason}.");
                    else if (result.Clip is not { } clip) continue;
                    else if (clip.Kind is "png" or "webp" or "jpeg" or "dib")
                    {
                        if (!queued.TryTake(clip.Data!.Length))
                            Skipped($"An image from {source} was not saved because the images copied before it are still being read.");
                        else if (!images.Writer.TryWrite(new(clip, source, DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
                            throw new InvalidOperationException("The image queue is closed.");
                    }
                    else await StoreAsync(new(clip, source, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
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
    private static (ClipboardRead Read, string Source)? Read(uint sequence, Preferences preferences)
    {
        if (NativeClipboard.Sequence != sequence) return null;
        nint owner = NativeClipboard.Owner;
        // Some apps copy without an owner window (OpenClipboard(NULL)); their copies are still saved.
        uint process = owner == 0 ? 0 : WindowTarget.ProcessOf(owner);
        if (process == Environment.ProcessId) return null;
        string source = SourceName(process);
        if (Excluded(source, preferences)) return null;
        return (NativeClipboard.Capture(), source);
    }

    private static string SourceName(uint process) => (process == 0 ? null : WindowTarget.ProcessName(process)) ?? "Unknown";

    internal static bool OwnerExcluded() => Excluded(SourceName(WindowTarget.ProcessOf(NativeClipboard.Owner)), App.Preferences);

    private static bool Excluded(string source, Preferences preferences) =>
        preferences.Denylist.Any(entry => entry.Equals(source, StringComparison.OrdinalIgnoreCase) ||
            entry.Equals(Path.GetFileNameWithoutExtension(source), StringComparison.OrdinalIgnoreCase));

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
            await foreach (var copy in images.Reader.ReadAllAsync(stop.Token))
            {
                try
                {
                    var image = await ImageWorker.CaptureAsync(copy.Clip, DesktopIO.WorkerFailed, stop.Token);
                    if (image.OcrFailure is { } failure)
                    {
                        App.Problems.Report(OcrProblem, CoreCode.Error,
                            $"Text in a copied image could not be read ({failure}). Such images are kept on this computer only, masked, until you choose Not a secret.",
                            App.Problems.Dismiss(OcrProblem));
                        await StoreAsync(copy with { Clip = image.Image }, image.Thumb, null,
                            "An image was kept on this computer only, masked, because its text could not be checked.");
                    }
                    else
                    {
                        App.Problems.Clear(OcrProblem);
                        await StoreAsync(copy with { Clip = image.Image }, image.Thumb, image.Ocr);
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex) { Skipped($"An image from {copy.Source} was not saved. " + ex.Message); }
                finally { queued.Return(copy.Clip.Data!.Length); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    // privately: why the clip must be stored as at least private, said to the person instead of
    // the usual notice.
    private async Task StoreAsync(Copy copy, byte[]? thumb = null, string? ocr = null, string? privately = null)
    {
        if (stop.IsCancellationRequested) return;
        var clip = copy.Clip;
        var reply = await Core.CallAsync(new
        {
            op = "capture", kind = clip.Kind, text = clip.Text, data = clip.Data, source = copy.Source, created = copy.Created, ocr, thumb,
            @private = privately != null
        });
        string verdict = reply.Text("class");
        if (verdict == "private" && privately != null) App.Notice(privately);
        else if (CardText.ClassNotice(verdict) is { } notice) App.Notice(notice);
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
