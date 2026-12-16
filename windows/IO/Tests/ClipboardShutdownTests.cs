using System;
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
}
