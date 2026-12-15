using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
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
    internal static async Task<List<(string Code, string Message)>> ApplyAsync(string blobs, string? archive, CancellationToken token = default)
    {
        var reply = await Core.FileWorkAsync(new { op = "paths", blobs, archive }, token);
        return reply.Problems();
    }
}

internal sealed record StorageMove(StoragePaths Before, StoragePaths After)
{
    internal bool ImagesChanged => !Same(Before.Blobs, After.Blobs);
    internal bool Disabling => Before.Archive != null && After.Archive == null;
    internal bool MayDisable(ArchivePage page) => Disabling && page.Items.Count == 0 && page.Problems.Count == 0;

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool Overlap(string left, string right)
    {
        static string Folder(string path) => Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        return Folder(left).StartsWith(Folder(right), StringComparison.OrdinalIgnoreCase) ||
               Folder(right).StartsWith(Folder(left), StringComparison.OrdinalIgnoreCase);
    }

    internal void Validate(string profile)
    {
        if (After.Archive != null && Overlap(After.Blobs, After.Archive) ||
            ImagesChanged && (Overlap(After.Blobs, Before.Blobs) || Overlap(After.Blobs, profile)) ||
            After.Archive is { } archive && !Same(Before.Archive, archive) &&
            (Overlap(archive, profile) || Before.Archive != null && Overlap(archive, Before.Archive)))
            throw new FormatException("Choose separate folders outside the profile and the current storage folders.");
    }
}
