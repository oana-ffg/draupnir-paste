using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Org.BouncyCastle.Crypto.Parameters;
using Velopack;

namespace Draupnir;

// The checks a Windows update must pass, in order (docs/releases.md, "Update trust").
internal enum UpdateCheck { FeedSignature, Feed, PackageSize, PackageHash, PackageSignature, PackageManifest }

// An update failed one of the checks. Message names what failed, for the problems list.
internal sealed class UpdateRejectedException(UpdateCheck check, string message) : Exception(message)
{
    internal UpdateCheck Check { get; } = check;
}

// Verifies update feeds and packages against the Ed25519 key compiled into this build.
internal static partial class UpdateTrust
{
    internal const string PackageId = "Draupnir.Paste";
    // Far above a real package; bounds what a signed but faulty feed can make the app download.
    internal const long MaxPackageSize = 512L * 1024 * 1024;
    // vpk's manifests are under 4 KiB.
    private const int MaxManifest = 64 * 1024;
    // Where vpk puts the manifest again for the installed app; Velopack reads the version from it.
    private const string InstalledManifest = "lib/app/sq.version";

    // The key from the csproj's UpdatePublicKey metadata, or null when the build has none.
    internal static byte[]? EmbeddedKey => ParseKey(typeof(UpdateTrust).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "UpdatePublicKey")?.Value);

    // Standard padded Base64 of exactly 32 bytes, as Sparkle's generate_keys -p prints it.
    internal static byte[]? ParseKey(string? text) => text != null && KeyText().IsMatch(text) ? Convert.FromBase64String(text) : null;

    // Why this copy cannot update itself, or null when it can. A portable copy has a version too.
    internal static string? Unavailable(byte[]? key, SemanticVersion? installed, bool portable) =>
        key == null ? "This build has no update signing key, so it cannot verify updates and does not look for them."
        : installed == null || portable ? "This copy was not installed with Draupnir's setup program, so it cannot update itself."
        : null;

    // Check the feed's signature over its raw bytes. Runs before anything parses the feed.
    internal static void VerifyFeed(byte[] key, byte[] feed, byte[] signatureFile)
    {
        if (!Verify(key, feed, Signature(signatureFile, UpdateCheck.FeedSignature, "update feed")))
            throw new UpdateRejectedException(UpdateCheck.FeedSignature, "The update feed's signature does not match this build's update key.");
    }

    // The newest full package of this app above the installed version, or null when there is none.
    // Entries for other packages or asset types are skipped; a malformed full package of this app
    // rejects the whole feed.
    internal static VelopackAsset? SelectUpdate(byte[] feed, SemanticVersion installed)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(feed, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false }); }
        catch (JsonException) { throw Malformed("it is not valid JSON"); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("Assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                throw Malformed("it has no list of assets");
            VelopackAsset? newest = null;
            var versions = new HashSet<SemanticVersion>();
            foreach (var entry in assets.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) throw Malformed("an asset is not an object");
                if (Field(entry, "PackageId") != PackageId || Field(entry, "Type") != "Full") continue;
                var asset = FullPackage(entry);
                if (!versions.Add(asset.Version)) throw Malformed($"it lists version {asset.Version} twice");
                if (asset.Version > installed && (newest == null || asset.Version > newest.Version)) newest = asset;
            }
            return newest;
        }
    }

    // Check a downloaded package against its entry in the verified feed, its own signature and the
    // manifests inside it, which decide what Velopack installs.
    internal static void VerifyPackage(byte[] key, VelopackAsset asset, string path, byte[] signatureFile)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = file.Length;
        if (length != asset.Size || length is <= 0 or > MaxPackageSize)
            throw new UpdateRejectedException(UpdateCheck.PackageSize,
                $"The download of {asset.FileName} has {length} bytes. Expected {asset.Size} bytes within the package size limit.");
        byte[] data = GC.AllocateUninitializedArray<byte>((int)length);
        file.ReadExactly(data);
        if (!SHA256.HashData(data).AsSpan().SequenceEqual(Convert.FromHexString(asset.SHA256)))
            throw new UpdateRejectedException(UpdateCheck.PackageHash,
                $"The download of {asset.FileName} does not match the SHA-256 hash in the signed feed.");
        if (!Verify(key, data, Signature(signatureFile, UpdateCheck.PackageSignature, asset.FileName)))
            throw new UpdateRejectedException(UpdateCheck.PackageSignature,
                $"The signature of {asset.FileName} does not match this build's update key.");
        VerifyManifests(asset, data);
    }

    // A release must install as the app and version its signed feed entry names: Velopack reads
    // the first .nuspec it finds, and the installed copy reads lib/app/sq.version.
    private static void VerifyManifests(VelopackAsset asset, byte[] package)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
            var manifests = zip.Entries.Where(entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToList();
            if (manifests is not [{ FullName: PackageId + ".nuspec" } manifest])
                throw BadManifest(asset, $"it must hold one manifest, {PackageId}.nuspec, at its root");
            // Windows ignores case and zip tools write either slash, so all of these would become the same file.
            if (zip.Entries.Where(entry => entry.FullName.Replace('\\', '/').Equals(InstalledManifest, StringComparison.OrdinalIgnoreCase))
                    .ToList() is not [var installed])
                throw BadManifest(asset, $"it must hold one {InstalledManifest}");
            foreach (var entry in new[] { manifest, installed })
            {
                var (id, version) = Manifest(entry);
                if (id != PackageId || !VersionText().IsMatch(version) || SemanticVersion.Parse(version) != asset.Version)
                    throw BadManifest(asset, $"{entry.FullName} names {id} {version}, not {PackageId} {asset.Version} as the signed feed does");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException)
        {
            throw BadManifest(asset, "its manifest cannot be read");
        }
    }

    // The id and version of a NuGet manifest, in any nuspec schema; no DTDs.
    private static (string Id, string Version) Manifest(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxManifest) throw new InvalidDataException("The manifest is too large.");
        using var reader = XmlReader.Create(entry.Open(), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxManifest
        });
        var root = XDocument.Load(reader).Root;
        var metadata = root?.Name.LocalName == "package" ? root.Elements().Where(element => element.Name.LocalName == "metadata").ToList() : [];
        if (metadata is not [var fields]) throw new InvalidDataException("The manifest has no metadata.");
        string Single(string name) => fields.Elements().Where(element => element.Name.LocalName == name).ToList() is [var field]
            ? field.Value.Trim()
            : throw new InvalidDataException($"The manifest needs one {name}.");
        return (Single("id"), Single("version"));
    }

    private static UpdateRejectedException BadManifest(VelopackAsset asset, string detail) =>
        new(UpdateCheck.PackageManifest, $"{asset.FileName} was refused: {detail}.");

    // A .sig file: one line of standard padded Base64 for a 64-byte signature, then a newline.
    private static byte[] Signature(byte[] file, UpdateCheck check, string what)
    {
        string text = Encoding.ASCII.GetString(file);
        if (text.EndsWith('\n')) text = text[..^1];
        if (!SignatureText().IsMatch(text)) throw new UpdateRejectedException(check, $"The signature file of the {what} is malformed.");
        return Convert.FromBase64String(text);
    }

    private static bool Verify(byte[] key, byte[] data, byte[] signature) =>
        new Ed25519PublicKeyParameters(key).Verify(Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.Algorithm.Ed25519, null, data, signature);

    private static VelopackAsset FullPackage(JsonElement entry)
    {
        string version = Field(entry, "Version"), name = Field(entry, "FileName"), sha256 = Field(entry, "SHA256");
        if (!VersionText().IsMatch(version) || !SemanticVersion.TryParse(version, out var parsed))
            throw Malformed($"“{version}” is not a release version");
        if (!FileNameText().IsMatch(name)) throw Malformed($"“{name}” is not a package file name");
        if (!Sha256Text().IsMatch(sha256)) throw Malformed($"the SHA-256 of {name} is not 64 hex digits");
        if (!entry.TryGetProperty("Size", out var size) || size.ValueKind != JsonValueKind.Number ||
            !size.TryGetInt64(out long bytes) || bytes is < 1 or > MaxPackageSize)
            throw Malformed($"the size of {name} is missing or out of range");
        string? sha1 = null;
        if (entry.TryGetProperty("SHA1", out var digest))
        {
            sha1 = digest.ValueKind == JsonValueKind.String ? digest.GetString()! : "";
            if (!Sha1Text().IsMatch(sha1)) throw Malformed($"the SHA-1 of {name} is not 40 hex digits");
        }
        return new VelopackAsset
        {
            PackageId = PackageId, Version = parsed, Type = VelopackAssetType.Full,
            FileName = name, SHA256 = sha256, SHA1 = sha1, Size = bytes
        };
    }

    private static string Field(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw Malformed($"an asset has no text field {name}");

    private static UpdateRejectedException Malformed(string detail) =>
        new(UpdateCheck.Feed, $"The signed update feed is malformed: {detail}.");

    [GeneratedRegex(@"^[A-Za-z0-9+/]{43}=\z")]
    private static partial Regex KeyText();

    [GeneratedRegex(@"^[A-Za-z0-9+/]{86}==\z")]
    private static partial Regex SignatureText();

    // The exact version, which is also the release tag after "v": no build metadata.
    [GeneratedRegex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\z")]
    private static partial Regex VersionText();

    // A bare file name, so the package can only land in Velopack's packages folder.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*\.nupkg\z")]
    private static partial Regex FileNameText();

    [GeneratedRegex(@"^[0-9A-Fa-f]{64}\z")]
    private static partial Regex Sha256Text();

    [GeneratedRegex(@"^[0-9A-Fa-f]{40}\z")]
    private static partial Regex Sha1Text();
}
