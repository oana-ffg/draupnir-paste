using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Interop;
using static Draupnir.NativeClipboard;

namespace Draupnir;

internal sealed class DesktopIO : IDisposable
{
    private readonly HwndSource source;
    private readonly nint hwnd;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim pasteGate = new(1, 1);
    private readonly Channel<uint> notifications = Channel.CreateBounded<uint>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Channel<(Content Image, string Owner)> images =
        Channel.CreateBounded<(Content, string)>(new BoundedChannelOptions(1) { SingleReader = true, SingleWriter = true });

    private uint sensitiveSequence;

    internal DesktopIO(nint hwnd)
    {
        this.hwnd = hwnd;
        source = HwndSource.FromHwnd(hwnd) ?? throw new InvalidOperationException("Missing clipboard listener window.");
        if (!AddClipboardFormatListener(hwnd)) throw new IOException("Clipboard listener failed to start.");
        source.AddHook(Watch);
        _ = Task.Run(CaptureLoop);
        _ = Task.Run(RecognizeLoop);
        _ = Task.Run(() => AgentPipe.ListenAsync(this, stop.Token));
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        if (pasteGate.Wait(TimeSpan.FromSeconds(2)))
        {
            try { ClearSensitive(sensitiveSequence); }
            finally { pasteGate.Release(); }
        }
        else App.Report("A paste was still running during shutdown. Check the clipboard.");
        notifications.Writer.TryComplete();
        images.Writer.TryComplete();
        if (!source.IsDisposed)
        {
            source.RemoveHook(Watch);
            if (!RemoveClipboardFormatListener(hwnd)) App.Report("Clipboard listener shutdown failed.");
        }
    }

    private nint Watch(nint window, int message, nint w, nint l, ref bool handled)
    {
        if (message == 0x031d && !App.Preferences.Paused && GetClipboardOwner() != hwnd)
            notifications.Writer.TryWrite(GetClipboardSequenceNumber());
        return 0;
    }

    private async Task CaptureLoop()
    {
        uint lastRead = 0;
        await foreach (var sequence in notifications.Reader.ReadAllAsync())
        {
            try
            {
                var prefs = App.Preferences;
                if (prefs.Paused || (prefs.PauseFullscreen && WindowTarget.IsFullscreen())) continue;
                var owner = GetClipboardOwner();
                if (owner == 0 || owner == hwnd || sequence == 0 || sequence == lastRead ||
                    sequence != GetClipboardSequenceNumber()) continue;
                string name = WindowTarget.Inspect(owner).Name;
                if (prefs.Denylist.Any(entry => entry.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    entry.Equals(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase))) continue;
                Content? clip = Locked(hwnd, () =>
                {
                    if (sequence != GetClipboardSequenceNumber() || GetClipboardOwner() != owner) return null;
                    var captured = Capture();
                    lastRead = GetClipboardSequenceNumber();
                    return captured;
                }, stop.Token);
                if (clip == null) continue;
                if (clip.Kind is "png" or "webp" or "dib")
                {
                    if (!images.Writer.TryWrite((clip, name))) App.Report("Image skipped because OCR is busy.");
                }
                else await StoreAsync(clip, name, null);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { App.Report($"Copy could not be saved ({ex.GetType().Name})."); }
        }
    }

    private async Task RecognizeLoop()
    {
        await foreach (var (clip, owner) in images.Reader.ReadAllAsync())
        {
            if (stop.IsCancellationRequested) return;
            try
            {
                var (image, text) = await OcrWorker.ScanAsync(clip, stop.Token);
                await StoreAsync(image, owner, text);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { App.Report($"Image not saved. Check OCR support and image limits ({ex.GetType().Name})."); }
        }
    }

    private async Task StoreAsync(Content clip, string owner, string? ocr)
    {
        if (stop.IsCancellationRequested || App.Preferences.Paused) return;
        var reply = await Core.CallAsync(new { op = "capture", kind = clip.Kind, text = clip.Text,
            data = clip.Data, source = owner, ocr });
        if (reply.TryGetProperty("ignored", out var ignored) && ignored.ValueKind == JsonValueKind.True)
            App.Report("Clipboard item was not saved.");
        App.Refresh();
    }

    internal static WindowTarget? Foreground()
    {
        try { return WindowTarget.Foreground(); }
        catch (InvalidOperationException) { return null; } // Shelf remains usable without an eligible target.
    }

    internal Task PasteAsync(WindowTarget? target, JsonElement item) =>
        PasteAsync(target ?? throw new InvalidOperationException("No eligible target. Use Copy for manual paste."),
            Content.FromItem(item), true, stop.Token);

    internal Task CopyAsync(JsonElement item) => CopyAsync(Content.FromItem(item), false);

    internal Task CopySensitiveAsync(string text) => CopyAsync(new Content("text", text), true);

    private Task CopyAsync(Content clip, bool temporary) => Task.Run(async () =>
    {
        var next = Prepare(clip);
        await pasteGate.WaitAsync(stop.Token);
        try
        {
            Locked(hwnd, () => { Replace(next); return true; }, stop.Token);
            sensitiveSequence = temporary ? GetClipboardSequenceNumber() : 0;
            if (temporary) _ = ExpireAsync(sensitiveSequence);
        }
        finally { pasteGate.Release(); }
    });

    private async Task ExpireAsync(uint sequence)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(60), stop.Token);
            await pasteGate.WaitAsync(stop.Token);
            try { ClearSensitive(sequence); }
            finally { pasteGate.Release(); }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
    }

    private bool Ours(uint sequence) =>
        new ClipboardStamp(sequence, hwnd).Matches(new(GetClipboardSequenceNumber(), GetClipboardOwner()));

    private void ClearSensitive(uint sequence)
    {
        if (sequence == 0 || sequence != sensitiveSequence) return;
        try
        {
            Locked(hwnd, () =>
            {
                if (Ours(sequence)) Replace([]);
                sensitiveSequence = 0;
                return true;
            });
        }
        catch (Exception) { App.Report("Cannot clear the temporary copy. Check and clear your clipboard now."); }
    }

    internal Task<string> PasteAsync(WindowTarget target, Content clip, bool activate, CancellationToken token) =>
        Task.Run(async () =>
        {
            var next = Prepare(clip);
            await pasteGate.WaitAsync(token);
            try
            {
                target.Focus(activate, token);
                var prior = Locked(hwnd, () =>
                {
                    if (Ours(sensitiveSequence))
                        throw new InvalidOperationException("Temporary sensitive copy active. Wait for it to clear.");
                    var previous = Snapshot(hwnd);
                    target.Verify();
                    token.ThrowIfCancellationRequested();
                    try { Replace(next); }
                    catch { Replace(previous); throw; }
                    return previous;
                }, token);
                uint installed = GetClipboardSequenceNumber();
                bool restored = false;
                try
                {
                    if (!Ours(installed)) throw new InvalidOperationException("Clipboard changed before paste.");
                    token.ThrowIfCancellationRequested();
                    target.Verify();
                    WindowTarget.SendPaste();
                    await Task.Delay(320); // No delivery receipt from SendInput. Always attempt restoration.
                }
                finally
                {
                    try
                    {
                        restored = Locked(hwnd, () =>
                        {
                            if (!Ours(installed)) return false;
                            Replace(prior);
                            return true;
                        });
                    }
                    catch
                    {
                        App.Report("Clipboard restoration failed. Check and clear the clipboard now.");
                        throw;
                    }
                }
                return restored ? "restored" : "superseded";
            }
            finally { pasteGate.Release(); }
        }, token);
}
