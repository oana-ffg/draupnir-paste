using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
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

    private DurableFile? journal;
    private const string JournalProblem = "incident-store";
    private sealed record Incident(string Key, string Code, string Message, DateTimeOffset Since, string? Failure, int Count, bool Announced);

    // Restore data, never delegates or commands. Producers replace the temporary
    // dismissal with their live action when they recheck the condition.
    internal void Attach(DurableFile? file)
    {
        lock (gate)
        {
            journal = file;
            if (file == null) return;
            try
            {
                if (File.Exists(file.Current))
                {
                    var existing = file.Read(file.Current, bytes => JsonSerializer.Deserialize<Incident[]>(bytes)!);
                    if (existing == null || existing.Any(item => item == null || string.IsNullOrEmpty(item.Key) ||
                        string.IsNullOrEmpty(item.Code) || item.Message == null))
                    {
                        file.Keep(file.Current, "damaged");
                        const string lost = "incidents-lost";
                        items.RemoveAll(item => item.Key == lost);
                        items.Add(new(lost, CoreCode.Error,
                            "Draupnir set aside an unreadable Problems file. Earlier incidents were lost from the list.",
                            Dismiss(lost), clock.GetUtcNow()));
                        existing = [];
                    }
                    foreach (var item in existing)
                    {
                        // The drawer and tray were constructed before the journal
                        // opened. Their live checks already ran for this process.
                        if (item.Key is "tray" or "tray-badge" or "capture-exclusion" or "hotkey-old" or "update-recovery" ||
                            items.Any(p => p.Key == item.Key)) continue;
                        items.Add(new(item.Key, item.Code, item.Message, Dismiss(item.Key), item.Since, item.Failure));
                        if (item.Count > 0) tallies[item.Key] = item.Count;
                        if (item.Announced) announced.Add(item.Key);
                    }
                }
                Persist();
            }
            catch (Exception ex) when (StorageFailure(ex))
            {
                journal = null;
                StorageError(ex);
            }
        }
        Changed?.Invoke();
    }

    private static bool StorageFailure(Exception error) => error is IOException or UnauthorizedAccessException or
        CryptographicException or JsonException or InvalidDataException;

    private void StorageError(Exception ex)
    {
        items.RemoveAll(item => item.Key == JournalProblem);
        items.Add(new(JournalProblem, CoreCode.StorageUnavailable,
            "Problems might not survive restart. Check the data folder. " + ex.Message, null, clock.GetUtcNow()));
    }

    private void Persist()
    {
        if (journal == null) return;
        try
        {
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(items.Where(item => item.Key != JournalProblem).Select(item =>
                new Incident(item.Key, item.Code, item.Message, item.Since, item.Failure, tallies.GetValueOrDefault(item.Key), announced.Contains(item.Key))));
            try { journal.Write(data, keepBackup: false); }
            finally { CryptographicOperations.ZeroMemory(data); }
            items.RemoveAll(item => item.Key == JournalProblem);
        }
        catch (Exception ex) when (StorageFailure(ex)) { StorageError(ex); }
    }

    internal event Action? Changed;
    internal event Action<Problem>? Announce;

    internal IReadOnlyList<Problem> Current
    {
        get { lock (gate) return [.. items]; }
    }

    internal void Targeting(string? error)
    {
        if (error == null) Clear("foreground");
        else Report("foreground", CoreCode.Error,
            "Agent target and paste-once are unavailable. A tray-opened shelf may also have no paste target. " +
            "Use Copy or restart Draupnir to restore targeting. " + error);
    }

    internal void Report(string key, string code, string message, ProblemAction? action = null) =>
        Record(key, code, _ => message, action, counted: false);

    // Counting, changing the incident's code and publishing its message are one
    // update. Capture and deletion can report the same condition concurrently.
    internal void Tally(string key, string code, Func<int, string> describe) =>
        Record(key, code, describe, Dismiss(key), counted: true);

    private void Record(string key, string code, Func<int, string> describe, ProblemAction? action, bool counted)
    {
        lock (gate)
        {
            int index = items.FindIndex(problem => problem.Key == key);
            bool same = index >= 0 && items[index].Code == code;
            if (!same)
            {
                announced.Remove(key);
                tallies.Remove(key);
            }
            int count = counted ? tallies.GetValueOrDefault(key) + 1 : 0;
            string message = describe(count);
            if (counted) tallies[key] = count;
            if (same)
            {
                var existing = items[index];
                if (!counted && existing.Message == message && existing.Action?.Label == action?.Label) return;
                items[index] = existing with { Message = message, Action = action,
                    Failure = existing.Message == message ? existing.Failure : null };
            }
            else
            {
                var item = new Problem(key, code, message, action, clock.GetUtcNow());
                if (index < 0) items.Add(item);
                else items[index] = item;
            }
            Persist();
        }
        Changed?.Invoke();
        Review();
    }

    // An action that removes a problem nothing else clears.
    internal ProblemAction Dismiss(string key) => new("Dismiss", () =>
    {
        Clear(key);
        return Task.CompletedTask;
    });

    // Delete, vaultMove and paths can all leave file removals for maintenance.
    // These are partial reports. Only maintain can declare the backlog clear.
    internal void Cleanup(string source, IEnumerable<(string Code, string Message)> issues) =>
        ReportGroup("maintain:cleanup:" + source, issues, partial: true);

    // Make the problems of one core reply (open, maintain, sync) the current set for that operation:
    // each stays listed until a later reply of the same operation no longer contains it. A problem
    // is identified by its code (and its place among problems with the same code), so a message
    // that changes from reply to reply, such as a count, updates the entry without announcing it again.
    internal void ReportGroup(string operation, IEnumerable<(string Code, string Message)> current, bool partial = false)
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
        if (partial) return;
        List<string> stale;
        lock (gate) stale = items.Select(problem => problem.Key).Where(key => key.StartsWith(prefix, StringComparison.Ordinal) && !keys.Contains(key)).ToList();
        foreach (var key in stale) Clear(key);
    }

    // Run a problem's action. If it fails, the problem stays listed and says why.
    internal async Task RunAsync(Problem problem)
    {
        if (problem.Action == null) return;
        lock (gate) if (!items.Contains(problem)) return;
        try { await problem.Action.Run(); }
        catch (OperationCanceledException)
        {
            // The person cancelled a prompt; the problem stays listed as it was.
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                int index = items.IndexOf(problem);
                if (index < 0) return;
                items[index] = items[index] with { Failure = $"{problem.Action.Label} failed: {ex.Message}" };
                Persist();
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
            Persist();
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
            if (due.Count != 0) Persist();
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
