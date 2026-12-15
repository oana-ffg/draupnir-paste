using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Draupnir;

internal sealed record ClipboardRead(Content? Clip, string? Skipped, Content? Alternate = null, int Failures = 0);
internal sealed record CaptureCopy(Content Clip, string Source, long Created, Content? Alternate = null)
{
    internal bool Image => ImagePolicy.IsImage(Clip.Kind);
    internal long Bytes => 2L * Clip.Text.Length + (Clip.Data?.Length ?? 0) + (Alternate?.Data?.Length ?? 0);
}

internal static class CapturePolicy
{
    internal static bool Excluded(string source, Preferences preferences) =>
        preferences.Denylist.Any(entry => entry.Equals(source, StringComparison.OrdinalIgnoreCase) ||
            entry.Equals(Path.GetFileNameWithoutExtension(source), StringComparison.OrdinalIgnoreCase));

    internal static bool Paused(Preferences preferences, Func<bool> fullscreen) =>
        preferences.Paused || (preferences.PauseFullscreen && fullscreen());

    // Keep at most one alternate, charged to the same budget. A syntactically valid container
    // can still fail to decode after the clipboard has closed.
    internal static ClipboardRead Images((uint Format, string Kind)[] formats, Func<uint, bool> available,
        Func<uint, FormatRead> read, ByteBudget budget)
    {
        Content? first = null;
        int failures = 0;
        try
        {
            foreach (var (format, kind) in formats)
            {
                if (!available(format)) continue;
                var result = read(format);
                if (result.Data is not { Length: > 0 } bytes)
                {
                    if (first == null || result.Status != ReadStatus.TooLarge) failures++;
                    continue;
                }
                var item = new Content(kind, "", bytes);
                if (first != null) return new(first, null, item, failures);
                first = item;
            }
        }
        catch
        {
            if (first != null) budget.Return(first.Data!.Length);
            throw;
        }
        if (first != null) return new(first, null, Failures: failures);
        return new(null, failures == 0 ? "no supported format" : "no readable image within the size and queue limits", Failures: failures);
    }
}

// Notifications are hints about a single mutable clipboard. Only the newest one is useful.
// Once the bytes have been read, keep FIFO snapshots independently of the reader and drain
// both queues within one shutdown budget. A blocked image decoder must not hold up text saves.
internal sealed class CaptureQueue
{
    private readonly Channel<uint> changes;
    private readonly Channel<CaptureCopy> text = Channel.CreateBounded<CaptureCopy>(32);
    private readonly Channel<CaptureCopy> images = Channel.CreateBounded<CaptureCopy>(4);
    private readonly ByteBudget textBytes = new(64 * 1024 * 1024);
    private readonly ByteBudget imageBytes;
    private readonly Action<string> skipped;
    private readonly Task reading, saving;
    private readonly CancellationTokenSource cutoff = new();
    private uint? last;

    // Graceful shutdown stops inspection immediately, but still gives normalization,
    // staging, recovery and text saves a chance to finish before cancelling them all.
    internal CancellationToken Cutoff => cutoff.Token;

    internal CaptureQueue(Func<uint, Task<CaptureCopy?>> read, Func<CaptureCopy, Task> store, Func<CaptureCopy, Task> image,
        ByteBudget imageBytes, Action<string> missed, Action<string> skipped)
    {
        this.imageBytes = imageBytes;
        this.skipped = skipped;
        changes = Channel.CreateBounded<uint>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true
        }, _ => missed("A newer change arrived before the previous notification could be read."));
        reading = Task.Run(() => ReadAsync(read));
        saving = Task.WhenAll(Task.Run(() => SaveAsync(text.Reader, store, textBytes)),
            Task.Run(() => SaveAsync(images.Reader, image, imageBytes)));
    }

    // Only the clipboard thread calls Signal.
    internal void Signal(uint sequence)
    {
        if (last == sequence) return;
        if (changes.Writer.TryWrite(sequence)) last = sequence;
    }

    internal async Task<bool> CompleteAsync(TimeSpan? timeout = null, Task? background = null)
    {
        changes.Writer.TryComplete();
        var drain = ObserveAsync(Task.WhenAll(reading, saving, background ?? Task.CompletedTask));
        try
        {
            await drain.WaitAsync(timeout ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            // Neither a foreign renderer nor Process.Kill in a cancellation callback may
            // hold up the dispatcher. Late reads and queued snapshots return their claims.
            _ = ObserveAsync(cutoff.CancelAsync());
            text.Writer.TryComplete();
            images.Writer.TryComplete();
            return false;
        }
    }

    private async Task ObserveAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) when (Cutoff.IsCancellationRequested)
        {
            // The caller reports the unfinished work.
        }
        catch (Exception ex) { skipped($"Stopping capture failed ({ex.GetType().Name})."); }
    }

    private async Task ReadAsync(Func<uint, Task<CaptureCopy?>> read)
    {
        try
        {
            await foreach (uint sequence in changes.Reader.ReadAllAsync())
            {
                try
                {
                    if (Cutoff.IsCancellationRequested) break;
                    if (await read(sequence) is not { } copy) continue;
                    // Image bytes were claimed before the native copy. Text and rich attachments
                    // are limited per read, and share a separate backlog allowance.
                    if (!copy.Image && !textBytes.TryTake(copy.Bytes))
                        skipped("The text queue reached its byte limit.");
                    else if (!(copy.Image ? images : text).Writer.TryWrite(copy))
                    {
                        (copy.Image ? imageBytes : textBytes).Return(copy.Bytes);
                        if (!Cutoff.IsCancellationRequested) skipped("The clipboard history queue was full.");
                    }
                }
                catch (OperationCanceledException) when (Cutoff.IsCancellationRequested) { break; }
                catch (ClipboardBusyException) { skipped("Another app kept the clipboard open."); }
                catch (Exception ex) { skipped($"Reading the clipboard failed ({ex.GetType().Name})."); }
            }
        }
        finally
        {
            text.Writer.TryComplete();
            images.Writer.TryComplete();
        }
    }

    private async Task SaveAsync(ChannelReader<CaptureCopy> reader, Func<CaptureCopy, Task> save, ByteBudget budget)
    {
        await foreach (var copy in reader.ReadAllAsync())
        {
            try
            {
                if (!Cutoff.IsCancellationRequested) await save(copy);
            }
            catch (OperationCanceledException) when (Cutoff.IsCancellationRequested)
            {
                // The caller reports the unfinished drain.
            }
            catch (Exception ex) { skipped($"Saving a copy failed ({ex.GetType().Name})."); }
            finally { budget.Return(copy.Bytes); }
        }
    }
}
