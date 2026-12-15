using System;
using System.IO;
using System.Linq;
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
// both queues on exit. A blocked image decoder must not hold up text saves.
internal sealed class CaptureQueue
{
    private readonly Channel<uint> changes;
    private readonly Channel<CaptureCopy> text = Channel.CreateBounded<CaptureCopy>(32);
    private readonly Channel<CaptureCopy> images = Channel.CreateBounded<CaptureCopy>(4);
    private readonly ByteBudget textBytes = new(64 * 1024 * 1024);
    private readonly ByteBudget imageBytes;
    private readonly Action<string> skipped;
    private readonly Task reading, saving;
    private uint? last;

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

    internal async Task CompleteAsync(TimeSpan? readTimeout = null)
    {
        changes.Writer.TryComplete();
        try { await reading.WaitAsync(readTimeout ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // A foreign delayed renderer can block GetClipboardData indefinitely. Stop accepting
            // snapshots, but always drain the ones we own. A late read returns its reservation.
            text.Writer.TryComplete();
            images.Writer.TryComplete();
            skipped("The clipboard was still being read when Draupnir stopped.");
        }
        await saving.ConfigureAwait(false);
    }

    private async Task ReadAsync(Func<uint, Task<CaptureCopy?>> read)
    {
        try
        {
            await foreach (uint sequence in changes.Reader.ReadAllAsync())
            {
                try
                {
                    if (await read(sequence) is not { } copy) continue;
                    // Image bytes were claimed before the native copy. Text and rich attachments
                    // are limited per read, and share a separate backlog allowance.
                    if (!copy.Image && !textBytes.TryTake(copy.Bytes))
                        skipped("The text queue reached its byte limit.");
                    else if (!(copy.Image ? images : text).Writer.TryWrite(copy))
                    {
                        (copy.Image ? imageBytes : textBytes).Return(copy.Bytes);
                        skipped("The clipboard history queue was full.");
                    }
                }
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
            try { await save(copy); }
            catch (Exception ex) { skipped($"Saving a copy failed ({ex.GetType().Name})."); }
            finally { budget.Return(copy.Bytes); }
        }
    }
}
