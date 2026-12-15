using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class CaptureTests
{
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static CaptureCopy Text(uint n) => new(new("text", n.ToString()), "Synthetic", n);

    internal static async Task RunAsync()
    {
        await TestRun.Portable(nameof(BurstAsync), BurstAsync);
        await TestRun.Portable(nameof(DrainAsync), DrainAsync);
        await TestRun.Portable(nameof(BlockedNormalizationAsync), BlockedNormalizationAsync);
        await TestRun.Portable(nameof(ImagesAsync), ImagesAsync);
        await TestRun.Portable(nameof(InterruptedInspectionAsync), InterruptedInspectionAsync);
        Policy();
        TextFormats();
        int failures = 0;
        void Denied() => throw new Win32Exception(5);
        WorkerJob.Stop(Denied, () => true, _ => failures++);
        Check(failures == 0, "a child that exited during termination no longer needs stopping");
        WorkerJob.Stop(Denied, () => false, _ => failures++);
        WorkerJob.Stop(() => throw new Win32Exception(6), () => true, _ => failures++);
        Check(failures == 2, "a live child or an unrelated handle failure must still be reported");
    }

    private static async Task BurstAsync()
    {
        var started = Signal();
        var third = Signal();
        var release = Signal();
        var saved = new ConcurrentQueue<long>();
        var lost = new ConcurrentQueue<string>();
        var queue = new CaptureQueue(n =>
        {
            if (n == 3) third.SetResult();
            return Task.FromResult<CaptureCopy?>(Text(n));
        }, async copy =>
        {
            if (copy.Created == 1) { started.SetResult(); await release.Task.Bounded(); }
            saved.Enqueue(copy.Created);
        }, _ => throw new Exception("unexpected image"), new(100), lost.Enqueue, lost.Enqueue);
        queue.Signal(1);
        await started.Task.Bounded();
        queue.Signal(3);
        await third.Task.Bounded();
        queue.Signal(4);
        var draining = queue.CompleteAsync();
        Check(!draining.IsCompleted, "accepted copies must drain on quit");
        release.SetResult();
        await draining.Bounded();
        Check(saved.SequenceEqual([1L, 3L, 4L]) && lost.IsEmpty, "storage cannot block clipboard reads and shutdown drains FIFO");

        var reading = Signal();
        var resume = Signal();
        int missed = 0;
        var coalescing = new CaptureQueue(async n =>
        {
            if (n == 5) { reading.SetResult(); await resume.Task.Bounded(); return null; }
            return Text(n);
        }, copy => { saved.Enqueue(copy.Created); return Task.CompletedTask; }, _ => throw new Exception(),
            new(100), _ => Interlocked.Increment(ref missed), lost.Enqueue);
        coalescing.Signal(5);
        await reading.Task.Bounded();
        coalescing.Signal(6);
        coalescing.Signal(6);
        coalescing.Signal(7);
        resume.SetResult();
        await coalescing.CompleteAsync().Bounded();
        Check(missed == 1 && lost.IsEmpty && saved.Last() == 7, "count a displaced change once, ignore duplicates and intentional skips");
    }

    private static async Task DrainAsync()
    {
        var budget = new ByteBudget(30);
        var skipped = new ConcurrentQueue<string>();
        var queue = new CaptureQueue(n =>
        {
            Check(budget.TryTake(30), "claim");
            return Task.FromResult<CaptureCopy?>(new(new("png", "", new byte[30]), "Synthetic", n));
        }, _ => throw new Exception(), _ => throw new IOException("worker exit"), budget, skipped.Enqueue, skipped.Enqueue);
        queue.Signal(1);
        await queue.CompleteAsync().Bounded();
        Check(skipped.Count == 1 && budget.TryTake(30), "a failed worker is counted and releases its claim even during quit");
        var blocked = Signal();
        var release = Signal();
        var stuck = new CaptureQueue(async n =>
        {
            blocked.SetResult();
            await release.Task.Bounded();
            return null;
        }, _ => throw new Exception(), _ => throw new Exception(), budget, skipped.Enqueue, skipped.Enqueue);
        stuck.Signal(2);
        await blocked.Task.Bounded();
        Check(!await stuck.CompleteAsync(TimeSpan.Zero).Bounded() && skipped.Count == 1,
            "a stalled foreign renderer reports a drain timeout without miscounting skipped copies");
        release.SetResult();
    }

    private static async Task BlockedNormalizationAsync()
    {
        var budget = new ByteBudget(2);
        var started = Signal();
        var second = Signal();
        var release = Signal();
        int attempts = 0;
        var skipped = new ConcurrentQueue<string>();
        var queue = new CaptureQueue(n =>
        {
            Check(budget.TryTake(1), "reserve queued bytes");
            if (n == 2) second.SetResult();
            return Task.FromResult<CaptureCopy?>(new(new("png", "", [1]), "Synthetic", n));
        }, _ => throw new Exception(), async _ =>
        {
            Interlocked.Increment(ref attempts);
            started.TrySetResult();
            await release.Task.Bounded();
        }, budget, skipped.Enqueue, skipped.Enqueue);
        queue.Signal(1);
        await started.Task.Bounded();
        queue.Signal(2);
        await second.Task.Bounded();
        var stopping = queue.CompleteAsync(TimeSpan.Zero);
        try
        {
            Check(stopping.IsCompleted && !await stopping.Bounded() && queue.Cutoff.IsCancellationRequested,
                "an unresponsive image worker cannot keep shutdown waiting after the drain deadline");
        }
        finally { release.SetResult(); }
        Check(await queue.CompleteAsync().Bounded() && attempts == 1 && budget.TryTake(2) && skipped.IsEmpty,
            "the late worker releases its claim and queued work never starts after cutoff");
        var recovery = Signal();
        var recovering = new CaptureQueue(_ => throw new Exception(), _ => throw new Exception(), _ => throw new Exception(),
            budget, skipped.Enqueue, skipped.Enqueue);
        Check(!await recovering.CompleteAsync(TimeSpan.Zero, recovery.Task).Bounded(), "the recovery scan shares the same total deadline");
        recovery.SetResult();
    }

    private static void TextFormats()
    {
        static ClipboardRead Read(string text, byte[]? rich = null) =>
            CapturePolicy.Text(new(ReadStatus.Data, Content.Utf16.GetBytes(text + "\0")), null, rich == null ? null : () => rich);
        Check(Read("") is { Clip: null, Failures: 0, Skipped: null } &&
            CapturePolicy.Text(new(ReadStatus.Empty), null, null) is { Failures: 0, Skipped: null }, "empty text stays quiet");
        Check(Read(new string('å', Content.MaxText / 2 + 1)) is { Clip: null, Failures: 0, Skipped: not null } &&
            CapturePolicy.Text(new(ReadStatus.TooLarge), null, null) is { Failures: 0, Skipped: not null },
            "either byte limit skips text without a format failure");
        Check(Read(new string('a', Content.MaxText)).Clip?.Text.Length == Content.MaxText, "the exact text limit fits");
        Check(CapturePolicy.Text(new(ReadStatus.Unreadable), null, null).Failures == 1, "failed reads are still counted");
        foreach (var bad in new[] { "other", "{\\rtf1 broken", "{\\rtfoo}", "{\\rtf1 truncated\0}" })
            Check(Read("plain", Content.Utf8.GetBytes(bad)) is { Clip.Kind: "text", Clip.Text: "plain", Failures: 1 },
                "invalid rich framing falls back to readable text");
        var good = Read("plain", "{\\rtf1 plain}\r\n\0\0"u8.ToArray());
        Check(good is { Clip.Kind: "rtf", Failures: 0 } && good.Clip.Data.AsSpan().SequenceEqual("{\\rtf1 plain}\r\n"u8),
            "keep valid RTF without clipboard allocation padding");
    }

    private static void Policy()
    {
        var settings = new Preferences();
        Check(CapturePolicy.Excluded("keepassxc.EXE", settings) && !CapturePolicy.Excluded("Unknown", settings) &&
            !CapturePolicy.Excluded("broker.exe", settings), "unknown or brokered owners cannot identify a password manager");
        Check(CapturePolicy.Excluded("Unknown", settings with { Denylist = ["unknown"] }), "unknown owners can be excluded");
        Check(!CapturePolicy.Paused(settings, () => throw new Exception()) &&
            CapturePolicy.Paused(settings with { Paused = true }, () => throw new Exception()) &&
            CapturePolicy.Paused(settings with { PauseFullscreen = true }, () => WindowTarget.FullscreenState(2)) &&
            !WindowTarget.FullscreenState(6), "only opt-in presentation and full-screen states pause capture, not quiet time");
        foreach (var kind in new[] { "heic", "tiff" })
            Check(new CaptureCopy(new Content(kind, "", [1]), "synthetic", 0).Image,
                "HEIC and TIFF must use the private normalization queue, never text capture");
        var budget = new ByteBudget(6);
        var result = CapturePolicy.Images([(1u, "png"), (2u, "jpeg"), (3u, "dib")], _ => true,
            format => format == 1 ? new(ReadStatus.Unreadable) : budget.Read(3, () => new byte[3]), budget);
        Check(result is { Clip.Kind: "jpeg", Alternate.Kind: "dib", Failures: 1 } && !budget.TryTake(1),
            "skip a failed advertised format and retain a bounded alternate for decode failure");
        var limited = new ByteBudget(5);
        var primary = CapturePolicy.Images([(1u, "png"), (2u, "dib")], _ => true,
            _ => limited.Read(4, () => new byte[4]), limited);
        Check(primary is { Clip.Kind: "png", Alternate: null, Failures: 0 } && limited.TryTake(1),
            "an optional alternate outside the remaining budget is not a read failure");
        var maximum = new ByteBudget(ImagePolicy.InputLimit);
        Check(Content.MaxBitmapPixels == 64L * 1024 * 1024 && maximum.TryTake(Content.MaxBitmapPixels * 4 + 128) && !maximum.TryTake(1),
            "one maximum BGRA bitmap including its header fits an empty queue exactly");
        var unsupported = CapturePolicy.Images([(1u, "png")], _ => false, _ => throw new Exception(), budget);
        Check(unsupported.Skipped != null, "unsupported data is distinct from a deliberate exclusion");
    }

    private static async Task InterruptedInspectionAsync()
    {
        var dir = Directory.CreateTempSubdirectory("inspection-");
        try
        {
            var pending = new PendingImages(dir.FullName, new FakeProtector());
            var copy = new CaptureCopy(new("png", "", [1]), "Synthetic", 17);
            var saved = new ConcurrentQueue<ImageSave>();
            var errors = new ConcurrentQueue<Exception>();
            Task Store(ImageSave save) { saved.Enqueue(save); return Task.CompletedTask; }

            // Trigger each cancellation from inside inspect, after staging and the initial stop check.
            async Task Interrupt(bool atCutoff = false, Exception? failure = null)
            {
                using var stop = new CancellationTokenSource();
                using var cutoff = new CancellationTokenSource();
                Task<ImageDetails> Inspect(Content _)
                {
                    Check(dir.GetFiles().Length == 1, "inspection starts after staging");
                    var source = atCutoff ? cutoff : stop;
                    source.Cancel();
                    return failure == null ? Task.FromCanceled<ImageDetails>(source.Token) : Task.FromException<ImageDetails>(failure);
                }
                await pending.ProcessAsync(copy, Task.FromResult, Inspect, Store, errors.Enqueue, stop.Token, cutoff.Token);
            }

            await Interrupt();
            Check(errors.IsEmpty && saved.Single().Details == null && dir.GetFiles().Length == 0,
                "a stop during inspection saves privately without an image failure");
            await Reject<OperationCanceledException>(() => Interrupt(atCutoff: true));
            Check(errors.IsEmpty && saved.Count == 1 && dir.GetFiles().Length == 1, "cutoff leaves the staged image for recovery");
            await pending.RecoverAsync(Store, errors.Enqueue);
            Check(errors.IsEmpty && saved.Count == 2 && saved.Last().Details == null, "cutoff recovers privately once");

            var unrelated = new OperationCanceledException(new CancellationToken(true));
            var timeout = new IOException("OCR timeout");
            await Interrupt(failure: unrelated);
            await Interrupt(failure: timeout);
            Check(errors.SequenceEqual([unrelated, timeout]) && saved.Count == 4 && saved.All(save => save.Details == null),
                "other cancellations and OCR timeouts still count even when quitting");
        }
        finally { dir.Delete(recursive: true); }
    }

    private static async Task ImagesAsync()
    {
        var dir = Directory.CreateTempSubdirectory("capture-");
        try
        {
            var pending = new PendingImages(dir.FullName, new FakeProtector());
            byte[] bytes = "synthetic-image"u8.ToArray();
            var copy = new CaptureCopy(new("png", "", [0]), "Synthetic", 17, new("dib", "", [1]));
            int failures = 0;
            Task<Content> Normalize(Content data) => data.Kind == "dib" ? Task.FromResult(new Content("png", "", bytes)) :
                Task.FromException<Content>(new InvalidDataException("corrupt encoding"));
            var stored = new ConcurrentQueue<ImageSave>();
            var ready = Signal();
            var release = Signal();
            async Task<ImageDetails> Analyze(Content data)
            {
                Check(data.Data == bytes, "only the normalized still is inspected");
                ready.SetResult();
                await release.Task.Bounded();
                return new([2], "checked");
            }
            var work = pending.ProcessAsync(copy, Normalize, Analyze, save => { stored.Enqueue(save); return Task.CompletedTask; },
                _ => failures++, default);
            await ready.Task.Bounded();
            var file = dir.GetFiles().Single();
            Check(File.ReadAllBytes(file.FullName).AsSpan().IndexOf(bytes) == -1 && stored.IsEmpty,
                "only encrypted local bytes exist before the verdict");
            release.SetResult();
            await work.Bounded();
            Check(stored.Single() is { Details.Ocr: "checked", Copy.Created: 17 } && failures == 1 && !dir.GetFiles().Any(),
                "a bad encoding is counted, a valid one is classified, and the staging file is retired");

            Task<ImageDetails> Broken(Content _) => throw new IOException("decoder stopped");
            string? interrupted = null;
            await Reject<IOException>(() => pending.ProcessAsync(copy, Normalize, Broken, save =>
            {
                Check(save.Details == null, "a preview failure keeps the still private");
                interrupted = save.ImportId;
                throw new IOException("store offline");
            }, _ => failures++, default));
            Check(interrupted != null && dir.GetFiles().Length == 1, "an interrupted commit remains recoverable");
            var orphan = dir.GetFiles().Single().FullName;
            File.Move(orphan, orphan + ".new");
            var restart = new PendingImages(dir.FullName, new FakeProtector());
            int transient = 0;
            await restart.RecoverAsync(_ => throw new InvalidDataException("store refused"), _ => transient++);
            Check(transient == 1 && dir.GetFiles().Length == 1, "a store failure never quarantines a good input");
            await restart.RecoverAsync(save =>
            {
                Check(save.Details == null && save.Copy.Clip.Data!.AsSpan().SequenceEqual(bytes) && save.ImportId == interrupted,
                    "recovery is private and uses the same idempotency key");
                return Task.CompletedTask;
            }, _ => throw new Exception("recover failed"));
            Check(!dir.GetFiles().Any(), "recovery retires the durable record");
            string damaged = Path.Combine(dir.FullName, $"history.sqlite.capture-{Guid.NewGuid():N}");
            File.WriteAllBytes(damaged + ".new", [0]);
            string invalid = Path.Combine(dir.FullName, $"history.sqlite.capture-{Guid.NewGuid():N}");
            new DurableFile(invalid, new FakeProtector()).Write("{}"u8.ToArray());
            int problems = 0;
            for (int launch = 0; launch < 2; launch++)
                await restart.RecoverAsync(_ => throw new Exception("corrupt records must never be imported"), _ => problems++);
            Check(problems == 2 && dir.GetFiles().Count(file => file.Name.Contains(".kept-damaged-")) == 2,
                "a corrupt write and an invalid record are set aside once, even across restarts");
            await pending.ProcessAsync(copy, Normalize, _ => throw new Exception("do not start optional work on quit"),
                save => { stored.Enqueue(save); return Task.CompletedTask; }, _ => failures++, new CancellationToken(true));
            Check(stored.Count == 2 && stored.Last().Details == null, "normal quit persists accepted images privately");
            using var cutoff = new CancellationTokenSource();
            await Reject<OperationCanceledException>(() => pending.ProcessAsync(copy, Normalize, _ =>
            {
                cutoff.Cancel();
                return Task.FromResult(new ImageDetails(null, "must not commit"));
            }, _ => throw new Exception("too late"), _ => failures++, default, cutoff.Token));
            await restart.RecoverAsync(save => { stored.Enqueue(save); return Task.CompletedTask; }, _ => throw new Exception());
            Check(stored.Count == 3 && stored.Last().Details == null, "a staged image interrupted at cutoff resumes privately");
        }
        finally { dir.Delete(recursive: true); }
    }
}
