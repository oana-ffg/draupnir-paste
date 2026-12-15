using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Draupnir;

// A button offered with a problem. Run it through Problems.RunAsync, which keeps a failure visible.
internal sealed record ProblemAction(string Label, Func<Task> Run);

// Failure says why the last run of Action failed, until the problem changes.
internal sealed record Problem(string Key, string Code, string Message, ProblemAction? Action, DateTimeOffset Since, string? Failure = null)
{
    internal string Text => Failure == null ? Message : $"{Message} {Failure}";
}

// Problem codes this shell raises besides the core's failure codes.
internal static class ProblemCode
{
    internal const string SyncFailing = "sync_failing";
    internal const string ArchiveOverdue = "archive_overdue";
    internal const string HistoryUnreadable = "history_unreadable";
    internal const string HotkeyUnavailable = "hotkey_unavailable";
    internal const string CaptureUnavailable = "capture_unavailable";
    internal const string ArchiveFailed = "archive_failed";
}

// The persistent list of current problems (SHELLS §6). A producer reports a condition under a
// stable key and clears that key when the condition ends; a counted problem (Tally) is cleared by
// the user. Each problem is announced at most once while it lasts, and only for the codes in
// NotifyAfter, after the delay given there. Thread-safe; events are raised on the calling thread.
internal sealed class Problems(TimeProvider clock)
{
    private readonly object gate = new();
    private readonly List<Problem> items = [];
    private readonly Dictionary<string, int> tallies = [];
    private readonly HashSet<string> announced = [];

    internal event Action? Changed;
    internal event Action<Problem>? Announce;

    internal IReadOnlyList<Problem> Current
    {
        get { lock (gate) return [.. items]; }
    }

    internal void Report(string key, string code, string message, ProblemAction? action = null)
    {
        lock (gate)
        {
            int index = items.FindIndex(problem => problem.Key == key);
            if (index < 0) items.Add(new(key, code, message, action, clock.GetUtcNow()));
            else
            {
                var existing = items[index];
                if (existing.Code == code && existing.Message == message && existing.Action?.Label == action?.Label) return;
                // A condition that continues keeps its start time, so delayed announcements still fire.
                items[index] = existing with { Code = code, Message = message, Action = action, Failure = null };
            }
        }
        Changed?.Invoke();
        Review();
    }

    // Count an occurrence (for example a copy that could not be saved) under one entry the user dismisses.
    internal void Tally(string key, string code, Func<int, string> describe)
    {
        int count;
        lock (gate) tallies[key] = count = tallies.GetValueOrDefault(key) + 1;
        Report(key, code, describe(count), Dismiss(key));
    }

    // An action that removes a problem nothing else clears.
    internal ProblemAction Dismiss(string key) => new("Dismiss", () =>
    {
        Clear(key);
        return Task.CompletedTask;
    });

    // Make the problems of one core reply (open, maintain, sync) the current set for that operation:
    // each stays listed until a later reply of the same operation no longer contains it. A problem
    // is identified by its code (and its place among problems with the same code), so a message
    // that changes from reply to reply, such as a count, updates the entry without announcing it again.
    internal void ReportGroup(string operation, IEnumerable<(string Code, string Message)> current)
    {
        string prefix = operation + ":";
        var keys = new HashSet<string>();
        var seen = new Dictionary<string, int>();
        foreach (var (code, message) in current)
        {
            int place = seen[code] = seen.GetValueOrDefault(code, -1) + 1;
            string key = $"{prefix}{code}:{place}";
            keys.Add(key);
            Report(key, code, message);
        }
        List<string> stale;
        lock (gate) stale = items.Select(problem => problem.Key).Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && !keys.Contains(key)).ToList();
        foreach (var key in stale) Clear(key);
    }

    // Run a problem's action. If it fails, the problem stays listed and says why.
    internal async Task RunAsync(Problem problem)
    {
        if (problem.Action == null) return;
        try { await problem.Action.Run(); }
        catch (OperationCanceledException)
        {
            // The person cancelled a prompt; the problem stays listed as it was.
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                int index = items.FindIndex(item => item.Key == problem.Key);
                if (index < 0) return;
                items[index] = items[index] with { Failure = $"{problem.Action.Label} failed: {ex.Message}" };
            }
            Changed?.Invoke();
        }
    }

    internal void Clear(string key)
    {
        lock (gate)
        {
            tallies.Remove(key);
            announced.Remove(key);
            if (items.RemoveAll(problem => problem.Key == key) == 0) return;
        }
        Changed?.Invoke();
    }

    // Announce problems whose delay has passed. Reporting calls this; call it periodically as well.
    internal void Review()
    {
        List<Problem> due;
        lock (gate)
        {
            var now = clock.GetUtcNow();
            due = items.Where(problem => !announced.Contains(problem.Key) &&
                NotifyAfter(problem.Code) is TimeSpan delay && now - problem.Since >= delay).ToList();
            foreach (var problem in due) announced.Add(problem.Key);
        }
        foreach (var problem in due) Announce?.Invoke(problem);
    }

    // Codes worth a system notification and how long they must last first. The startup and
    // input codes are additions to SHELLS §6: without them a broken start or a dead hotkey
    // would only show as a badge.
    internal static TimeSpan? NotifyAfter(string code) => code switch
    {
        CoreCode.Unauthorized or CoreCode.VaultUnavailable or ProblemCode.ArchiveOverdue or CoreCode.NewerSchema or
            ProblemCode.HistoryUnreadable or ProblemCode.HotkeyUnavailable or ProblemCode.CaptureUnavailable => TimeSpan.Zero,
        CoreCode.StorageUnavailable => TimeSpan.FromHours(24),
        ProblemCode.SyncFailing => TimeSpan.FromHours(6),
        _ => null
    };
}
