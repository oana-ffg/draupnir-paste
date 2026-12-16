using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

// The drawer's Archive tab against the core (ArchiveClient), in a database of its own.
internal static class ArchiveBridge
{
    internal static async Task RunAsync(string folder)
    {
        string archive = Path.Combine(folder, "archive");
        Directory.CreateDirectory(archive);
        await Core.CallAsync(new
        {
            op = "open", db = Path.Combine(folder, "archive.sqlite"), blobs = folder, archive, device = "Synthetic",
            key = RandomNumberGenerator.GetBytes(32)
        });
        await Core.CallAsync(new { op = "capture", kind = "text", text = "Synthetic archived note", source = "Synthetic", created = 1_600_000_000 });
        await Core.CallAsync(new { op = "capture", kind = "text", text = "Synthetic archived draft", source = "Synthetic", created = 1_600_000_100 });
        await Core.CallAsync(new { op = "retention", days = 1 });
        for (int batch = 0; batch < 50; batch++)
            if (!(await Core.CallAsync(new { op = "maintain", syncEnabled = false })).Flag("more")) break;

        var found = await ArchiveClient.SearchAsync("Synthetic archived", 40, null);
        Require(!found.Disconnected && found.Items.Select(item => item.Row.Text("text")).SequenceEqual(["Synthetic archived draft", "Synthetic archived note"]),
            "Archive search, newest first");
        var first = await ArchiveClient.SearchAsync("Synthetic archived", 1, null);
        var next = await ArchiveClient.SearchAsync("Synthetic archived", 1, new { created = first.Items[0].Created, id = first.Items[0].Id });
        Require(next.Items.Count == 1 && next.Items[0].Id != first.Items[0].Id, "Archive paging");

        string note = found.Items[1].Id, draft = found.Items[0].Id;
        Require(await ArchiveClient.RestoreAsync(note) == "ordinary", "Archive restore class");
        var restored = (await Core.CallAsync(new { op = "list", query = "archived note" })).GetProperty("items");
        Require(restored.GetArrayLength() == 1, "Restored clip back in history");
        Require(restored[0].Text("id") != note && (await ArchiveClient.DeleteAsync(note)).Count == 0 &&
            (await Core.CallAsync(new { op = "list", query = "archived note" })).GetProperty("items").GetArrayLength() == 1,
            "An independently restored clip has its own ID");
        string active = (await Core.CallAsync(new { op = "capture", kind = "text", text = "Synthetic active clip", source = "Synthetic" })).Text("id");
        await Core.CallAsync(new { op = "maintain", syncEnabled = false });
        Require((await ArchiveClient.SearchAsync("Synthetic active", 40, null)).Items.Any(item => item.Id == active) &&
            (await ArchiveClient.DeleteAsync(active)).Count == 0 &&
            (await Core.CallAsync(new { op = "list", query = "Synthetic active" })).GetProperty("items").GetArrayLength() == 0,
            "Delete everywhere removes the matching active ID");
        Require((await ArchiveClient.DeleteAsync(draft)).Count == 0, "Archive delete");
        Require((await ArchiveClient.SearchAsync("archived draft", 40, null)).Items.Count == 0, "Deleted clip still archived");
        Require(await FailureCode(() => ArchiveClient.DeleteAsync(draft)) == CoreCode.NotFound, "Deleting twice");
        Require(await FailureCode(() => ArchiveClient.RestoreAsync(Guid.NewGuid().ToString())) == CoreCode.NotFound, "Restoring an unknown clip");
    }
}
