using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Velopack;
using Velopack.Logging;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// Signed Windows updates against a fake GitHub Releases, with a throwaway key made here.
internal static class UpdateTests
{
    private const string Releases = "https://github.com/oana-ffg/draupnir-paste/releases/";
    private const string Feed = Releases + "latest/download/releases.win.json";
    private const string Name = "Draupnir.Paste-0.2.0-full.nupkg";
    private const string Package = Releases + "download/v0.2.0/" + Name;
    private static readonly SemanticVersion Installed = SemanticVersion.Parse("0.1.0");

    internal static async Task RunAsync()
    {
        string folder = Directory.CreateTempSubdirectory("Draupnir-Updates-").FullName;
        try
        {
            Key();
            await Valid(folder);
            await Tampered(folder);
            await WrongKey();
            await Missing(folder);
            await FeedRules(folder);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Key()
    {
        var signer = new Signer();
        Check(UpdateTrust.ParseKey(Convert.ToBase64String(signer.PublicKey)) is { Length: 32 }, "the committed key format is read");
        foreach (var text in new[] { null, "", " ", Convert.ToBase64String(new byte[31]), Convert.ToBase64String(signer.PublicKey) + "\n" })
            Check(UpdateTrust.ParseKey(text) == null, $"a missing or malformed key means no key: “{text}”");
        Check(UpdateTrust.Unavailable(null, Installed) != null, "a build without a key does not update");
        Check(UpdateTrust.Unavailable(signer.PublicKey, null) != null, "a copy that was not installed does not update");
        Check(UpdateTrust.Unavailable(signer.PublicKey, Installed) == null, "an installed build with a key updates");
    }

    private static async Task Valid(string folder)
    {
        var release = new Release();
        var source = release.Source();
        var offered = (await source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets;
        Check(offered is [{ FileName: Name, Type: VelopackAssetType.Full }] && offered[0].Version == SemanticVersion.Parse("0.2.0"),
            "the signed feed offers the newer full package");
        string path = Path.Combine(folder, "valid.partial");
        var progress = new List<int>();
        await source.DownloadReleaseEntry(NullVelopackLogger.Instance, offered[0], path, progress.Add);
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(release.Package) && progress[^1] == 100, "a verified package is kept");

        Check((await new Release(version: "0.1.0").Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets.Length == 0,
            "the installed version is not offered again");
    }

    private static async Task Tampered(string folder)
    {
        var release = new Release();
        release.Files[Feed] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(release.Files[Feed]).Replace("0.2.0", "0.2.1"));
        await Refused(UpdateCheck.FeedSignature, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), "a tampered feed");

        release = new Release();
        var source = release.Source();
        var asset = (await source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets[0];
        string path = Path.Combine(folder, "tampered.partial");
        var changed = (byte[])release.Package.Clone();
        changed[100] ^= 1;
        release.Files[Package] = changed;
        await Refused(UpdateCheck.PackageHash, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }), "a tampered package");
        Check(!File.Exists(path), "a rejected download is deleted");

        release.Files[Package] = [.. release.Package, 0];
        await Refused(UpdateCheck.PackageSize, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }), "a longer package");
        Check(!File.Exists(path), "an oversized download is deleted");
        release.Files[Package] = release.Package[..^1];
        await Refused(UpdateCheck.PackageSize, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }), "a shorter package");

        // The feed is genuine, but the package signature is by another key.
        release.Files[Package] = release.Package;
        release.Files[Package + ".sig"] = new Signer().Sign(release.Package);
        await Refused(UpdateCheck.PackageSignature, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }),
            "a package signed by another key");
        Check(!File.Exists(path), "a package with a bad signature is deleted");

        await Refused(UpdateCheck.Feed, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset with { Size = 1 }, path, _ => { }),
            "a package the feed did not offer");
    }

    private static async Task WrongKey()
    {
        var release = new Release();
        var source = new SignedUpdateSource(new Signer().PublicKey, Installed, new HttpClient(release));
        await Refused(UpdateCheck.FeedSignature, () => source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), "another key");
    }

    private static async Task Missing(string folder)
    {
        var release = new Release();
        release.Files.Remove(Feed + ".sig");
        await Refused(UpdateCheck.FeedSignature, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), "an unsigned feed");

        foreach (var signature in new[] { "", "\n", "AAAA\n" })
        {
            release.Files[Feed + ".sig"] = Encoding.ASCII.GetBytes(signature);
            await Refused(UpdateCheck.FeedSignature, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"),
                $"a malformed feed signature “{signature}”");
        }
        var good = release.Signer.Sign(release.Files[Feed]);
        release.Files[Feed + ".sig"] = [.. good, (byte)'\n'];
        await Refused(UpdateCheck.FeedSignature, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"),
            "a signature file with an extra line");
        release.Files[Feed + ".sig"] = good[..^1];
        Check((await release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets.Length == 1,
            "a signature without the final newline is accepted");

        release = new Release();
        var source = release.Source();
        var asset = (await source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets[0];
        release.Files.Remove(Package + ".sig");
        string path = Path.Combine(folder, "unsigned.partial");
        await Refused(UpdateCheck.PackageSignature, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }),
            "an unsigned package");
        Check(!File.Exists(path), "an unsigned package is deleted");
    }

    private static async Task FeedRules(string folder)
    {
        // Only this app's full packages count; the newest one above the installed version wins.
        var release = new Release();
        var newer = Release.Asset(release.Package, "0.3.0", "Draupnir.Paste-0.3.0-full.nupkg");
        var other = Release.Asset(release.Package, "9.0.0", "Other-9.0.0-full.nupkg");
        other["PackageId"] = "Other";
        var delta = Release.Asset(release.Package, "9.0.0", "Draupnir.Paste-9.0.0-delta.nupkg");
        delta["Type"] = "Delta";
        release.Publish(release.Asset(), newer, other, delta);
        var offered = (await release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets;
        Check(offered is [{ FileName: "Draupnir.Paste-0.3.0-full.nupkg" }], "the newest full package of this app is offered");

        var malformed = new List<(string Field, object? Value)>
        {
            ("Version", "0.2.0+build"), ("Version", "v0.2.0"), ("Version", "0.2"), ("Version", 2),
            ("FileName", "../Draupnir.Paste-0.2.0-full.nupkg"), ("FileName", "folder\\package.nupkg"), ("FileName", "package.zip"), ("FileName", ".nupkg"),
            ("SHA256", "00"), ("SHA256", new string('g', 64)), ("SHA1", "00"),
            ("Size", 0), ("Size", -1), ("Size", UpdateTrust.MaxPackageSize + 1), ("Size", "4096"), ("Size", 1.5)
        };
        foreach (var (field, value) in malformed)
        {
            var asset = release.Asset();
            asset[field] = value;
            release.Publish(asset);
            await Refused(UpdateCheck.Feed, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), $"{field} = {value}");
        }
        foreach (var field in new[] { "Version", "FileName", "SHA256", "Size", "Type" })
        {
            var asset = release.Asset();
            asset.Remove(field);
            release.Publish(asset);
            await Refused(UpdateCheck.Feed, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), $"no {field}");
        }
        release.Publish(release.Asset(), release.Asset());
        await Refused(UpdateCheck.Feed, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), "a version listed twice");
        foreach (var feed in new[] { "[]", "{}", """{"Assets":{}}""", """{"Assets":[1]}""", "{\"Assets\":[] ", """{"Assets":[],"Assets":[]}""" })
        {
            release.SignFeed(Encoding.UTF8.GetBytes(feed));
            await Refused(UpdateCheck.Feed, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), $"feed {feed}");
        }
        release.SignFeed(new byte[1024 * 1024 + 1]);
        await Refused(UpdateCheck.Feed, () => release.Source().GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), "an oversized feed");
    }

    private static async Task Refused(UpdateCheck check, Func<Task> operation, string reason)
    {
        try { await operation(); }
        catch (UpdateRejectedException ex)
        {
            Check(ex.Check == check, $"{reason}: failed {ex.Check} instead of {check}");
            return;
        }
        throw new Exception($"{reason}: was accepted");
    }

    private sealed class Signer
    {
        private readonly Ed25519PrivateKeyParameters key = new(new SecureRandom());
        internal byte[] PublicKey => key.GeneratePublicKey().GetEncoded();

        // A .sig file as release.py writes it: Base64 of the signature, then a newline.
        internal byte[] Sign(byte[] data)
        {
            var signer = new Ed25519Signer();
            signer.Init(true, key);
            signer.BlockUpdate(data, 0, data.Length);
            return Encoding.ASCII.GetBytes(Convert.ToBase64String(signer.GenerateSignature()) + "\n");
        }
    }

    // A signed release on a fake GitHub: unknown addresses answer 404.
    private sealed class Release : HttpMessageHandler
    {
        internal readonly Signer Signer = new();
        internal readonly Dictionary<string, byte[]> Files = [];
        internal readonly byte[] Package = RandomNumberGenerator.GetBytes(4096);

        internal Release(string version = "0.2.0")
        {
            Files[UpdateTests.Package] = Package;
            Files[UpdateTests.Package + ".sig"] = Signer.Sign(Package);
            Publish(Asset(Package, version, Name));
        }

        internal SignedUpdateSource Source() => new(Signer.PublicKey, Installed, new HttpClient(this, disposeHandler: false));

        internal Dictionary<string, object?> Asset() => Asset(Package, "0.2.0", Name);

        // An entry as vpk writes it.
        internal static Dictionary<string, object?> Asset(byte[] package, string version, string name) => new()
        {
            ["PackageId"] = "Draupnir.Paste", ["Version"] = version, ["Type"] = "Full", ["FileName"] = name,
            ["SHA1"] = Convert.ToHexString(SHA1.HashData(package)), ["SHA256"] = Convert.ToHexString(SHA256.HashData(package)),
            ["Size"] = package.Length, ["NotesMarkdown"] = "", ["NotesHTML"] = ""
        };

        internal void Publish(params Dictionary<string, object?>[] assets) => SignFeed(JsonSerializer.SerializeToUtf8Bytes(new { Assets = assets }));

        internal void SignFeed(byte[] feed)
        {
            Files[Feed] = feed;
            Files[Feed + ".sig"] = Signer.Sign(feed);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(Files.TryGetValue(request.RequestUri!.AbsoluteUri, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
