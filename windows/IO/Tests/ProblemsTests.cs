using System;
using System.Collections.Generic;
using System.Linq;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal sealed class ManualClock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.UtcTicks;
}

internal static class ProblemsTests
{
    internal static void Run()
    {
        var clock = new ManualClock();
        var problems = new Problems(clock);
        int changes = 0;
        var announced = new List<string>();
        problems.Changed += () => changes++;
        problems.Announce += problem => announced.Add(problem.Key);

        problems.Report("hotkey", ProblemCode.HotkeyUnavailable, "Shortcut taken.");
        Check(problems.Current.Count == 1 && changes == 1, "a report is listed");
        Check(announced.SequenceEqual(["hotkey"]), "an immediate problem is announced once");
        problems.Report("hotkey", ProblemCode.HotkeyUnavailable, "Shortcut taken.");
        Check(changes == 1, "repeating a report changes nothing");
        problems.Report("hotkey", ProblemCode.HotkeyUnavailable, "Shortcut still taken.");
        Check(changes == 2 && announced.Count == 1, "an updated problem is not announced again");
        problems.Review();
        Check(announced.Count == 1, "reviewing never repeats an announcement");

        // Sync failures are announced only after six hours, and only once.
        var started = clock.Now;
        problems.Report("sync", ProblemCode.SyncFailing, "Offline.");
        clock.Now = started.AddHours(5);
        problems.Report("sync", ProblemCode.SyncFailing, "Still offline.");
        problems.Review();
        Check(!announced.Contains("sync"), "sync failures wait six hours");
        Check(problems.Current.Single(problem => problem.Key == "sync").Since == started, "a continuing problem keeps its start");
        clock.Now = started.AddHours(6);
        problems.Review();
        problems.Review();
        Check(announced.Count(key => key == "sync") == 1, "a delayed problem is announced once");

        // A cleared problem that comes back is new again.
        problems.Clear("hotkey");
        Check(problems.Current.All(problem => problem.Key != "hotkey"), "clearing removes the problem");
        problems.Report("hotkey", ProblemCode.HotkeyUnavailable, "Shortcut taken.");
        Check(announced.Count(key => key == "hotkey") == 2, "a recurring problem is announced again");

        // Codes outside the notification list stay in the list without a notification.
        problems.Report("quiet", CoreCode.Error, "Minor.");
        problems.Review();
        Check(!announced.Contains("quiet"), "unlisted codes are not announced");

        // Counted problems show the count and are dismissed by the person.
        problems.Tally("skipped", CoreCode.Error, count => $"{count} copies were not saved.");
        problems.Tally("skipped", CoreCode.Error, count => $"{count} copies were not saved.");
        var tally = problems.Current.Single(problem => problem.Key == "skipped");
        Check(tally.Message == "2 copies were not saved." && tally.Action?.Label == "Dismiss", "a tally counts");
        problems.RunAsync(tally).GetAwaiter().GetResult();
        Check(problems.Current.All(problem => problem.Key != "skipped"), "dismissing clears a tally");
        problems.Tally("skipped", CoreCode.Error, count => $"{count} copies were not saved.");
        Check(problems.Current.Single(problem => problem.Key == "skipped").Message == "1 copies were not saved.", "a dismissed tally restarts");

        // The problems of one operation are replaced by its next reply.
        problems.ReportGroup("open", [("storage_unavailable", "Drive E is missing."), ("storage_unavailable", "Backup kept.")]);
        Check(problems.Current.Count(problem => problem.Key.StartsWith("open:")) == 2, "a reply's problems are listed");
        problems.ReportGroup("open", [("storage_unavailable", "Backup kept.")]);
        var open = problems.Current.Where(problem => problem.Key.StartsWith("open:")).ToList();
        Check(open.Count == 1 && open[0].Message == "Backup kept.", "a problem missing from the next reply clears");

        // A failing action stays visible on its problem until the problem changes.
        problems.Report("vault", CoreCode.VaultUnavailable, "Not set up.", new("Set up", () => throw new InvalidOperationException("Hello failed.")));
        problems.RunAsync(problems.Current.Single(problem => problem.Key == "vault")).GetAwaiter().GetResult();
        var vault = problems.Current.Single(problem => problem.Key == "vault");
        Check(vault.Text == "Not set up. Set up failed: Hello failed.", "an action failure is shown");
        problems.RunAsync(new Problem("vault", CoreCode.VaultUnavailable, "Not set up.",
            new("Set up", () => throw new OperationCanceledException()), clock.Now)).GetAwaiter().GetResult();
        Check(problems.Current.Single(problem => problem.Key == "vault").Failure != null, "cancelling leaves the problem as it was");
        problems.Report("vault", CoreCode.VaultUnavailable, "Unavailable.", vault.Action);
        Check(problems.Current.Single(problem => problem.Key == "vault").Failure == null, "a changed problem drops the old failure");
    }
}
