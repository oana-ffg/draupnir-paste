using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Draupnir;

// A page of archive matches, newest first, and what kept the archive from answering fully.
internal sealed record ArchivePage(List<ShelfItem> Items, List<(string Code, string Message)> Problems)
{
    // The archive drive is unplugged: search still answers from the index, restore waits.
    internal bool Disconnected => Problems.Any(problem => problem.Code == CoreCode.StorageUnavailable);
}

// Every call to the core's archive operations (docs/bridge.md, "Archive").
internal static class ArchiveClient
{
    // Matches in text, labels and image text, paged with `before` like `list`.
    internal static async Task<ArchivePage> SearchAsync(string query, int limit, object? before)
    {
        var reply = await Core.CallAsync(new { op = "archiveSearch", query = query.Length > 0 ? query : null, limit, before });
        return new(reply.GetProperty("items").EnumerateArray().Select(ShelfItem.From).ToList(), reply.Problems());
    }

    // Puts an archived clip back into history. Returns the capture reply's class.
    internal static async Task<string> RestoreAsync(string id) => (await Core.CallAsync(new { op = "archiveRestore", id })).Text("class");

    // Deletes an archived clip for good.
    internal static async Task<List<(string Code, string Message)>> DeleteAsync(string id) =>
        (await Core.CallAsync(new { op = "archiveDelete", id })).Problems();
}
