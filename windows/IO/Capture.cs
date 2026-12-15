using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal sealed class Capture : IDisposable
{
    private const string FullscreenProblem = "fullscreen-check";
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);
    private readonly ClipboardHost clipboard;
    private readonly CancellationTokenSource stopInspection = new();
    private readonly ByteBudget imageBytes = new(ImagePolicy.InputLimit);
    private readonly PendingImages pending = new(ProfileStore.DefaultRoot, new UserDataProtector());
    private readonly CaptureQueue queue;
    private readonly Task recovery;
    private uint? lastRead;

    internal Capture(ClipboardHost clipboard)
    {
        this.clipboard = clipboard;
        queue = new CaptureQueue(ReadAsync, copy => StoreAsync(copy), ImageAsync, imageBytes, Missed, Skipped);
        // No new file can be staged until the startup scan is done.
        recovery = Task.Run(() => pending.RecoverAsync(StoreImageAsync, RecoveryFailed, queue.Cutoff));
        clipboard.Changed += Changed;
    }

    private void Changed()
    {
        if (App.Preferences.Paused || WindowTarget.ProcessOf(NativeClipboard.Owner) == Environment.ProcessId) return;
        queue.Signal(NativeClipboard.Sequence);
    }

    private Task<CaptureCopy?> ReadAsync(uint sequence) =>
        clipboard.LockedAsync(() => Read(sequence), ReadBudget, queue.Cutoff);

    // Clipboard thread, clipboard open. Check the current policy after competing for the open.
    // Unknown owners (including OpenClipboard(NULL)) can only be filtered by markers or "Unknown".
    private CaptureCopy? Read(uint sequence)
    {
        var preferences = App.Preferences;
        if (lastRead == sequence || CapturePolicy.Paused(preferences, Fullscreen)) return null;
        if (NativeClipboard.Sequence != sequence)
        {
            Missed("Another copy replaced the clipboard before it could be read.");
            return null;
        }
        uint process = WindowTarget.ProcessOf(NativeClipboard.Owner);
        if (process == Environment.ProcessId) return null;
        string source = SourceName(process);
        if (CapturePolicy.Excluded(source, preferences)) return null;
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var result = NativeClipboard.Capture(imageBytes);
        // GetClipboardData can render a delayed format and advance the sequence while open.
        lastRead = NativeClipboard.Sequence;
        for (int i = 0; i < result.Failures; i++) FormatFailed();
        if (result.Skipped is { } reason) Skipped($"A copy had {reason}.");
        return result.Clip is { } clip ? new(clip, source, created, result.Alternate) : null;
    }

    private static string SourceName(uint process) => (process == 0 ? null : WindowTarget.ProcessName(process)) ?? "Unknown";

    internal static bool OwnerExcluded() =>
        CapturePolicy.Excluded(SourceName(WindowTarget.ProcessOf(NativeClipboard.Owner)), App.Preferences);

    private static bool Fullscreen()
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

    private async Task ImageAsync(CaptureCopy copy)
    {
        await recovery.WaitAsync(queue.Cutoff);
        await pending.ProcessAsync(copy, input => ImageWorker.NormalizeAsync(input, DesktopIO.WorkerFailed, queue.Cutoff),
            still => ImageWorker.InspectAsync(still, DesktopIO.WorkerFailed, stopInspection.Token), StoreImageAsync,
            ex => App.Problems.Tally("capture-image", CoreCode.Error, count =>
                $"Image processing failed {count} time(s). The last failure was {ex.GetType().Name}. Unchecked images are saved privately when possible."),
            stopInspection.Token, queue.Cutoff);
    }

    private Task StoreImageAsync(ImageSave save) => StoreAsync(save.Copy, save.ImportId, save.Details);

    private async Task StoreAsync(CaptureCopy copy, string? importId = null, ImageDetails? details = null)
    {
        var clip = copy.Clip;
        bool uncheckedImage = copy.Image && details == null;
        var reply = await Core.CallAsync(new
        {
            op = "capture", kind = clip.Kind, text = clip.Text, data = clip.Data, source = copy.Source, created = copy.Created,
            ocr = details?.Ocr, thumb = details?.Thumb, @private = uncheckedImage, importId
        }, queue.Cutoff);
        if (reply.Flag("duplicate") && reply.Text("id").Length == 0) return;
        string verdict = reply.Text("class");
        if (verdict == "private" && uncheckedImage)
            App.Notice("An image was kept on this computer only, masked, because its text could not be checked.");
        else if (CardText.ClassNotice(verdict) is { } notice) App.Notice(notice);
        App.Refresh();
    }

    private static void RecoveryFailed(Exception ex) =>
        App.Problems.Tally("capture-recovery", CoreCode.Error, count =>
            $"{count} pending image(s) could not be recovered ({ex.GetType().Name}). Damaged files are set aside. Other encrypted files will be retried.");

    private static void FormatFailed() =>
        App.Problems.Tally("capture-format", CoreCode.Error, count =>
            $"{count} clipboard format(s) could not be read. Other available formats were tried.");

    private static void Missed(string reason) =>
        App.Problems.Tally("capture-missed", CoreCode.Error, count =>
            $"{count} clipboard change(s) could not be checked. {reason}");

    private static void Skipped(string reason) =>
        App.Problems.Tally("capture-skipped", CoreCode.Error, count => count == 1 ? $"A copy could not be saved. {reason}" : $"{count} copies could not be saved. {reason}");

    public void Dispose()
    {
        if (stopInspection.IsCancellationRequested) return;
        clipboard.Changed -= Changed;
        var background = Task.WhenAll(stopInspection.CancelAsync(), recovery);
        if (!queue.CompleteAsync(background: background).GetAwaiter().GetResult())
            App.Problems.Report("capture-shutdown", CoreCode.Error,
                "Capture was still running at shutdown. Copies in memory may have been lost. Staged images will be retried.",
                App.Problems.Dismiss("capture-shutdown"));
    }
}
