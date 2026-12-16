using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal sealed record ImageDetails(byte[]? Thumb, string Ocr);
internal sealed record ImageSave(CaptureCopy Copy, string ImportId, ImageDetails? Details);

// A private, local write before optional preview and OCR. Store only normalized pixels. An
// ordinary capture is allowed only after inspecting that exact still. On interruption the next
// launch completes it privately. A unique import ID closes the commit-to-removal crash window.
internal sealed class PendingImages(string root, IDataProtector protector)
{
    // MoveAside moves these along with their history. Never replay a file from another profile.
    private const string Prefix = "history.sqlite.capture-";
    private sealed record Entry(Guid Id, string Source, long Created, string Kind, byte[] Data)
    {
        internal ImageSave Save(ImageDetails? details) =>
            new(new(new(Kind, "", Data), Source, Created), $"windows-image-{Id:N}", details);
    }

    internal async Task ProcessAsync(CaptureCopy copy, Func<Content, Task<Content>> normalize,
        Func<Content, Task<ImageDetails>> inspect, Func<ImageSave, Task> store, Action<Exception> problem,
        CancellationToken stopping, CancellationToken cutoff = default)
    {
        Content still;
        try { still = await normalize(copy.Clip); }
        catch (Exception ex) when (copy.Alternate != null && !cutoff.IsCancellationRequested)
        {
            problem(ex);
            still = await normalize(copy.Alternate);
        }
        cutoff.ThrowIfCancellationRequested();
        var entry = new Entry(Guid.NewGuid(), copy.Source, copy.Created, still.Kind, still.Data!);
        string path = Path.Combine(root, Prefix + entry.Id.ToString("N"));
        bool staged = false;
        try
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(entry);
            try { new DurableFile(path, protector).Write(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
            staged = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // If staging is unavailable, skip optional work and immediately save privately.
            problem(ex);
        }

        ImageDetails? details = null;
        if (staged && !stopping.IsCancellationRequested)
        {
            try { details = await inspect(still); }
            catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested &&
                (ex.CancellationToken == stopping || ex.CancellationToken == cutoff))
            {
                // A clean stop saves the still privately. At cutoff the stage stays for recovery.
            }
            catch (Exception ex) { problem(ex); }
        }
        cutoff.ThrowIfCancellationRequested();
        await store(entry.Save(details));
        if (staged) File.Delete(path);
        else File.Delete(path + ".new");
    }

    internal async Task RecoverAsync(Func<ImageSave, Task> store, Action<Exception> problem, CancellationToken cutoff = default)
    {
        try
        {
            var names = Directory.GetFiles(root, Prefix + "*").Select(path =>
                path.EndsWith(".new", StringComparison.Ordinal) ? path[..^4] : path).Distinct().ToArray();
            foreach (string path in names)
            {
                if (cutoff.IsCancellationRequested) return;
                var suffix = Path.GetFileName(path)[Prefix.Length..];
                if (!Guid.TryParseExact(suffix, "N", out Guid id)) continue;
                try
                {
                    var file = new DurableFile(path, protector);
                    Entry entry;
                    try
                    {
                        entry = file.Load(bytes => JsonSerializer.Deserialize<Entry>(bytes)
                            ?? throw new InvalidDataException("Empty pending image.")).Value;
                        if (entry is not { Kind: "png" or "jpeg", Data.Length: > 0 and <= Content.MaxBlob, Source: not null } || entry.Id != id)
                            throw new InvalidDataException("Invalid pending image.");
                    }
                    catch (InvalidDataException ex)
                    {
                        // Load maps damaged ciphertext and invalid JSON to InvalidDataException.
                        // Preserve the encrypted bytes, but exclude them from future imports.
                        file.Keep(File.Exists(path) ? path : path + ".new", "damaged");
                        problem(ex);
                        continue;
                    }
                    if (cutoff.IsCancellationRequested) return;
                    await store(entry.Save(null));
                    File.Delete(path);
                }
                catch (OperationCanceledException) when (cutoff.IsCancellationRequested) { return; }
                catch (Exception ex) { problem(ex); }
            }
        }
        catch (Exception ex) { problem(ex); }
    }
}
