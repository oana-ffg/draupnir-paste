using Draupnir;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

static void Require(bool predicate, string reason)
{
    if (!predicate) throw new InvalidOperationException(reason);
}

var path = Directory.CreateTempSubdirectory("Draupnir-Bridge-").FullName;
var pair = await Core.CallAsync(new { op = "keypair" });
byte[] privateKey = pair.GetProperty("privateKey").GetBytesFromBase64();
await Core.CallAsync(new
{
    op = "open", db = Path.Combine(path, "db.sqlite"), blobs = path, device = "Synthetic",
    key = RandomNumberGenerator.GetBytes(32), publicKey = pair.GetProperty("publicKey").GetBytesFromBase64()
});
const string input = "**Smørrebrød**";
var saved = await Core.CallAsync(new { op = "capture", kind = "text", text = input, source = "Synthetic" });
string id = saved.Text("id");
var original = await Core.CallAsync(new { op = "get", id, mode = "plain" });
var stripped = await Core.CallAsync(new { op = "get", id, mode = "strip" });
Require(original.GetProperty("item").Text("text") == input, "Literal text changed");
Require(stripped.GetProperty("item").Text("text") == "Smørrebrød", "Markup conversion failed");
await Core.CallAsync(new { op = "edit", id, pinned = true, label = "Synthetic" });
var result = await Core.CallAsync(new { op = "list", board = "Synthetic", query = "mør" });
Require(result.GetProperty("items")[0].Flag("pinned"), "Board query failed");

var generated = await Core.CallAsync(new { op = "generate", length = 22 });
var locked = await Core.AgentAsync("""{"op":"vault"}""");
Require(!JsonSerializer.Deserialize<JsonElement>(locked).Flag("ok"), "Agent accessed vault");
var vault = await Core.CallAsync(new { op = "vault", privateKey });
Require(vault.GetProperty("items")[0].Text("id") == generated.Text("id"), "Wrong deposit");
Require(!vault.GetProperty("items")[0].TryGetProperty("text", out _), "Private preview exposed");
CryptographicOperations.ZeroMemory(privateKey);
var denied = false;
try { await Core.CallAsync(new { op = "vault", privateKey }); }
catch (InvalidOperationException) { denied = true; }
Require(denied, "Wrong key accepted");
Console.WriteLine("C# bridge passed synthetic history, boards, Unicode, paste modes, sealed deposits and privilege separation.");
