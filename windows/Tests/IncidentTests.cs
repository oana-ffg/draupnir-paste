using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class IncidentTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static async Task RunAsync()
    {
        var clock = new Clock();
        var root = Directory.CreateTempSubdirectory("Incidents-");
        try
        {
            var file = new DurableFile(Path.Combine(root.FullName, "incidents.dat"), new AccountTests.Protector());
            var announced = new List<string>();
            Problems Restart()
            {
                var problems = new Problems(clock);
                problems.Announce += problem => announced.Add(problem.Code);
                problems.Attach(file);
                return problems;
            }
            var log = Restart();
            log.ReportGroup("maintain", [(CoreCode.StorageUnavailable, "drive absent")]);
            log.Cleanup("delete", [(CoreCode.StorageUnavailable, "pending removal")]);
            log.Cleanup("paths", [(CoreCode.StorageUnavailable, "pending move")]);
            log.ReportGroup("sync", [(CoreCode.StorageUnavailable, "remote item")]);
            Require(log.Current.Count == 4, "Cleanup cannot replace a full maintenance observation or a sync issue");
            log.ReportGroup("maintain", []);
            Require(log.Current.Single().Message == "remote item", "Full maintenance resolves only maintenance and cleanup");
            log.ReportGroup("sync", []);
            log.Report("tray", CoreCode.Error, "unavailable");
            log = Restart();
            Require(log.Current.Count == 0, "Prior startup faults cannot override this launch’s successful tray check");
            log.Targeting("Synthetic tracker failure");
            Require(log.Current.Single().Action == null, "Unknown agent targeting stays visible while the tracker is unavailable");
            log = Restart();
            log.Targeting(null);
            Require(Restart().Current.Count == 0, "Restored tracking clears the persistent warning");
            log.Report("sync", ProblemCode.SyncFailing, "retry");
            log.Tally("delete", CoreCode.Error, n => n.ToString());
            clock.Now += TimeSpan.FromHours(5);
            log = Restart();
            log.Report("sync", ProblemCode.SyncFailing, "still offline");
            log.Tally("delete", CoreCode.Error, n => n.ToString());
            clock.Now += TimeSpan.FromHours(1);
            log.Review();
            log = Restart();
            log.Review();
            log.Report("sync", CoreCode.Unauthorized, "revoked");
            Require(announced.SequenceEqual([ProblemCode.SyncFailing, CoreCode.Unauthorized]) &&
                log.Current.Single(p => p.Key == "sync").Since == clock.Now, "New code alerts once with its own lifetime across restart");
            var incident = log.Current.Single(p => p.Key == "delete");
            Require(incident.Message == "2", "Prior tally restored");
            await log.RunAsync(incident);
            Require(Restart().Current.All(p => p.Key != "delete"), "Dismissal is durable");
            log.Tally("failed", CoreCode.Error, n => n.ToString());
            log.Tally("failed", CoreCode.StorageUnavailable, n => n.ToString());
            Require(log.Current.Single(p => p.Key == "failed").Message == "1", "Changing a counted failure code starts a new incident");
            log = Restart();
            log.Tally("failed", CoreCode.StorageUnavailable, n => n.ToString());
            Require(log.Current.Single(p => p.Key == "failed").Message == "2", "The first tally for the changed code survives restart");
            bool ran = false;
            log.Report("sync", CoreCode.Unauthorized, "revoked", new("Forget", () => { ran = true; return Task.CompletedTask; }));
            await log.RunAsync(log.Current.Single(p => p.Key == "sync"));
            Require(ran, "A fresh producer reattaches the action");
            File.WriteAllText(file.Current, "[");
            log = Restart();
            log.Report("new", CoreCode.Error, "important");
            log = Restart();
            Require(log.Current.Any(p => p.Key == "new") && Directory.GetFiles(root.FullName, "incidents.dat.kept-damaged-*").Length == 1,
                "Preserve the damaged journal and persist subsequent incidents");
            await log.RunAsync(log.Current.Single(p => p.Key == "incidents-lost"));
            Require(Restart().Current.Single().Key == "new", "Earlier loss can be acknowledged separately");
        }
        finally { root.Delete(true); }
    }
}
