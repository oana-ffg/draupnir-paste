using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class DeletionTests
{
    internal static async Task RunAsync()
    {
        var first = new TaskCompletionSource<List<(string, string)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<List<(string, string)>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var problems = new Problems(TimeProvider.System);
        var queue = new Deletions(item => item.Id == "a" ? first.Task : second.Task, problems);
        var archive = new Removal("b", "archiveDelete");
        queue.Stage(new("a", "forget"));
        Require(queue.Hidden("a") && queue.Undo()?.Id == "a" && !queue.Hidden("a"), "Vault undo restores exactly the staged item");
        queue.Stage(new("a", "forget"));
        _ = queue.Commit();
        var immediate = queue.Now(archive);
        var quitting = queue.DrainAsync();
        Require(queue.Hidden("a") && queue.Hidden("b") && !quitting.IsCompleted, "All views hide pending commits until acknowledged");
        second.SetResult([(CoreCode.StorageUnavailable, "pending cleanup")]);
        await immediate;
        Require(!queue.Hidden("b") && !quitting.IsCompleted, "Drain includes earlier writes");
        first.SetException(new IOException("storage offline"));
        await quitting;
        Require(!queue.Hidden("a") && problems.Current.Count == 2, "Cleanup and write failures remain visible");
        problems.ReportGroup("maintain", []);
        Require(problems.Current.Single().Key == "deletion-failed",
            "A successful maintenance pass clears pending cleanup without dismissing failed mutations");
        queue.Stage(new("c", "delete"));
        await queue.DrainAsync();
        Require(!queue.Hidden("c") && queue.Undo() == null, "Shutdown commits an outstanding Undo");
        var raw = Enumerable.Range(0, 40).Select(i => new ShelfItem(i.ToString(), i, default)).ToList();
        var loaded = await ShelfPages.ReadAsync(_ => Task.FromResult(raw), 40, null, default);
        queue.Stage(new("39", "delete"));
        Require(!loaded.Exhausted && loaded.Items.Count(item => !queue.Hidden(item.Id)) == 39 && loaded.Before != null,
            "Hiding the last item cannot truncate a full page");
    }
}
