using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class ShelfCommandTests
{
    internal static async Task RunAsync()
    {
        var choice = new UnrestorableChoice("one", "plain", "app#5", 31, 100, 8, 77, false);
        foreach (var other in new[] { choice with { Id = "two" }, choice with { Mode = "original" },
            choice with { Target = "next" }, choice with { Pid = 32 }, choice with { Started = 101 },
            choice with { Generation = 9 }, choice with { Sequence = 78 }, choice with { Concealed = true } })
            Require(other.Consent(choice) == null, "A different paste needs a fresh warning");
        Require(choice.Consent(choice) == 77 && choice.Consent(null) == null, "Only exact repeat gives consent");
        var view = new ShelfView();
        int old = view.Begin();
        Require(!view.Ready, "Loading has no actions");
        view.Complete(old);
        var copy = view.Token;
        int next = view.Begin();
        view.Complete(old);
        Require(!view.Ready && copy.IsCancellationRequested, "Changing query cancels preparation before debounce");
        view.Complete(next);
        Require(view.Ready && !view.Token.IsCancellationRequested, "Only this result can arm the commands");
        Require(!ShelfView.HandlesDelete(true, false) && !ShelfView.HandlesDelete(false, true) &&
            ShelfView.HandlesDelete(false, false), "Held Delete cannot continue onto cards after erasing text");
        Require(!ShelfView.HandlesUndo(true, true) && ShelfView.HandlesUndo(true, false), "The editor gets its own undo");

        var all = Enumerable.Range(0, 100).Select(i => new ShelfItem(i.ToString(), 100 - i, default)).ToList();
        var shelf = new ShelfList();
        shelf.Reset(all.Take(80));
        shelf.Select(52);
        int page = 0;
        Task<List<ShelfItem>> Fetch(object? before) => Task.FromResult(all.Skip(page++ * 40).Take(40).ToList());
        var loaded = await ShelfPages.ReadAsync(Fetch, 80, shelf.Selected, default);
        shelf.Reset(loaded.Items);
        Require(shelf.SelectedId == "52" && page == 2 && !loaded.Exhausted, "Page two selection survives refresh");
        var changed = new[] { all[3] with { Created = 150 }, all[8], all[1] };
        shelf.Reconcile(changed);
        Require(shelf.Items.Select(i => i.Id).SequenceEqual(["1", "3", "8"]) && shelf.Items[1].Created == 150,
            "Removals and metadata reconcile in place without reordering");
    }
}
