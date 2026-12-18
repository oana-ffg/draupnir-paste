using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Draupnir;

// Why a sync is wanted: Now when sync is turned on, the shelf opens or the computer resumes;
// Change about two seconds after a clip changed on this device.
internal enum SyncTrigger { Now, Change }

// When the next sync runs (SHELLS §5, docs/sync.md). Only one runs at a time: a request that
// arrives meanwhile runs soon after it. Failures back off from 30 s to 15 min, a relay's
// Retry-After is honoured, `busy` retries quietly and `unauthorized` stops until Reset. While the
// relay has more, the next call follows shortly: the core paces its own requests below the relay's
// rate limit, so a longer pause would only slow a catch-up.
// Every method returns the delay to arm the timer with, or null to leave the timer as it is.
// UI thread only.
internal sealed class SyncSchedule(TimeProvider clock)
{
    // Soon lets a burst of local changes share one sync; Continuation follows a reply with `more`.
    internal static readonly TimeSpan Soon = TimeSpan.FromSeconds(2), Continuation = TimeSpan.FromSeconds(0.5),
        Periodic = TimeSpan.FromSeconds(60), BusyRetry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(30), LongestBackoff = TimeSpan.FromMinutes(15);
    private DateTimeOffset notBefore;
    private bool running, again;

    internal int Failures { get; private set; }
    // The relay rejected this device's credential: it was revoked.
    internal bool Revoked { get; private set; }

    // Sync was turned on or off, or the device was paired again: failures, waits and the revoked
    // state no longer apply. A sync still running keeps its place.
    internal void Reset()
    {
        Failures = 0;
        Revoked = false;
        notBefore = default;
    }

    internal TimeSpan? Request(SyncTrigger trigger)
    {
        if (Revoked) return null;
        if (running)
        {
            again = true;
            return null;
        }
        // While backing off, local changes wait for the retry; opening the shelf tries at once.
        if (trigger == SyncTrigger.Change && Failures > 0) return null;
        return NoEarlierThanAllowed(trigger == SyncTrigger.Change ? Soon : TimeSpan.Zero);
    }

    // The timer fired. False when nothing may run now.
    internal bool Start()
    {
        if (running || Revoked) return false;
        running = true;
        again = false;
        return true;
    }

    internal TimeSpan? Succeeded(bool more, TimeSpan? retryAfter)
    {
        running = false;
        Failures = 0;
        if (retryAfter is { } wait)
        {
            notBefore = clock.GetUtcNow() + wait;
            return wait;
        }
        return more ? Continuation : again ? Soon : Periodic;
    }

    internal TimeSpan? Failed(string code)
    {
        running = false;
        switch (code)
        {
            case CoreCode.Unauthorized:
                Revoked = true;
                return null;
            case "rate_limited":
                // Another request set the account floor while this one queued.
                // Arm applies that floor to the returned delay.
                return TimeSpan.Zero;
            case CoreCode.Busy:
                return NoEarlierThanAllowed(BusyRetry);
            default:
                var backoff = FirstBackoff * Math.Pow(2, Math.Min(Failures, 5));
                Failures++;
                return backoff < LongestBackoff ? backoff : LongestBackoff;
        }
    }

    // A sync that finished after the settings it ran with changed. Its result is ignored and the
    // new settings sync soon.
    internal TimeSpan? Superseded()
    {
        running = false;
        return Revoked ? null : NoEarlierThanAllowed(Soon);
    }

    private TimeSpan NoEarlierThanAllowed(TimeSpan delay)
    {
        var wait = notBefore - clock.GetUtcNow();
        return wait > delay ? wait : delay;
    }
}

// The problems a sync reply reports, as the Problems list shows them.
internal static class SyncReport
{
    // The relay deletes items an archiving device has not confirmed 14 days after they fall due.
    internal static readonly TimeSpan ArchiveGrace = TimeSpan.FromDays(14);

    internal static IReadOnlyList<(string Code, string Message)> Problems(JsonElement reply, DateTimeOffset now)
    {
        var problems = reply.Problems().Select(problem => (problem.Code,
            problem.Code == ProblemCode.ArchiveOverdue && reply.Number("overdueSince") is > 0 and var since
                ? ArchiveOverdue(since, reply.Number("serverTime") is > 0 and var relay ? relay : now.ToUnixTimeSeconds())
                : problem.Code switch
                {
                    "attachment_unreadable" => "An attachment could not be prepared for upload or archive confirmation. Draupnir will retry it separately.",
                    "transfer_failed" => "An attachment download failed. It retries separately, with delays up to 64 minutes. Other items can still sync.",
                    _ => problem.Message
                })).ToList();
        if (reply.Number("retryAfter") is > 0 and var wait)
            problems.Add(("rate_limited", $"The sync relay asked Draupnir to wait {Duration(TimeSpan.FromSeconds(wait))} before syncing again."));
        return problems;
    }

    internal static TimeSpan? RetryAfter(JsonElement reply) =>
        reply.Number("retryAfter") is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null;

    // What a newest-first catch-up has yet to bring, or null when no clip is missing. A malformed
    // value throws: guessing would hide or misplace the shelf's loading card.
    internal static SyncLoading? Loading(JsonElement reply)
    {
        if (!reply.TryGetProperty("loading", out var loading)) return null;
        if (loading.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The sync reply has an invalid loading state.");
        if (!loading.TryGetProperty("until", out var until)) return new(null);
        if (until.ValueKind != JsonValueKind.Number || !until.TryGetInt64(out long seconds))
            throw new InvalidDataException("The sync reply has an invalid loading time.");
        return new(seconds);
    }

    // overdueSince is when the oldest unconfirmed item fell due, in the relay's Unix seconds.
    private static string ArchiveOverdue(long since, long now)
    {
        long overdue = Math.Max(0, now - since) / 86400;
        long left = (long)Math.Ceiling(Math.Max(0, since + ArchiveGrace.TotalSeconds - now) / 86400);
        string deleted = left switch { 0 => "today", 1 => "in 1 day", _ => $"in {left} days" };
        return $"The device that keeps the archive has not confirmed synced items for {Days(overdue)}. " +
            $"The relay deletes the oldest unconfirmed items {deleted}; open Draupnir on that device so it can archive them.";
    }

    private static string Days(long days) => days == 1 ? "1 day" : $"{days} days";

    private static string Duration(TimeSpan span) => span.TotalMinutes >= 2 ? $"{(int)Math.Ceiling(span.TotalMinutes)} minutes"
        : span.TotalSeconds == 1 ? "1 second" : $"{(int)span.TotalSeconds} seconds";
}

// Clips created at or before Until (Unix seconds) may still be arriving, and some from the day after
// it may still complete; later ones are here. Without Until nothing of the gap has arrived yet.
internal sealed record SyncLoading(long? Until);

// Keep the earliest requested wake, even if a stale timer tick or more local work arrives.
// A server floor takes precedence over that wake, including one recovered after a restart.
internal sealed class SyncWake(TimeProvider clock)
{
    private DateTimeOffset? due;
    internal void Clear() => due = null;

    internal TimeSpan Request(TimeSpan delay, DateTimeOffset floor)
    {
        var candidate = clock.GetUtcNow() + delay;
        if (due == null || candidate < due) due = candidate;
        return Remaining(floor);
    }

    internal TimeSpan Remaining(DateTimeOffset floor)
    {
        var wait = (due > floor ? due.Value : floor) - clock.GetUtcNow();
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }
}

internal static class Retention
{
    internal static bool Shorter(int current, int requested) => requested > 0 && (current == 0 || requested < current);
}
