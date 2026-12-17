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

// How long the feed with its signature, and a package with its signature, may take to arrive. The
// HttpClient timeout covers only the response headers.
internal sealed record UpdateDeadlines(TimeSpan Feed, TimeSpan Package)
{
    internal static readonly UpdateDeadlines Default = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
}

// GitHub Releases as a Velopack update source that only hands Velopack what the update key signed.
// The feed is verified before it is parsed, and a package before Velopack moves or opens it: on any
// failure the download is deleted and Velopack never sees it. A download that misses its deadline
// throws TimeoutException.
internal sealed class SignedUpdateSource(byte[] key, SemanticVersion installed, HttpClient http, UpdateDeadlines deadlines) : IUpdateSource
{
    // Share one process-lifetime client, created only for the first eligible update check.
    private static readonly Lazy<HttpClient> SharedClient = new();

    internal SignedUpdateSource(byte[] key, SemanticVersion installed)
        : this(key, installed, SharedClient.Value, UpdateDeadlines.Default) { }

    internal const string Releases = "https://github.com/oana-ffg/draupnir-paste/releases/";
    private const string Feed = Releases + "latest/download/releases.win.json";
    private const int MaxFeed = 1024 * 1024, MaxSignature = 1024;
    private VelopackAsset? offered;
    // The package this source downloaded and verified, with its signature file.
    private (VelopackAsset Asset, byte[] Signature)? verified;

    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
        Guid? stagingId = null, VelopackAsset? latestLocalRelease = null) =>
        WithinAsync(deadlines.Feed, "update feed", CancellationToken.None, async cancel =>
        {
            byte[] feed = await FetchAsync(Feed, MaxFeed, UpdateCheck.Feed, "update feed", cancel);
            byte[] signature = await FetchSignatureAsync(Feed, UpdateCheck.FeedSignature, "update feed", cancel);
            UpdateTrust.VerifyFeed(key, feed, signature);
            offered = UpdateTrust.SelectUpdate(feed, installed);
            return new VelopackAssetFeed { Assets = offered == null ? [] : [offered] };
        });

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
        Action<int> progress, CancellationToken cancelToken = default)
    {
        var asset = offered != null && releaseEntry == offered ? offered
            : throw new UpdateRejectedException(UpdateCheck.Feed, "Velopack asked for a package that the signed feed does not offer.");
        // The version text passed the feed's release-version check, so it is the release tag.
        string url = $"{Releases}download/v{asset.Version}/{asset.FileName}";
        verified = null;
        try
        {
            byte[] signature = await WithinAsync(deadlines.Package, asset.FileName, cancelToken, async cancel =>
            {
                await DownloadAsync(url, localFile, asset, progress, cancel);
                return await FetchSignatureAsync(url, UpdateCheck.PackageSignature, asset.FileName, cancel);
            });
            await Task.Run(() => UpdateTrust.VerifyPackage(key, asset, localFile, signature), cancelToken);
            cancelToken.ThrowIfCancellationRequested();
            verified = (asset, signature);
        }
        catch (Exception ex)
        {
            Reject(localFile, ex);
            throw;
        }
    }

    // Right before Velopack applies the package: it must be the one this source downloaded and
    // verified, and its bytes must still pass. Velopack reuses a complete package already in its
    // folder without downloading it, and opens files again by name when it applies them.
    internal void VerifyStaged(VelopackAsset asset, string path)
    {
        try
        {
            if (verified is not { } done || done.Asset != asset)
                throw new UpdateRejectedException(UpdateCheck.PackageSignature, $"{asset.FileName} was not downloaded and verified in this check.");
            UpdateTrust.VerifyPackage(key, asset, path, done.Signature);
        }
        catch (Exception ex)
        {
            verified = null;
            Reject(path, ex);
            throw;
        }
    }

    private static void Reject(string path, Exception rejection)
    {
        try { File.Delete(path); }
        catch (Exception cleanup)
        {
            throw new AggregateException("Update refused and the rejected file could not be removed.", rejection, cleanup);
        }
    }

    // Runs work under a deadline linked to cancel. Missing the deadline is a TimeoutException, so a
    // stalled server never keeps the update check busy.
    private static async Task<T> WithinAsync<T>(TimeSpan deadline, string what, CancellationToken cancel, Func<CancellationToken, Task<T>> work)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(deadline);
        try { return await work(limit.Token); }
        catch (OperationCanceledException ex) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"The {what} did not arrive within {deadline.TotalSeconds:0} seconds.", ex);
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
