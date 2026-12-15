using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class ShelfCommandTests
{
    private static async Task PreviewAsync()
    {
        var raw = new Content("png", "", [1, 2, 3]);
        try { await ShelfView.PreviewAsync(raw, _ => throw new OperationCanceledException()); }
        catch (OperationCanceledException) { Require(raw.Data!.All(b => b == 0), "Cancelled preview must wipe the original image"); }
        raw.Data![0] = 4;
        var preview = await ShelfView.PreviewAsync(raw, _ => Task.FromResult<byte[]?>([5]));
        Require(raw.Data[0] == 0 && preview![0] == 5, "Only the preview survives rendering");
        var cache = new PreviewCache<string>(2);
        int reads = 0;
        bool hidden = false;
        Task<string?> Fetch() { reads++; return Task.FromResult<string?>("pixels"); }
        Task<bool> Private() => Task.FromResult(hidden);
        Task<string?> Read(string id) => cache.ReadAsync(id, Private, Fetch, default);
        Require(await Read("a") == "pixels" && await Read("a") == "pixels" && reads == 1, "Cached decode is reused");
        hidden = true;
        Require(await Read("a") == null, "Reclassification masks cached bytes");
        hidden = false;
        await Read("a");
        await Read("b");
        await Read("c");
        await Read("a");
        Require(reads == 5, "Private and evicted data were discarded");
        try { await cache.ReadAsync("a", () => throw new System.IO.IOException(), Fetch, default); throw new Exception("Stale preview"); }
        catch (System.IO.IOException) { Require(await Read("a") == "pixels" && reads == 6, "Transient failures drop the cache and retry"); }
        using var stop = new System.Threading.CancellationTokenSource();
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = cache.ReadAsync("late", Private, () => pending.Task, stop.Token);
        stop.Cancel();
        pending.SetResult("pixels");
        try { await started; throw new Exception("Late image painted"); }
        catch (OperationCanceledException) { Require(stop.IsCancellationRequested, "Hidden shelf cancelled"); }
    }

    internal static async Task RunAsync()
    {
        var choice = new UnrestorableChoice("one", "plain", "app#5", 31, 100, 8, 77, false, 1);
        foreach (var other in new[] { choice with { Id = "two" }, choice with { Mode = "original" },
            choice with { Target = "next" }, choice with { Pid = 32 }, choice with { Started = 101 },
            choice with { Generation = 9 }, choice with { Sequence = 78 }, choice with { Concealed = true }, choice with { Revision = 2 } })
            Require(other.Consent(choice) == null, "A different paste needs a fresh warning");
        Require(choice.Consent(choice) == 77 && choice.Consent(null) == null, "Only exact repeat gives consent");
        var view = new ShelfView();
        int loads = 0;
        Task Load() { loads++; return Task.CompletedTask; }
        await ShelfView.LoadIfVisibleAsync(false, Load);
        await ShelfView.LoadIfVisibleAsync(true, Load);
        Require(loads == 1, "A late completion cannot start loading a dismissed view");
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

        await PreviewAsync();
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
