using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Draupnir;

internal sealed record Removal(string Id, string Operation)
{
    internal async Task<List<(string Code, string Message)>> ApplyAsync() =>
        Operation == "archiveDelete" ? await ArchiveClient.DeleteAsync(Id).ConfigureAwait(false) :
        (await Core.CallAsync(new { op = Operation, id = Id }).ConfigureAwait(false)).Problems();
}

// Undo belongs to the dispatcher. Writes finish without pumping WPF, so shutdown
// can wait until every ID has either committed or recorded a durable problem.
internal sealed class Deletions(Func<Removal, Task<List<(string Code, string Message)>>> apply, Problems problems)
{
    private readonly Dictionary<string, Task<bool>> writes = [];
    internal Removal? Pending { get; private set; }

    internal bool Hidden(string id)
    {
        lock (writes) return Pending?.Id == id || writes.ContainsKey(id);
    }

    internal void Stage(Removal item)
    {
        if (Pending != null || Hidden(item.Id)) throw new InvalidOperationException("A deletion is already pending.");
        Pending = item;
    }

    internal Removal? Undo()
    {
        var item = Pending;
        Pending = null;
        return item;
    }

    internal Task<bool> Commit() => Undo() is { } item ? Now(item) : Task.FromResult(true);

    internal Task<bool> Now(Removal item)
    {
        lock (writes)
        {
            if (Hidden(item.Id)) throw new InvalidOperationException("This item is already being deleted.");
            // Register before the worker can retire the ID, even on synchronous failure.
            return writes[item.Id] = Task.Run(async () =>
            {
                try
                {
                    problems.Cleanup(item.Operation, await apply(item).ConfigureAwait(false));
                    return true;
                }
                catch (CoreException ex) when (item.Operation == "delete" && ex.Code == CoreCode.NotFound)
                {
                    // Expiry or a peer can remove history during Undo.
                    // Refresh normally. Only archiveDelete may purge an archive.
                    return true;
                }
                catch (Exception ex)
                {
                    problems.Tally("deletion-failed", ex is CoreException core ? core.Code : CoreCode.Error,
                        count => $"{count} deletion(s) could not be confirmed. Check the history. " + ex.Message);
                    return false;
                }
                finally { lock (writes) writes.Remove(item.Id); }
            });
        }
    }

    internal Task DrainAsync()
    {
        _ = Commit();
        lock (writes) return Task.WhenAll(writes.Values.ToArray());
    }
}
