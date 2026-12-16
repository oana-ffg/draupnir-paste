using System.Collections.Concurrent;
using System;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;
using Fixture = Draupnir.Tests.TransactionTests.Fixture;

namespace Draupnir.Tests;

internal static class ClipboardShutdownTests
{
    internal static async Task RunAsync()
    {
        await TestRun.Portable(nameof(ConcealedAtStop), ConcealedAtStop);
        await TestRun.Portable(nameof(NoCleanupAtStop), NoCleanupAtStop);
        foreach (var job in Enum.GetValues<Writer>())
            await TestRun.Portable($"Shutdown during {job}", () => BuffersInUse(job));
        await TestRun.Portable(nameof(LostWindow), LostWindow);
        await TestRun.Portable(nameof(DisplacedSessionRetry), DisplacedSessionRetry);
        await TestRun.Portable(nameof(SettlementDuringDrain), SettlementDuringDrain);
        await TestRun.Portable(nameof(CloseTimeout), CloseTimeout);
        await TestRun.Portable(nameof(DrainFailure), DrainFailure);
        await TestRun.Portable(nameof(LateSettlement), LateSettlement);
        await TestRun.Portable(nameof(RetryAtClose), RetryAtClose);
        await TestRun.Portable(nameof(RenderAllAtClose), RenderAllAtClose);
        foreach (var path in Enum.GetValues<ReleasedPath>())
            await TestRun.Portable($"Released offer / {path}", () => ReleasedOffer(path));
        await TestRun.Portable(nameof(LateRevoke), LateRevoke);
    }

    private static ClipboardData Text(byte value) => new([(ClipboardFormats.Unicode, new[] { value })]);

    private static async Task<ClipboardHost.Offer> Publish(Fixture f)
    {
        var offer = f.Host.Prepare(await f.Snapshot(), Text(2), true);
        await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
        return offer;
    }

    private static async Task<ClipboardHost.Offer> Deferred(Fixture f)
    {
        var offer = await Publish(f);
        f.Board.Busy = true;
        try
        {
            Check(await f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero) == SettleResult.Pending,
                "the blocked offer needs a retry");
        }
        finally
        {
            f.Board.Busy = false;
            offer.Release();
        }
        return offer;
    }

    private static void BusyStop(Fixture f)
    {
        f.Board.Busy = true;
        f.Board.Opening = () => f.Clock.Now += TimeSpan.FromSeconds(3);
        f.Host.Dispose();
    }

    private static async Task ConcealedAtStop()
    {
        foreach (var stale in new[] { "replaced", "settled", "none" })
        {
            using var f = new Fixture();
            var old = stale == "none" ? null : await Deferred(f);
            if (stale == "settled") await f.Host.RevokeAsync();
            await f.Host.CopyAsync(Text(9), true, null, default);
            BusyStop(f);
            Check(f.Board.Text == 9 && f.Failures == 1 && f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                $"a live concealed copy needs a final warning even with {stale} pending work");
            if (old != null)
                Check(old.Result == (stale == "settled" ? SettleResult.Done : SettleResult.Superseded) &&
                    old.Payload.Formats.Count == 0 && old.Prior.Data.Formats.Count == 0,
                    "the earlier offer ends independently of the live copy");
        }
    }

    private static async Task NoCleanupAtStop()
    {
        foreach (var placement in new[] { "foreign", "ordinary", "restored", "displaced", "replaced" })
        {
            using var f = new Fixture();
            switch (placement)
            {
                case "ordinary":
                    await f.Host.CopyAsync(Text(8), false, null, default);
                    break;
                case "restored":
                    Check((await f.Run()).Status == "restored", "an ordinary snapshot is on the clipboard");
                    break;
                case "displaced":
                case "replaced":
                    await f.Host.CopyAsync(Text(9), true, null, default);
                    f.Board.Busy = true;
                    await f.Host.RevokeAsync();
                    f.Board.Busy = false;
                    Check(f.Problems.Current is [{ Key: ClipboardHost.CleanupProblem }], "the copy awaits cleanup");
                    if (placement == "displaced") f.Board.Foreign(7);
                    else await f.Host.CopyAsync(Text(8), false, null, default);
                    break;
            }
            var before = f.Board.Sequence;
            BusyStop(f);
            Check(before == f.Board.Sequence && f.Problems.Current.Count == 0 && f.Failures == 0,
                $"a busy clipboard with a {placement} placement has no cleanup failure");
        }

        using var partial = new Fixture();
        partial.Board.Fail = (attempt, format) => attempt == 1 && format == 15 || attempt == 2 && format == 0;
        await Reject<PasteRefusedException>(() => partial.Host.CopyAsync(new([(13, [1]), (15, [2])]), false, null, default));
        int beforeStop = partial.Failures;
        BusyStop(partial);
        Check(partial.Board.Text == 1 && partial.Failures == beforeStop + 1 &&
            partial.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
            "a live partial explicit copy still requires its deferred clear");

        using var active = new Fixture();
        var offer = await Publish(active);
        try
        {
            BusyStop(active);
            Check(active.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }] && active.Failures == 1,
                "an offer still on the clipboard must be reported even without a pending entry");
        }
        finally { offer.Release(); }
    }

    // Real queue semantics, including cancellation of an unclaimed job while
    // the clipboard thread is inside another job's synchronous Set.
    private sealed class Pump : IDisposable
    {
        private readonly AutoResetEvent work = new(false);
        private readonly Thread thread;
        private volatile bool stopped;
        internal volatile bool RejectPosts;
        internal readonly ClipboardQueue Queue;

        internal Pump(MemoryClipboard board)
        {
            board.Queue = Queue = new(() => !RejectPosts && work.Set());
            thread = new Thread(() =>
            {
                while (work.WaitOne(TestRun.Limit) && !stopped) Queue.Drain();
            }) { IsBackground = true };
            thread.Start();
        }

        public void Dispose()
        {
            Queue.Stop(new ClipboardStoppedException("test pump closed"));
            stopped = true;
            work.Set();
            Check(thread.Join(TestRun.Limit), "the test clipboard thread exited");
            work.Dispose();
        }
    }

    private enum Writer { Settlement, Revoke, RenderAll, Render, OrdinaryRenderAll }

    private static async Task BuffersInUse(Writer job)
    {
        using var f = new Fixture();
        using var pump = new Pump(f.Board);
        bool rendering = job is Writer.Render or Writer.OrdinaryRenderAll;
        var offer = rendering ? f.Host.Prepare(await f.Snapshot(), Text(2), job == Writer.Render) : await Deferred(f);
        if (rendering)
        {
            await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
            Check(await f.Host.ArmAsync(offer, default), "the reader can request the live offer");
        }
        byte[] source = (rendering ? offer.Payload : offer.Prior.Data).Formats[0].Data;
        byte expected = source[0];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        f.Board.Fail = (_, format) =>
        {
            if (format != ClipboardFormats.Unicode) return false;
            entered.TrySetResult();
            Check(resume.Wait(TestRun.Limit), "the blocked clipboard write resumed");
            return false;
        };

        Task writer = job switch
        {
            Writer.Settlement => f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero),
            Writer.Revoke => f.Host.RevokeAsync(),
            Writer.Render => pump.Queue.InvokeAsync(() => f.Board.Request(8), default),
            _ => pump.Queue.InvokeAsync(() => { offer.RenderAll(); return true; }, default)
        };
        try
        {
            await entered.Task.Bounded("clipboard thread reached Set");
            if (rendering)
            {
                var settling = f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero);
                pump.Queue.Stop(new ClipboardStoppedException("closed during render"));
                Check(await settling.Bounded() == SettleResult.Failed, "the queued settlement did not start");
                offer.Release();
            }
            else
            {
                pump.RejectPosts = true;
                f.Host.Dispose();
            }
            Check(source[0] == expected, "an in-flight clipboard write still has its original bytes");
            if (!rendering)
                Check(offer.Result == SettleResult.Failed && f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                    "the unfinished replacement is still ours when cleanup cannot be confirmed");
        }
        finally
        {
            resume.Set();
            await writer.Bounded("clipboard write finished");
        }
        Check(f.Board.Text == expected && source[0] == 0 && offer.Prior.Data.Formats.Count == 0 && offer.Payload.Formats.Count == 0,
            "the reader gets intact data and the last user wipes both buffers");
        if (!rendering) Check(offer.Result == SettleResult.Failed, "a late completion cannot change the terminal result");
    }

    private static async Task LostWindow()
    {
        foreach (bool empty in new[] { false, true })
        {
            using var f = new Fixture();
            var offer = await Publish(f);
            try
            {
                Check(await f.Host.ArmAsync(offer, default) && f.Board.Request(8) == 2, "the offer has rendered");
                f.Board.Busy = true;
                Check(await f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero) == SettleResult.Pending,
                    "the rendered offer is waiting for cleanup");
            }
            finally { offer.Release(); }
            f.Board.LoseOwner();
            if (empty) f.Board.Data.Clear();
            f.Host.Dispose();
            Check(offer.Result == (empty ? SettleResult.Superseded : SettleResult.Failed) &&
                f.Problems.Current.Count == (empty ? 0 : 1) && f.Failures == 1,
                "a null owner only proves displacement when the clipboard is verifiably empty");
            if (!empty) Check(f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }], "the user must check the remaining data");
        }

        using var copy = new Fixture();
        await copy.Host.CopyAsync(Text(9), true, null, default);
        copy.Board.Amend(0xC456, 7);
        copy.Board.LoseOwner();
        copy.Host.Dispose();
        Check(copy.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }] && copy.Board.Text == 9,
            "a sequence change alone cannot dismiss a concealed copy after owner loss");
    }

    private static async Task DisplacedSessionRetry()
    {
        using var f = new Fixture();
        await f.Host.CopyAsync(Text(9), true, null, default);
        f.Board.FailedPosts = 1;
        await f.Host.RevokeAsync();
        Check(f.Failures == 1 && f.Problems.Current is [{ Key: ClipboardHost.CleanupProblem }],
            "the failed post queued a session-wide revoke");
        f.Board.Foreign(7);
        BusyStop(f);
        Check(f.Failures == 1 && f.Problems.Current.Count == 0 && f.Board.Text == 7,
            "a stale session retry adds no shutdown incident for a foreign copy");
    }

    private static async Task SettlementDuringDrain()
    {
        using var f = new Fixture();
        using var pump = new Pump(f.Board);
        var offer = await Deferred(f);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var abandoned = new ManualResetEventSlim();
        using var notified = new ManualResetEventSlim();
        f.Board.Fail = (_, format) =>
        {
            if (format != 0) return false;
            writing.TrySetResult();
            Check(abandoned.Wait(TestRun.Limit), "the drain abandoned the pending offer");
            return true;
        };
        // Shutdown can still be notifying observers while the clipboard thread
        // returns from a failed Empty. It must not re-enter the retry queue.
        f.Problems.Changed += () =>
        {
            if (offer.Result != SettleResult.Failed || abandoned.IsSet) return;
            abandoned.Set();
            Check(notified.Wait(TestRun.Limit), "the caller received its terminal outcome");
        };
        var settling = f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero);
        await writing.Task.Bounded("second settlement reached Empty");
        pump.RejectPosts = true;
        var closing = Task.Run(f.Host.Dispose);
        try
        {
            var first = await Task.WhenAny(settling, closing).Bounded("settlement during the final notification");
            Check(first == settling && await settling.Bounded() == SettleResult.Failed && abandoned.IsSet,
                "a terminal settlement returns without blocking on the ongoing shutdown notification");
        }
        finally
        {
            notified.Set();
            await closing.Bounded();
            await settling.Bounded();
        }
    }

    private static async Task CloseTimeout()
    {
        var board = new MemoryClipboard();
        using var pump = new Pump(board);
        var clock = new ManualClock();
        var problems = new Problems(clock);
        var failures = new ConcurrentQueue<(Exception Error, bool Cancelled)>();
        using var host = new ClipboardHost(board, problems, clock,
            ex => failures.Enqueue((ex, board.LastToken.IsCancellationRequested)), () => false);
        await host.CopyAsync(Text(9), true, null, default).Bounded();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var stalled = pump.Queue.InvokeAsync(() =>
        {
            entered.SetResult();
            return resume.Wait(TestRun.Limit);
        }, default);
        try
        {
            await entered.Task.Bounded("clipboard thread stalled before cleanup");
            host.Dispose();
            Check(failures.ToArray() is [(TimeoutException, false)] && board.LastToken.IsCancellationRequested &&
                problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                "the timeout wins before cancellation releases the queued cleanup");
        }
        finally
        {
            resume.Set();
            Check(await stalled.Bounded(), "the clipboard thread was released");
        }
        Check(board.Text == 9, "a cancelled cleanup did not start after the timeout");
    }

    private static async Task DrainFailure()
    {
        using var f = new Fixture();
        var offer = await Deferred(f);
        f.Board.Foreign(7);
        f.Problems.Changed += () => throw new InvalidOperationException("test observer failed");
        BusyStop(f);
        Check(f.Failures == 1 && offer.Result == SettleResult.Superseded && offer.Payload.Formats.Count == 0,
            "a drain observer failure reaches the error sink without escaping Dispose");

        using var post = new Fixture();
        post.Board.FailedPosts = 1;
        post.Host.Dispose();
        Check(post.Failures == 1 && post.Problems.Current.Count == 0,
            "a failed final post is reported even without a placement to clear");
    }

    private static async Task LateSettlement()
    {
        foreach (bool displaced in new[] { true, false })
        {
            using var f = new Fixture();
            var offer = await Publish(f);
            if (displaced) f.Board.Foreign(7);
            BusyStop(f);
            f.Problems.Clear(ClipboardHost.RestoreProblem);
            try
            {
                var result = await f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero);
                Check(result == offer.Result && result == (displaced ? SettleResult.Superseded : SettleResult.Failed),
                    "a settlement arriving after the drain returns the terminal outcome");
                Check(displaced ? f.Problems.Current.Count == 0 : f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                    "late work can warn about a live placement but never promises another retry");
            }
            finally { offer.Release(); }
            Check(offer.Payload.Formats.Count == 0 && offer.Prior.Data.Formats.Count == 0,
                "registration after the final drain cannot leave a hold");
        }

        using var completed = new Fixture();
        var done = await Publish(completed);
        try
        {
            Check(await completed.Host.SettleAsync(done, Settlement.Restore, TimeSpan.Zero) == SettleResult.Done,
                "the first settlement completed");
            completed.Board.Busy = true;
            Check(await completed.Host.SettleAsync(done, Settlement.Restore, TimeSpan.Zero) == SettleResult.Done &&
                completed.Problems.Current.Count == 0, "a duplicate failed open cannot enqueue a finished offer");
        }
        finally { done.Release(); }
    }

    private static async Task RetryAtClose()
    {
        using var f = new Fixture();
        var offer = await Publish(f);
        f.Board.Busy = true;
        // Hold the first retry at timer creation until the host has drained.
        f.Clock.Scheduled = _ =>
        {
            f.Clock.Scheduled = null;
            BusyStop(f);
            throw new InvalidOperationException("test retry timer failed");
        };
        try
        {
            var result = await f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero);
            Check(f.Failures == 2 && f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                "the failed retry is reported without reviving a drained cleanup");
            Check(result == SettleResult.Failed && offer.Result == result, "the drain won while the retry was starting");
        }
        finally { offer.Release(); }
    }

    private static async Task RenderAllAtClose()
    {
        using var f = new Fixture();
        var old = await Deferred(f);
        await f.Host.CopyAsync(Text(9), true, null, default);
        f.Board.Busy = true;
        await f.Host.RevokeAsync();
        old.RenderAll();
        Check(old.Result == SettleResult.Superseded && f.Problems.Current is [{ Key: ClipboardHost.CleanupProblem }],
            "finishing a displaced offer preserves another placement's pending warning");
        f.Board.Busy = false;
        (await f.Snapshot()).Data.Wipe();
        Check(f.Board.Data.Count == 0 && f.Problems.Current.Count == 0, "the other cleanup still runs");

        using var active = new Fixture();
        var armed = await Publish(active);
        try
        {
            Check(await active.Host.ArmAsync(armed, default) && active.Host.Current(armed), "the offer is ready");
            active.Board.Busy = true;
            armed.RenderAll();
            Check(armed.Invalidated && !active.Host.Current(armed) && armed.Result == SettleResult.Failed,
                "a failed close withdraws an armed offer before the next input check");
        }
        finally { armed.Release(); }
    }

    private enum ReleasedPath { Revoke, BusyRevoke, Replaced, Quit, RenderAll, FailedClear, DisplacedRetry }

    private static async Task<ClipboardHost.Offer> Rendered(Fixture f, Pump pump, bool sensitive = true)
    {
        var prior = await f.Snapshot().Bounded();
        var offer = f.Host.Prepare(prior, Text(2), sensitive);
        await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default).Bounded();
        Check(await f.Host.ArmAsync(offer, default).Bounded() &&
            await pump.Queue.InvokeAsync(() => f.Board.Request(8), default).Bounded() == 2,
            "the reader rendered the offer before the caller released it");
        return offer;
    }

    private static async Task ReleasedOffer(ReleasedPath path)
    {
        using var f = new Fixture();
        using var pump = new Pump(f.Board);
        // The ordinary keep-on-paste path also has nothing left to keep after release.
        f.Board.Excluded = path == ReleasedPath.FailedClear;
        var offer = await Rendered(f, pump, sensitive: path is not (ReleasedPath.RenderAll or ReleasedPath.FailedClear));
        if (path == ReleasedPath.Replaced) f.Board.Foreign(7);
        offer.Release();
        Check(offer.Payload.Formats.Count == 0 && offer.Prior.Data.Formats.Count == 0 && offer.Result == null,
            "the offer lost its buffers before settlement");
        int writes = f.Board.Writes.Count;
        switch (path)
        {
            case ReleasedPath.Revoke:
                await f.Host.RevokeAsync().Bounded();
                Check(f.Board.Data.Count == 0 && offer.Result == SettleResult.Cleared,
                    "revoke clears a rendered offer even when its buffers were wiped");
                break;
            case ReleasedPath.BusyRevoke:
            case ReleasedPath.DisplacedRetry:
                f.Board.Busy = true;
                await f.Host.RevokeAsync().Bounded();
                Check(f.Board.Text == 2 && offer.Result == null &&
                    f.Problems.Current is [{ Key: ClipboardHost.CleanupProblem }],
                    "a blocked clear stays pending and visible");
                f.Board.Busy = false;
                if (path == ReleasedPath.DisplacedRetry) f.Board.Foreign(7);
                break;
            case ReleasedPath.Quit:
                break; // Let Dispose make the first cleanup attempt.
            case ReleasedPath.Replaced:
                Check(await f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero).Bounded() == SettleResult.Superseded,
                    "a displaced offer ends as superseded even after release");
                break;
            case ReleasedPath.RenderAll:
                await pump.Queue.InvokeAsync(() => { offer.RenderAll(); return true; }, default).Bounded();
                Check(offer.Result == SettleResult.Cleared && f.Board.Data.Count == 0,
                    "render-all withdraws an ordinary offer that can no longer be served");
                break;
            case ReleasedPath.FailedClear:
                f.Board.Fail = (_, format) => format == 0;
                Check(await f.Host.SettleAsync(offer, Settlement.Keep, TimeSpan.Zero).Bounded() == SettleResult.Pending &&
                    f.Problems.Current is [{ Key: ClipboardHost.CleanupProblem }] && f.Board.Text == 2,
                    "a failed empty stays pending without republishing the wiped clip");
                f.Board.Fail = null;
                (await f.Snapshot().Bounded()).Data.Wipe();
                Check(offer.Result == SettleResult.Cleared, "the next open retries the buffer-free clear");
                break;
        }
        f.Host.Dispose();
        bool displaced = path is ReleasedPath.Replaced or ReleasedPath.DisplacedRetry;
        Check(displaced ? offer.Result == SettleResult.Superseded && f.Board.Text == 7 :
            offer.Result == SettleResult.Cleared && f.Board.Data.Count == 0 && f.Board.Owner == null,
            "quit clears only our remaining placement and preserves a replacement");
        Check(f.Board.Writes.Count == writes && f.Problems.Current.Count == 0 &&
            f.Failures == (path == ReleasedPath.FailedClear ? 1 : 0),
            "no wiped data was written and the completed clear has no outstanding warning");
    }

    private static async Task LateRevoke()
    {
        using var f = new Fixture();
        using var pump = new Pump(f.Board);
        var offer = await Rendered(f, pump);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        f.Board.Busy = true;
        f.Board.Opening = () =>
        {
            entered.SetResult();
            Check(resume.Wait(TestRun.Limit), "the revoke resumed");
        };
        var revoke = f.Host.RevokeAsync();
        try
        {
            await entered.Task.Bounded("revoke reached OpenClipboard");
            var settling = f.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero);
            pump.Queue.Stop(new ClipboardStoppedException("stopped during revoke"));
            Check(await settling.Bounded() == SettleResult.Failed, "the queued settlement lost its window");
            offer.Release();
            Check(offer.Prior.Data.Formats.Count == 0, "the caller had no pending retry when it released the offer");
        }
        finally
        {
            resume.Set();
            await revoke.Bounded();
        }
        Check(f.Board.Text == 2 && offer.Result == null && f.Problems.Current.Count == 2,
            "the late revoke still owes a clear after the queue stops");
        f.Host.Dispose();
        Check(f.Board.Text == 2 && f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }] &&
            offer.Result == SettleResult.Failed, "a stopped queue leaves a final warning for the rendered bytes");
    }
}
