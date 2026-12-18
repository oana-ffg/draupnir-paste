using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class SyncTests
{
    internal static void Run()
    {
        Schedule();
        Report();
        Loading();
    }

    private static void Schedule()
    {
        var clock = new ManualClock();
        var sync = new SyncSchedule(clock);
        Check(sync.Request(SyncTrigger.Now) == TimeSpan.Zero, "turning sync on runs at once");
        Check(sync.Request(SyncTrigger.Change) == SyncSchedule.Soon, "a local change runs about two seconds later");
        Check(sync.Start(), "the timer starts a sync");
        Check(!sync.Start(), "never two at once");
        Check(sync.Request(SyncTrigger.Change) == null, "a change during a sync waits for it");
        Check(sync.Succeeded(more: false, retryAfter: null) == SyncSchedule.Soon, "a change made during a sync runs soon after");
        sync.Start();
        Check(sync.Succeeded(more: false, retryAfter: null) == SyncSchedule.Periodic, "otherwise every 60 seconds");
        sync.Start();
        Check(sync.Succeeded(more: true, retryAfter: null) == SyncSchedule.Continuation, "more work continues after half a second");
        sync.Start();
        sync.Request(SyncTrigger.Change);
        Check(sync.Succeeded(more: true, retryAfter: null) == SyncSchedule.Continuation, "more work does not wait for a local change's debounce");

        // The relay's Retry-After holds back every trigger until it passes.
        sync.Start();
        Check(sync.Succeeded(more: true, retryAfter: TimeSpan.FromMinutes(5)) == TimeSpan.FromMinutes(5), "Retry-After is honoured");
        clock.Now += TimeSpan.FromMinutes(1);
        Check(sync.Request(SyncTrigger.Now) == TimeSpan.FromMinutes(4), "opening the shelf waits for Retry-After");
        clock.Now += TimeSpan.FromMinutes(4);
        Check(sync.Request(SyncTrigger.Now) == TimeSpan.Zero, "after Retry-After, syncs run again");

        // Failures back off from 30 seconds to 15 minutes; local changes wait for the retry.
        var delays = Enumerable.Range(0, 7).Select(_ =>
        {
            sync.Start();
            return sync.Failed("offline");
        }).ToList();
        Check(delays.SequenceEqual(new TimeSpan?[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120),
            TimeSpan.FromSeconds(240), TimeSpan.FromSeconds(480), TimeSpan.FromSeconds(900), TimeSpan.FromSeconds(900) }), "backoff");
        Check(sync.Request(SyncTrigger.Change) == null, "local changes do not hammer a failing relay");
        Check(sync.Request(SyncTrigger.Now) == TimeSpan.Zero, "opening the shelf tries again");
        sync.Start();
        Check(sync.Succeeded(false, null) == SyncSchedule.Periodic && sync.Failures == 0, "a success ends the backoff");

        // Another sync request running in the core is not a failure.
        sync.Start();
        Check(sync.Failed(CoreCode.Busy) == SyncSchedule.BusyRetry && sync.Failures == 0, "busy retries quietly");

        // A revoked device stops until its settings change.
        sync.Start();
        Check(sync.Failed(CoreCode.Unauthorized) == null && sync.Revoked, "unauthorized stops syncing");
        Check(sync.Request(SyncTrigger.Now) == null && !sync.Start(), "nothing runs while revoked");
        sync.Reset();
        Check(!sync.Revoked && sync.Request(SyncTrigger.Now) == TimeSpan.Zero, "pairing again syncs again");

        // A sync that finished after its settings changed is replaced by one with the new settings.
        sync.Start();
        sync.Reset();
        Check(sync.Request(SyncTrigger.Now) == null, "the new settings wait for the running sync");
        Check(sync.Superseded() == SyncSchedule.Soon && sync.Start(), "then sync soon");
    }

    // `loading` is present only while a newest-first catch-up runs.
    private static void Loading()
    {
        static SyncLoading? Read(object reply) => SyncReport.Loading(JsonSerializer.SerializeToElement(reply));
        Check(Read(new { more = false }) == null, "no loading state: nothing is missing");
        Check(Read(new { more = true, loading = new { } }) == new SyncLoading(null), "nothing of the gap has arrived yet");
        Check(Read(new { more = true, loading = new { until = 1_780_000_000 } }) == new SyncLoading(1_780_000_000), "clips up to until may be missing");
        foreach (var invalid in new object[] { new { loading = (object?)null }, new { loading = 5 }, new { loading = new[] { 1 } },
            new { loading = new { until = "1780000000" } }, new { loading = new { until = 1.5 } }, new { loading = new { until = (object?)null } } })
            Throws<InvalidDataException>(() => Read(invalid), $"a malformed loading state is refused: {JsonSerializer.Serialize(invalid)}");
    }

    private static void Report()
    {
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        long day = 86400, serverTime = now.ToUnixTimeSeconds();
        var reply = JsonSerializer.SerializeToElement(new
        {
            more = false, quarantined = 2, serverTime, overdueSince = serverTime - 5 * day - 100, retryAfter = 300,
            problems = new[]
            {
                new { code = "quarantined", message = "2 synced changes could not be applied and were set aside." },
                new { code = "archive_overdue", message = "The archive has not confirmed synced items for 5 days." }
            }
        });
        var problems = SyncReport.Problems(reply, now);
        Check(problems.Select(problem => problem.Code).SequenceEqual(["quarantined", "archive_overdue", "rate_limited"]), "every condition is listed");
        Check(problems[0].Message.StartsWith("2 synced changes", StringComparison.Ordinal), "core messages are kept");
        Check(problems[1].Message.Contains("for 5 days") && problems[1].Message.Contains("in 9 days"), $"days left before the grace ends: {problems[1].Message}");
        Check(problems[2].Message.Contains("5 minutes"), "Retry-After is explained");
        Check(SyncReport.RetryAfter(reply) == TimeSpan.FromMinutes(5), "Retry-After is read");

        var late = JsonSerializer.SerializeToElement(new
        {
            more = false, quarantined = 0, overdueSince = now.ToUnixTimeSeconds() - 15 * day,
            problems = new[] { new { code = "archive_overdue", message = "Overdue." } }
        });
        Check(SyncReport.Problems(late, now).Single().Message.Contains("today"), "past the grace, without the relay's time");
        var quiet = JsonSerializer.SerializeToElement(new { more = false, quarantined = 0, problems = Array.Empty<object>() });
        Check(SyncReport.Problems(quiet, now).Count == 0 && SyncReport.RetryAfter(quiet) == null, "a clean reply has no problems");

        // A changing count updates its entry without announcing it again.
        var list = new Problems(new ManualClock());
        int announced = 0;
        list.Announce += _ => announced++;
        list.ReportGroup("sync", SyncReport.Problems(reply, now));
        var nextDay = JsonSerializer.SerializeToElement(new
        {
            more = false, quarantined = 2, serverTime = serverTime + day, overdueSince = serverTime - 5 * day - 100,
            problems = new[] { new { code = "archive_overdue", message = "Overdue." } }
        });
        list.ReportGroup("sync", SyncReport.Problems(nextDay, now));
        Check(announced == 1 && list.Current.Single(problem => problem.Code == "archive_overdue").Message.Contains("in 8 days"),
            "archive overdue is announced once per state");
    }
}
