using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// The database owns both paths after the first open. Later open arguments are hints only.
internal sealed record StoragePaths(string Blobs, string? Archive)
{
    internal string ImagesText => StorageFolder.Display(Blobs);
    internal string? ArchiveText => Archive == null ? null : StorageFolder.Display(Archive);

    internal bool SameFolders(StoragePaths other) =>
        StorageFolder.Same(Blobs, other.Blobs) && StorageFolder.Same(Archive, other.Archive);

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

internal sealed class StorageReader
{
    private readonly SemaphoreSlim queue = new(1, 1);
    internal bool Known { get; private set; }

    internal async Task<string?> RefreshAsync(Func<Task<StoragePaths>> read, Action<StoragePaths> save)
    {
        await queue.WaitAsync();
        Known = false;
        try
        {
            var paths = await read();
            Known = true;
            save(paths);
            return null;
        }
        catch (Exception ex)
        {
            return (Known ? "Active folders were read, but saving preferences failed. " :
                "The committed folders could not be confirmed. ") + ex.Message;
        }
        finally { queue.Release(); }
    }
}

internal sealed record StorageMove(StoragePaths Before, StoragePaths After)
{
    internal bool ImagesChanged => !StorageFolder.Same(Before.Blobs, After.Blobs);
    internal bool Disabling => Before.Archive != null && After.Archive == null;
    internal bool MayDisable(ArchivePage page) => Disabling && page.Items.Count == 0 && page.Problems.Count == 0;

    internal void Validate(string profile)
    {
        if (After.Archive != null && StorageFolder.Overlap(After.Blobs, After.Archive) ||
            ImagesChanged && (StorageFolder.Overlap(After.Blobs, Before.Blobs) || StorageFolder.Overlap(After.Blobs, profile)) ||
            After.Archive is { } archive && !StorageFolder.Same(Before.Archive, archive) &&
            (StorageFolder.Overlap(archive, profile) || Before.Archive != null && StorageFolder.Overlap(archive, Before.Archive)))
            throw new FormatException("Choose separate folders outside the profile and the current storage folders.");
    }
}
