using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace Draupnir;

// GitHub Releases as a Velopack update source that only hands Velopack what the update key signed.
// The feed is verified before it is parsed, and a package before Velopack moves or opens it: on any
// failure the download is deleted and Velopack never sees it.
internal sealed class SignedUpdateSource(byte[] key, SemanticVersion installed, HttpClient http) : IUpdateSource
{
    private const string Releases = "https://github.com/oana-ffg/draupnir-paste/releases/";
    private const string Feed = Releases + "latest/download/releases.win.json";
    private const int MaxFeed = 1024 * 1024, MaxSignature = 1024;
    private VelopackAsset? offered;

    public async Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
    {
        byte[] feed = await FetchAsync(Feed, MaxFeed, UpdateCheck.Feed, "update feed", CancellationToken.None);
        byte[] signature = await FetchSignatureAsync(Feed, UpdateCheck.FeedSignature, "update feed", CancellationToken.None);
        UpdateTrust.VerifyFeed(key, feed, signature);
        offered = UpdateTrust.SelectUpdate(feed, installed);
        return new VelopackAssetFeed { Assets = offered == null ? [] : [offered] };
    }

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
        Action<int> progress, CancellationToken cancelToken = default)
    {
        var asset = offered != null && releaseEntry == offered ? offered
            : throw new UpdateRejectedException(UpdateCheck.Feed, "Velopack asked for a package that the signed feed does not offer.");
        // The version text passed the feed's release-version check, so it is the release tag.
        string url = $"{Releases}download/v{asset.Version}/{asset.FileName}";
        bool verified = false;
        try
        {
            await DownloadAsync(url, localFile, asset, progress, cancelToken);
            byte[] signature = await FetchSignatureAsync(url, UpdateCheck.PackageSignature, asset.FileName, cancelToken);
            UpdateTrust.VerifyPackage(key, asset, localFile, signature);
            verified = true;
        }
        finally
        {
            if (!verified) File.Delete(localFile);
        }
    }

    private async Task DownloadAsync(string url, string path, VelopackAsset asset, Action<int> progress, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancel);
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        if (!await CopyAsync(body, file, asset.Size, copied => progress((int)(copied * 100 / asset.Size)), cancel))
            throw new UpdateRejectedException(UpdateCheck.PackageSize,
                $"The download of {asset.FileName} is larger than the {asset.Size} bytes the signed feed lists.");
    }

    // A missing signature is a failed check, not a network error.
    private async Task<byte[]> FetchSignatureAsync(string url, UpdateCheck check, string what, CancellationToken cancel)
    {
        try { return await FetchAsync(url + ".sig", MaxSignature, check, "signature file of the " + what, cancel); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new UpdateRejectedException(check, $"The {what} has no signature.");
        }
    }

    private async Task<byte[]> FetchAsync(string url, int limit, UpdateCheck check, string what, CancellationToken cancel)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancel);
        using var buffer = new MemoryStream();
        if (!await CopyAsync(body, buffer, limit, _ => { }, cancel))
            throw new UpdateRejectedException(check, $"The {what} is larger than {limit} bytes.");
        return buffer.ToArray();
    }

    // Copy at most limit bytes; false when the body is longer.
    private static async Task<bool> CopyAsync(Stream body, Stream target, long limit, Action<long> copied, CancellationToken cancel)
    {
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(chunk, cancel)) > 0)
        {
            total += read;
            if (total > limit) return false;
            await target.WriteAsync(chunk.AsMemory(0, read), cancel);
            copied(total);
        }
        return true;
    }
}
