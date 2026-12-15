using System.Collections.Generic;
using System.Threading.Tasks;

namespace Draupnir;

// `paths`: switch the image and archive folders (docs/storage.md). Its reply is read only here.
internal static class StoragePaths
{
    // Problems that did not stop the switch, such as old files not yet cleaned up. archive null
    // turns the archive off.
    internal static async Task<List<(string Code, string Message)>> ApplyAsync(string blobs, string? archive)
    {
        var reply = await Core.FileWorkAsync(new { op = "paths", blobs, archive });
        return reply.Problems();
    }
}
