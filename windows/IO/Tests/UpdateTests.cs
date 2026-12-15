using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Pipelines;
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
using Velopack.Locators;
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
            await TestRun.Portable(nameof(Valid), () => Valid(folder));
            await TestRun.Portable(nameof(Tampered), () => Tampered(folder));
            await TestRun.Portable(nameof(Manifests), () => Manifests(folder));
            await TestRun.Portable(nameof(WrongKey), WrongKey);
            await TestRun.Portable(nameof(Missing), () => Missing(folder));
            await TestRun.Portable(nameof(FeedRules), () => FeedRules(folder));
            await TestRun.Portable(nameof(Stalled), () => Stalled(folder));
            await TestRun.Portable(nameof(Staged), () => Staged(folder));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Key()
    {
        var signer = new Signer();
        Check(UpdateTrust.ParseKey(Convert.ToBase64String(signer.PublicKey)) is { Length: 32 }, "the committed key format is read");
        foreach (var text in new[] { null, "", " ", Convert.ToBase64String(new byte[31]), Convert.ToBase64String(signer.PublicKey) + "\n" })
            Check(UpdateTrust.ParseKey(text) == null, $"a missing or malformed key means no key: “{text}”");
        Check(UpdateTrust.Unavailable(null, Installed, portable: false) != null, "a build without a key does not update");
        Check(UpdateTrust.Unavailable(signer.PublicKey, null, portable: false) != null, "a copy that was not installed does not update");
        Check(UpdateTrust.Unavailable(signer.PublicKey, Installed, portable: true) != null, "a portable copy does not update, though it has a version");
        Check(UpdateTrust.Unavailable(signer.PublicKey, Installed, portable: false) == null, "an installed build with a key updates");
    }

    private static async Task Valid(string folder)
    {
        var release = new Release();
        var source = release.Source();
        var offered = (await source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets;
        Check(offered is [{ FileName: Name, Type: VelopackAssetType.Full }] && offered[0].Version == SemanticVersion.Parse("0.2.0"),
            "the signed feed offers the newer full package");
        string path = Path.Combine(folder, Name);
        var progress = new List<int>();
        await source.DownloadReleaseEntry(NullVelopackLogger.Instance, offered[0], path, progress.Add);
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(release.Package) && progress[^1] == 100, "a verified package is kept");
        Check(VelopackAsset.FromNupkgNoChecksum(path) is { PackageId: "Draupnir.Paste" } read && read.Version == offered[0].Version,
            "Velopack reads the test package as the version the feed lists");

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

    // The manifests inside a signed package must name the app and version of its signed feed entry
    // (AR-R3): Velopack installs by them, not by the feed.
    private static async Task Manifests(string folder)
    {
        string path = Path.Combine(folder, "manifest.partial");
        var cases = new (string Reason, byte[] Package)[]
        {
            ("an older version inside", Nupkg("Draupnir.Paste", "0.1.0", "0.1.0")),
            ("an installed manifest with another version", Nupkg("Draupnir.Paste", "0.2.0", "0.1.0")),
            ("another app inside", Nupkg("Other.App", "0.2.0", "0.2.0")),
            ("a version with build metadata", Nupkg("Draupnir.Paste", "0.2.0+other", "0.2.0+other")),
            ("a second manifest", Nupkg("Draupnir.Paste", "0.2.0", "0.2.0", ("Other.App.nuspec", Nuspec("Other.App", "0.1.0")))),
            ("a manifest in a folder", Nupkg("Draupnir.Paste", "0.2.0", "0.2.0", ("lib/app/Other.nuspec", Nuspec("Other.App", "0.1.0")))),
            ("no installed manifest", Nupkg("Draupnir.Paste", "0.2.0", null)),
            ("a second installed manifest in other case", Nupkg("Draupnir.Paste", "0.2.0", "0.2.0", ("lib/app/SQ.version", Nuspec("Draupnir.Paste", "0.1.0")))),
            ("a manifest that needs its DTD", Nupkg("Draupnir.Paste", "0.2.0", "0.2.0", manifest: Nuspec("Draupnir.Paste", "&v;")
                .Replace("<package ", "<!DOCTYPE package [<!ENTITY v \"0.2.0\">]>\n<package "))),
            ("a manifest with two versions", Nupkg("Draupnir.Paste", "0.2.0", "0.2.0",
                manifest: Nuspec("Draupnir.Paste", "0.2.0").Replace("</metadata>", "<version>0.1.0</version></metadata>"))),
            ("not a package", RandomNumberGenerator.GetBytes(4096)),
        };
        foreach (var (reason, package) in cases)
        {
            var release = new Release(package: package);
            var source = release.Source();
            var asset = (await source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets[0];
            await Refused(UpdateCheck.PackageManifest, () => source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }), reason);
            Check(!File.Exists(path), $"{reason}: the download is deleted");
        }
    }

    // A server that sends headers and then nothing never keeps the update check busy (AR-R8).
    private static async Task Stalled(string folder)
    {
        var deadlines = new UpdateDeadlines(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300));
        var release = new Release();
        foreach (var url in new[] { Feed, Feed + ".sig" })
        {
            release.Stalled.Add(url);
            await TimesOut(release.Source(deadlines).GetReleaseFeed(NullVelopackLogger.Instance, null, "win"), $"a stalled {url}");
            release.Stalled.Clear();
        }
        Check((await release.Source(deadlines).GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets.Length == 1, "the next check works");

        string path = Path.Combine(folder, "stalled.partial");
        foreach (var url in new[] { Package, Package + ".sig" })
        {
            var source = release.Source(deadlines);
            var asset = (await source.GetReleaseFeed(NullVelopackLogger.Instance, null, "win")).Assets[0];
            release.Stalled.Add(url);
            await TimesOut(source.DownloadReleaseEntry(NullVelopackLogger.Instance, asset, path, _ => { }), $"a stalled {url}");
            Check(!File.Exists(path), $"a stalled {url}: the download is deleted");
            release.Stalled.Clear();
        }
    }

    // The package Velopack is about to apply must be the one this check downloaded and verified,
    // still unchanged (AR-R11). Velopack reuses a package already in its folder without a request.
    private static async Task Staged(string folder)
    {
        var release = new Release();
        string packages = Directory.CreateDirectory(Path.Combine(folder, "packages")).FullName;
        var locator = new TestVelopackLocator("Draupnir.Paste", "0.1.0", packages, packages, packages, null, "win");
        var source = release.Source();
        var manager = new UpdateManager(source, locator: locator);
        var update = await manager.CheckForUpdatesAsync().Bounded("Velopack update check") ?? throw new Exception("the real Velopack manager found no update");
        await manager.DownloadUpdatesAsync(update).Bounded("Velopack download");
        string package = Path.Combine(packages, Name);
        source.VerifyStaged(update.TargetFullRelease, package);

        // Velopack finds the package in its folder and downloads nothing; this check never verified it.
        var again = release.Source();
        var cached = new UpdateManager(again, locator: locator);
        var offer = await cached.CheckForUpdatesAsync().Bounded("Velopack cached check") ?? throw new Exception("no update offered again");
        int requests = release.Requests;
        await cached.DownloadUpdatesAsync(offer).Bounded("Velopack cached download");
        Check(release.Requests == requests, "Velopack reuses a complete package without a request");
        await Refused(UpdateCheck.PackageSignature, () => Task.Run(() => again.VerifyStaged(offer.TargetFullRelease, package)),
            "a package this check did not download");

        // A package changed after it was verified.
        Check(!File.Exists(package), "a rejected staged package is deleted");
        var changed = (byte[])release.Package.Clone();
        changed[^1] ^= 1;
        File.WriteAllBytes(package, changed);
        await Refused(UpdateCheck.PackageHash, () => Task.Run(() => source.VerifyStaged(update.TargetFullRelease, package)), "a package changed after verification");
        Check(!File.Exists(package), "a corrupt staged package is deleted");

        // A directory cannot be cleaned up as a file. Both failures must reach the caller.
        try { again.VerifyStaged(offer.TargetFullRelease, packages); throw new Exception("Staged cleanup failure missing"); }
        catch (AggregateException ex)
        {
            Check(ex.InnerExceptions is [UpdateRejectedException, IOException or UnauthorizedAccessException] && Directory.Exists(packages),
                "cleanup preserves the original rejection and never removes a directory");
        }
    }

    private static async Task TimesOut(Task operation, string reason)
    {
        try { await operation.Bounded(); }
        catch (TimeoutException) { return; }
        throw new Exception($"{reason}: finished without timing out");
    }

    private static async Task WrongKey()
    {
        var release = new Release();
        var source = new SignedUpdateSource(new Signer().PublicKey, Installed, new HttpClient(release), UpdateDeadlines.Default);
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
        try { await operation().Bounded(); }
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

    // A package laid out as vpk packs it: OPC parts, the manifest at the root, the app under lib/app
    // with the manifest again as sq.version. installed null leaves sq.version out.
    private static byte[] Nupkg(string id, string version, string? installed, (string Name, string Text)? extra = null, string? manifest = null)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create))
        {
            void Add(string name, byte[] data)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(data);
            }
            Add("Draupnir.Paste.nuspec", Encoding.UTF8.GetBytes(manifest ?? Nuspec(id, version)));
            Add("[Content_Types].xml", Encoding.UTF8.GetBytes("""
                <?xml version="1.0" encoding="utf-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
                  <Default Extension="nuspec" ContentType="application/octet" />
                  <Default Extension="exe" ContentType="application/octet" />
                  <Default Extension="version" ContentType="application/octet" />
                </Types>
                """));
            Add("_rels/.rels", Encoding.UTF8.GetBytes("""
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/Draupnir.Paste.nuspec" Id="R1" />
                </Relationships>
                """));
            Add("lib/app/Draupnir.Paste.exe", RandomNumberGenerator.GetBytes(4096));
            if (installed != null) Add("lib/app/sq.version", Encoding.UTF8.GetBytes(Nuspec(id, installed)));
            if (extra is var (name, text)) Add(name, Encoding.UTF8.GetBytes(text));
        }
        return buffer.ToArray();
    }

    // vpk's manifest template.
    private static string Nuspec(string id, string version) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
        <metadata>
        <id>{id}</id>
        <title>Draupnir Paste</title>
        <description>Draupnir Paste</description>
        <authors>{id}</authors>
        <version>{version}</version>
        <channel>win</channel>
        <mainExe>Draupnir.Paste.exe</mainExe>
        <os>win</os>
        <rid>win-x64</rid>
        </metadata>
        </package>
        """;

    // A signed release on a fake GitHub: unknown addresses answer 404, stalled ones send headers
    // and then nothing.
    private sealed class Release : HttpMessageHandler
    {
        internal readonly Signer Signer = new();
        internal readonly Dictionary<string, byte[]> Files = [];
        internal readonly HashSet<string> Stalled = [];
        internal readonly byte[] Package;
        internal int Requests;

        internal Release(string version = "0.2.0", byte[]? package = null)
        {
            Package = package ?? Nupkg("Draupnir.Paste", "0.2.0", "0.2.0");
            Files[UpdateTests.Package] = Package;
            Files[UpdateTests.Package + ".sig"] = Signer.Sign(Package);
            Publish(Asset(Package, version, Name));
        }

        internal SignedUpdateSource Source(UpdateDeadlines? deadlines = null) =>
            new(Signer.PublicKey, Installed, new HttpClient(this, disposeHandler: false), deadlines ?? UpdateDeadlines.Default);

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

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Interlocked.Increment(ref Requests);
            string url = request.RequestUri!.AbsoluteUri;
            // A pipe nobody writes to: reads wait until they are cancelled.
            return Task.FromResult(Stalled.Contains(url) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Pipe().Reader.AsStream()) }
                : Files.TryGetValue(url, out var body) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

}
