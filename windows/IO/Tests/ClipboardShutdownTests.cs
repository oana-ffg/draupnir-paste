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
}
