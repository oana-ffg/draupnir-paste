using System.Collections.Generic;
using System.Threading.Tasks;

namespace Draupnir;

// The database owns both paths after the first open. Later open arguments are hints only.
internal sealed record StoragePaths(string Blobs, string? Archive)
{
    internal static async Task<StoragePaths> ReadAsync()
    {
        var reply = await Core.CallAsync(new { op = "storage" });
        return new(reply.GetProperty("blobs").GetString()!, reply.Text("archive") is { Length: > 0 } path ? path : null);
    }

    // Problems that did not stop the switch, such as old files not yet cleaned up. archive null
    // turns the archive off.
    internal static async Task<List<(string Code, string Message)>> ApplyAsync(string blobs, string? archive)
    {
        var reply = await Core.FileWorkAsync(new { op = "paths", blobs, archive });
        return reply.Problems();
    }
}
