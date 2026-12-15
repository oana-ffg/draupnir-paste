using Draupnir;
using Draupnir.Bridge;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

// A 1×1 PNG, valid as an image and as a thumbnail.
byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
const string Secret = "-----BEGIN PRIVATE KEY-----\nMIIsynthetic\n-----END PRIVATE KEY-----";

// Each suite runs in a process of its own, because the core opens one database per process.
// Without arguments all run, and their temporary folder is removed once they have exited.
switch (args)
{
    case []:
        await SessionTests.RunAsync();
        await IncidentTests.RunAsync();
        await ShelfCommandTests.RunAsync();
        await DeletionTests.RunAsync();
        await RecoveryTests.RunAsync();
        ShortcutTests.Run();
        await AccountTests.RunAsync();
        return await RunSuitesAsync();
    case ["archive", var archiveFolder]:
        await ArchiveBridge.RunAsync(archiveFolder);
        Console.WriteLine("C# bridge passed archive search, paging, restore and delete.");
        return 0;
    case ["keys", var keysFolder]:
        await KeysBridge.RunAsync(keysFolder);
        Console.WriteLine("C# bridge passed key copies against the vault binding.");
        return 0;
    case ["history", _]:
        break;
    default:
        Console.Error.WriteLine("Usage: Bridge [history|archive|keys <empty folder>]");
        return 2;
}

static async Task<int> RunSuitesAsync()
{
    string root = Directory.CreateTempSubdirectory("Draupnir-Bridge-").FullName;
    try
    {
        int failed = 0;
        foreach (var suite in new[] { "history", "archive", "keys" })
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, suite)).FullName;
            string self = Environment.ProcessPath ?? throw new InvalidOperationException("The test's own path is unknown.");
            var start = new ProcessStartInfo(self);
            if (Path.GetFileNameWithoutExtension(self) == "dotnet") start.ArgumentList.Add(typeof(Checks).Assembly.Location);
            start.ArgumentList.Add(suite);
            start.ArgumentList.Add(folder);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("The " + suite + " suite did not start.");
            await child.WaitForExitAsync();
            if (child.ExitCode != 0) failed++;
        }
        return failed == 0 ? 0 : 1;
    }
    finally { Directory.Delete(root, recursive: true); }
}

string path = args[1];
var pair = await Core.CallAsync(new { op = "keypair" });
byte[] source = pair.GetProperty("privateKey").GetBytesFromBase64();
using var key = VaultKey.Take(source);
Require(source.All(value => value == 0), "VaultKey.Take left the decrypted key behind");
var opened = await Core.CallAsync(new
{
    op = "open", db = Path.Combine(path, "db.sqlite"), blobs = path, device = "Synthetic",
    key = RandomNumberGenerator.GetBytes(32), publicKey = pair.GetProperty("publicKey").GetBytesFromBase64()
});
Require(opened.Text("vault") == "ready", "Vault not bound at open");

// Ordinary history, paste modes and boards.
const string input = "**Smørrebrød**";
var saved = await Core.CallAsync(new { op = "capture", kind = "text", text = input, source = "Synthetic" });
Require(saved.Text("class") == "ordinary", "Ordinary text misclassified");
string id = saved.Text("id");
var repeat = await Core.CallAsync(new { op = "capture", kind = "text", text = input, source = "Synthetic" });
Require(repeat.Flag("duplicate") && repeat.Text("id") == id, "Repeat copy not merged");
var original = await Core.CallAsync(new { op = "get", id, mode = "plain" });
var stripped = await Core.CallAsync(new { op = "get", id, mode = "strip" });
Require(original.GetProperty("item").Text("text") == input, "Literal text changed");
Require(stripped.GetProperty("item").Text("text") == "Smørrebrød", "Markup conversion failed");
await Core.CallAsync(new { op = "edit", id, pinned = true, label = "Synthetic" });
var result = await Core.CallAsync(new { op = "list", label = "Synthetic", query = "mør" });
Require(result.GetProperty("items")[0].Flag("pinned"), "Board query failed");
// New prefill: typed text saved straight onto a board, pinned.
var prefill = await Core.CallAsync(new { op = "capture", kind = "text", text = "Synthetic prefill", source = "Draupnir", label = "Synthetic", pinned = true });
Require(prefill.Text("class") == "ordinary" && (await Core.CallAsync(new { op = "list", label = "Synthetic", query = "prefill" })).GetProperty("items")[0].Flag("pinned"),
    "Prefill on a board");
Require(await FailureCode(() => Core.CallAsync(new { op = "get", id = Guid.NewGuid().ToString() })) == CoreCode.NotFound, "Missing clip code");
Require(await FailureCode(() => Core.CallAsync(new { op = "nonsense" })) == CoreCode.Invalid, "Unknown operation code");

// A label that spells a built-in board is an independent, exact filter.
await Core.CallAsync(new { op = "edit", id, pinned = false, label = "private" });
var custom = await Core.CallAsync(new { op = "list", board = "all", label = "private" });
Require(custom.GetProperty("items").EnumerateArray().Single().Text("id") == id, "Built-in label collision");

// Private clips: masked by the shell, on their own board, hidden from searches, declassified on request.
var possible = await Core.CallAsync(new { op = "capture", kind = "text", text = "Sommer2024!", source = "Synthetic" });
Require(possible.Text("class") == "private", "Possible secret not private");
string privateId = possible.Text("id");
var all = (await Core.CallAsync(new { op = "list" })).GetProperty("items").EnumerateArray().ToList();
Require(all.Any(row => row.Text("id") == privateId && row.Flag("private")), "Private clip missing from unfiltered history");
var board = (await Core.CallAsync(new { op = "list", board = "private" })).GetProperty("items");
Require(board.GetArrayLength() == 1 && board[0].Text("id") == privateId, "Private board");
var searched = (await Core.CallAsync(new { op = "list", query = "Sommer" })).GetProperty("items").EnumerateArray();
Require(searched.All(row => row.Text("id") != privateId), "Search exposed a private clip");
await Core.CallAsync(new { op = "declassify", id = privateId });
var declassified = (await Core.CallAsync(new { op = "list", query = "Sommer" })).GetProperty("items");
Require(declassified.GetArrayLength() == 1 && !declassified[0].Flag("private"), "Declassify");

// Secrets go to the vault, which the shell reads through draupnir_vault with a pinned key.
var secret = await Core.CallAsync(new { op = "capture", kind = "text", text = Secret, source = "Synthetic" });
Require(secret.Text("class") == "secret", "Secret not vaulted");
var moved = await Core.CallAsync(new { op = "capture", kind = "text", text = "QFXgNnV9ghYO3P", source = "Synthetic" });
Require(moved.Text("class") == "private", "Second possible secret not private");
string movedId = (await Core.CallAsync(new { op = "vaultMove", id = moved.Text("id") })).Text("id");
var generated = await Core.CallAsync(new { op = "generate", length = 22 });
var vault = (await Core.VaultAsync("vault", "", key)).GetProperty("items").EnumerateArray().ToList();
var vaultIds = vault.Select(row => row.Text("id")).ToHashSet();
Require(vaultIds.SetEquals([secret.Text("id"), movedId, generated.Text("id")]), "Vault listing");
Require(vault.All(row => !row.TryGetProperty("text", out _)), "Vault listing exposed text");
var revealed = await Core.VaultAsync("reveal", secret.Text("id"), key);
Require(revealed.GetProperty("item").Text("text") == Secret, "Reveal");
Require((await Core.CallAsync(new { op = "vaultSummary" })).Number("count") == 3, "Vault summary");
var locked = await Core.AgentAsync("""{"op":"vault"}""");
Require(!JsonSerializer.Deserialize<JsonElement>(locked).Flag("ok"), "Agent accessed vault");
using (var wrong = VaultKey.Take(new byte[32]))
    Require(await FailureCode(() => Core.VaultAsync("vault", "", wrong)) == CoreCode.Unauthorized, "Wrong key accepted");

// Resetting binds a new key and deletes every entry.
var (replacement, _) = await Core.KeypairAsync();
using (replacement)
{
    Require(await FailureCode(() => Core.VaultAsync("vaultReset", "stale", replacement)) == CoreCode.Invalid, "Invalid reset proof accepted");
    Require((await Core.CallAsync(new { op = "vaultSummary" })).Number("count") == 3, "Failed reset lost entries");
    await Core.ResetVaultAsync(3, replacement);
    await Core.VaultAsync("vault", "", replacement);
}
Require((await Core.CallAsync(new { op = "vaultSummary" })).Number("count") == 0, "Vault reset kept entries");
Require(await FailureCode(() => Core.VaultAsync("vault", "", key)) == CoreCode.Unauthorized, "Old key still opens the vault");

// Thumbnails stored with a capture, and generated later for clips without one.
var image = await Core.CallAsync(new { op = "capture", kind = "png", data = png, thumb = png, source = "Synthetic" });
Require((await Core.CallAsync(new { op = "thumbnail", id = image.Text("id") })).GetProperty("data").GetBytesFromBase64().SequenceEqual(png), "Thumbnail");
var bare = await Core.CallAsync(new { op = "capture", kind = "png", data = png.Append((byte)0).ToArray(), source = "Synthetic" });
Require(await FailureCode(() => Core.CallAsync(new { op = "thumbnail", id = bare.Text("id") })) == CoreCode.NotFound, "Missing thumbnail code");
await Core.CallAsync(new { op = "setThumbnail", id = bare.Text("id"), data = png });
var images = (await Core.CallAsync(new { op = "list", query = "" })).GetProperty("items").EnumerateArray();
Require(images.Where(row => row.Text("kind") == "png").All(row => row.Flag("thumb")), "Thumbnail flag");

// An image whose text could not be read is kept private until the person says otherwise.
var unread = await Core.CallAsync(new { op = "capture", kind = "png", data = png.Append((byte)1).ToArray(), thumb = png, source = "Synthetic", @private = true });
Require(unread.Text("class") == "private", "Unread image not private");
Require((await Core.CallAsync(new { op = "list", board = "private" })).GetProperty("items").EnumerateArray().Any(row => row.Text("id") == unread.Text("id")),
    "Unread image missing from the private board");

Require((await Core.CallAsync(new { op = "privacy", id = unread.Text("id") })).Flag("private") &&
    (await Core.CallAsync(new { op = "thumbnail", id = unread.Text("id") })).Flag("private"), "Private thumbnail disclosure");
Require(custom.GetProperty("items")[0].Flag("grantable") &&
    !images.Single(row => row.Text("id") == image.Text("id")).Flag("grantable"), "Authoritative grant eligibility");

// Send to agent: offered only where the core grants, and Revoke agent access.
await Core.CallAsync(new { op = "grant", id });
Require(await FailureCode(() => Core.CallAsync(new { op = "grant", id = image.Text("id") })) == CoreCode.Refused,
    "An image was shared with agents");
Require(await FailureCode(() => Core.CallAsync(new { op = "grant", id = unread.Text("id") })) == CoreCode.Refused,
    "A private clip was shared with agents");
await Core.CallAsync(new { op = "revokeGrants" });
var auditRows = (await Core.CallAsync(new { op = "audit" })).GetProperty("items").EnumerateArray();
Require(ShelfItem.Activity(auditRows, false).Any(item => item.Row.Text("op") == "revokeGrants" && item.Row.Text("outcome") == "ok"),
    "Grant revocation is visible in Activity");

// Keyset paging returns every clip once.
for (int i = 0; i < 45; i++)
    await Core.CallAsync(new { op = "capture", kind = "text", text = $"Synthetic page item {i}", source = "Synthetic", created = 1_700_000_000 + i });
var seen = new List<string>();
object? before = null;
while (true)
{
    var page = (await Core.CallAsync(new { op = "list", limit = 40, before })).GetProperty("items").EnumerateArray().ToList();
    seen.AddRange(page.Select(row => row.Text("id")));
    if (page.Count < 40) break;
    before = new { created = page[^1].Number("created"), id = page[^1].Text("id") };
}
Require(seen.Count == seen.Distinct().Count() && seen.Count >= 45, "Keyset paging");

// Settings › Storage: images move to a new folder and stay readable.
string imageFolder = Path.Combine(path, "images");
Directory.CreateDirectory(imageFolder);
// Windows temporary paths can have 8.3 components. Exercise an alias on Unix even when TMPDIR
// has none. A marker created after the move proves both names reach the same directory.
string selected = OperatingSystem.IsWindows() ? imageFolder :
    Directory.CreateSymbolicLink(Path.Combine(path, "image-link"), imageFolder).FullName;
Require((await StoragePaths.ApplyAsync(selected, null)).Count == 0, "Moving the image folder reported problems");
var committed = await StoragePaths.ReadAsync();
string marker = Guid.NewGuid().ToString("N");
File.WriteAllText(Path.Combine(selected, marker), marker);
Require(committed.Archive == null && File.ReadAllText(Path.Combine(committed.Blobs, marker)) == marker &&
    File.Exists(Path.Combine(committed.Blobs, image.Text("id"))) &&
    !File.GetAttributes(committed.Blobs).HasFlag(FileAttributes.ReparsePoint), "Committed storage was not read back");
if (OperatingSystem.IsWindows())
    Require(StorageFolder.Same(StorageFolder.FinalPath(selected), committed.Blobs),
        "The Windows directory handle and core identify the same destination");
Require((await StoragePaths.ApplyAsync(committed.Blobs, null)).Count == 0 && await StoragePaths.ReadAsync() == committed,
    "Committed names must round-trip unchanged");
Require((await Core.CallAsync(new { op = "get", id = image.Text("id") })).GetProperty("item").GetProperty("data").GetBytesFromBase64().SequenceEqual(png),
    "An image was unreadable after the move");

await Core.CallAsync(new { op = "retention", days = 0 });
try
{
    await Core.CallAsync(new { op = "retention", expectedDays = 30, days = 60 });
    throw new Exception("Stale retention was written.");
}
catch (CoreException ex) when (ex.Code == "stale")
{
    Require(ex.CurrentDays == 0 && (await Core.CallAsync(new { op = "retention" })).Number("days") == 0,
        "Stale retention must surface the committed value");
}

// Maintenance as the shell calls it hourly, and the local unbind behind "Forget pairing".
var maintained = await Core.CallAsync(new { op = "maintain", syncEnabled = false });
Require(maintained.GetProperty("problems").ValueKind == JsonValueKind.Array &&
    maintained.GetProperty("more").ValueKind is JsonValueKind.True or JsonValueKind.False, "Maintain reply shape");
Require(await FailureCode(() => Core.CallAsync(new { op = "maintain" })) == CoreCode.Invalid, "Maintain requires syncEnabled");
await Core.SyncAsync(new { op = "forgetAccount" });
Console.WriteLine("C# bridge passed history, classes, private clips, prefills, the native vault entry point, thumbnails, " +
    "agent grants, paging, storage folders, maintenance, forgetting the account and failure codes.");
return 0;
