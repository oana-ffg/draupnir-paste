using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Draupnir;

// A copy read from the clipboard: the clip, or why it was not kept. Both null: excluded by its app.
internal sealed record ClipboardRead(Content? Clip, string? Skipped);

// Win32 clipboard calls. Except where noted, call them on the clipboard thread while it has the
// clipboard open (ClipboardHost.LockedAsync). No OLE deserialization.
internal static class NativeClipboard
{
    // Encoded images over 25 MiB and bitmaps up to 64 MP are read; the image worker stores them downscaled.
    private const int SnapshotBudget = 64 * 1024 * 1024, EncodedLimit = 64 * 1024 * 1024, BitmapLimit = 256 * 1024 * 1024 + 128;
    private static readonly TimeSpan SnapshotTime = TimeSpan.FromSeconds(1);
    internal static readonly uint Html = Register("HTML Format"), Rtf = Register("Rich Text Format"),
        Png = Register("PNG"), MimePng = Register("image/png"), Webp = Register("image/webp"),
        Jfif = Register("JFIF"), MimeJpeg = Register("image/jpeg"),
        Exclude = Register("ExcludeClipboardContentFromMonitorProcessing"),
        History = Register("CanIncludeInClipboardHistory"), Cloud = Register("CanUploadToCloudClipboard"),
        Injected = Register("agent-injected"), ViewerIgnore = Register("Clipboard Viewer Ignore");

    private static uint Register(string name)
    {
        uint format = RegisterClipboardFormatW(name);
        return format != 0 ? format : throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // One attempt; ClipboardHost retries without blocking the clipboard thread.
    internal static bool TryOpen(nint window) => OpenClipboard(window);

    internal static bool Close() => CloseClipboard();

    // Any thread.
    internal static bool InUse => GetOpenClipboardWindow() != 0;
    internal static nint Owner => GetClipboardOwner();
    internal static uint Sequence => GetClipboardSequenceNumber();

    // The process of the window that has the clipboard open, or 0 when it was opened without one.
    internal static uint Requester()
    {
        nint window = GetOpenClipboardWindow();
        return window != 0 && GetWindowThreadProcessId(window, out uint process) != 0 ? process : 0;
    }

    private static string Label(uint format) => Name(format) ?? $"clipboard format {format}";

    private static string? Name(uint format)
    {
        if (format < 0xC000) return null;
        var name = new StringBuilder(256);
        return GetClipboardFormatNameW(format, name, name.Capacity) > 0 ? name.ToString() : null;
    }

    // The bytes of an HGLOBAL, or null when it cannot be locked.
    private static byte[]? Copy(nint handle, int size)
    {
        nint pointer = GlobalLock(handle);
        if (pointer == 0) return null;
        try
        {
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, size);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    // A format's bytes for capture: null when absent, larger than max, or unreadable.
    private static byte[]? Read(uint format, int max)
    {
        nint handle = GetClipboardData(format);
        if (handle == 0) return null;
        nuint size = GlobalSize(handle);
        return size == 0 || size > (nuint)max ? null : Copy(handle, (int)size);
    }

    // Copy every restorable format of the current clipboard (review appendix B). The result is
    // unrestorable when a promised format cannot be read or the copy exceeds 64 MiB or 1 s.
    internal static ClipboardSnapshot Snapshot()
    {
        var listed = new List<(uint, string?)>();
        for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
            listed.Add((format, Name(format)));
        int error = Marshal.GetLastPInvokeError();
        if (error != 0) throw new Win32Exception(error);
        var copy = ClipboardFormats.Plan(listed);
        var data = new ClipboardData([]);
        long total = 0;
        var clock = Stopwatch.StartNew();
        ClipboardSnapshot Unrestorable(string reason)
        {
            data.Wipe();
            return new(data, reason);
        }
        const string TooLarge = "The clipboard holds more than Draupnir can put back after pasting.";
        foreach (uint format in copy)
        {
            string unreadable = $"The clipboard holds something that cannot be put back ({Label(format)}).";
            nint handle = GetClipboardData(format);
            if (handle == 0) return Unrestorable(unreadable);
            byte[]? bytes;
            if (format == ClipboardFormats.EnhancedMetafile)
            {
                uint size = GetEnhMetaFileBits(handle, 0, null);
                if (size == 0) return Unrestorable(unreadable);
                if (total + size > SnapshotBudget) return Unrestorable(TooLarge);
                bytes = new byte[size];
                if (GetEnhMetaFileBits(handle, size, bytes) != size) bytes = null;
            }
            else
            {
                nuint size = GlobalSize(handle);
                // An empty placeholder, such as Office's "Embed Source": nothing to put back.
                if (size == 0) continue;
                if ((ulong)total + size > SnapshotBudget) return Unrestorable(TooLarge);
                bytes = Copy(handle, (int)size);
            }
            if (bytes == null) return Unrestorable(unreadable);
            total += bytes.Length;
            data.Formats.Add((format, bytes));
            if (clock.Elapsed > SnapshotTime) return Unrestorable("The clipboard took too long to read, so it could not be put back after pasting.");
        }
        return new(data, null);
    }

    // Empty the clipboard and put formats on it, in order. A null Data is offered with delayed
    // rendering: the owner window renders it on request.
    internal static void Write(IEnumerable<(uint Format, byte[]? Data)> formats)
    {
        if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error());
        foreach (var (format, data) in formats) Set(format, data);
    }

    // Put one format on the clipboard. Also answers WM_RENDERFORMAT, where the requesting app
    // already has the clipboard open.
    internal static void Set(uint format, byte[]? data)
    {
        if (data == null)
        {
            if (SetClipboardData(format, 0) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            return;
        }
        if (format == ClipboardFormats.EnhancedMetafile)
        {
            nint metafile = SetEnhMetaFileBits((uint)data.Length, data);
            if (metafile == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (SetClipboardData(format, metafile) != 0) return;
            int error = Marshal.GetLastWin32Error();
            DeleteEnhMetaFile(metafile);
            throw new Win32Exception(error);
        }
        nint block = GlobalAlloc(0x0002, (nuint)Math.Max(1, data.Length)); // GMEM_MOVEABLE
        if (block == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            nint pointer = GlobalLock(block);
            if (pointer == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            try { Marshal.Copy(data, 0, pointer, data.Length); }
            finally { GlobalUnlock(block); }
            if (SetClipboardData(format, block) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            block = 0; // The clipboard owns the memory now.
        }
        finally { if (block != 0) GlobalFree(block); }
    }

    // Markers that keep a transient or concealed clip out of Windows clipboard history, Cloud
    // Clipboard and other clipboard tools. Injected marks a paste offer, which is never a real copy.
    internal static List<(uint, byte[]?)> Markers(bool injected)
    {
        var markers = new List<(uint, byte[]?)> { (Exclude, new byte[4]), (History, new byte[4]), (Cloud, new byte[4]) };
        if (injected) markers.Add((Injected, BitConverter.GetBytes(1)));
        return markers;
    }

    // A restored clipboard is not a new copy: it must not reach Windows clipboard history or Cloud
    // Clipboard again. Every other format, other apps' markers included, is put back as it was.
    internal static IEnumerable<(uint, byte[]?)> Restoring(ClipboardData prior) =>
        prior.Formats.Count == 0 ? [] : prior.Formats
            .Where(entry => entry.Format != History && entry.Format != Cloud)
            .Select(entry => (entry.Format, (byte[]?)entry.Data))
            .Concat([(History, new byte[4]), (Cloud, new byte[4])]);

    // The clipboard formats of a clip. An image arrives converted to PNG and CF_DIBV5.
    internal static ClipboardData Formats(Content clip, ConvertedImage? image)
    {
        if (image != null) return new([(Png, image.Png), (ClipboardFormats.DibV5, image.Dib)]);
        var formats = new List<(uint, byte[])>();
        if (clip.Data is { Length: > 0 } data)
        {
            if (clip.Kind == "html") formats.Add((Html, Content.HtmlClipboard(data)));
            else if (clip.Kind == "rtf") formats.Add((Rtf, [.. data, 0]));
        }
        if (clip.Text.Contains('\0')) throw new InvalidDataException("The text contains a NUL character.");
        if (clip.Text.Length != 0) formats.Add((ClipboardFormats.Unicode, Content.Utf16.GetBytes(clip.Text + "\0")));
        if (formats.Count == 0) throw new InvalidDataException("There is nothing to paste.");
        return new(formats);
    }

    // Formats with which apps ask clipboard tools to leave a copy alone: password managers, and
    // Draupnir's own transient pastes and restores.
    private static bool Excluded()
    {
        if (new[] { Exclude, Injected, ViewerIgnore }.Any(IsClipboardFormatAvailable)) return true;
        foreach (var flag in new[] { History, Cloud })
        {
            if (!IsClipboardFormatAvailable(flag)) continue;
            var bytes = Read(flag, 16);
            if (bytes is not { Length: >= 4 } || BitConverter.ToUInt32(bytes) != 1) return true;
        }
        return false;
    }

    // Read a new copy for the history. A rich format that cannot be read keeps the plain text.
    internal static ClipboardRead Capture()
    {
        if (Excluded()) return new(null, null);
        if (IsClipboardFormatAvailable(ClipboardFormats.Files))
        {
            // DROPFILES + NUL-separated paths. Never stat or open the files.
            var drop = Read(ClipboardFormats.Files, Content.MaxText * 2 + 64);
            if (drop == null || drop.Length < 20 || BitConverter.ToInt32(drop, 16) == 0) return new(null, "an unsupported file list");
            int offset = BitConverter.ToInt32(drop);
            if (offset < 20 || offset >= drop.Length) return new(null, "an unsupported file list");
            string paths = Content.Utf16.GetString(drop, offset, (drop.Length - offset) & ~1);
            int end = paths.IndexOf("\0\0", StringComparison.Ordinal);
            return end <= 0 ? new(null, "an unsupported file list") : new(new("file", paths[..end].Replace("\0", "\r\n")), null);
        }
        if (IsClipboardFormatAvailable(ClipboardFormats.Unicode))
        {
            var raw = Read(ClipboardFormats.Unicode, Content.MaxText * 2 + 16);
            if (raw == null) return new(null, "text over 1 MiB");
            string text;
            try { text = Content.DecodeText(raw); }
            catch (InvalidDataException) { return new(null, "text without an end"); }
            if (text.Length != 0)
            {
                if (IsClipboardFormatAvailable(Html) && Read(Html, Content.MaxBlob) is { } html)
                {
                    try { return new(new("html", text, Content.HtmlFragment(html)), null); }
                    catch (InvalidDataException)
                    {
                        // A malformed HTML header or fragment: the plain text below is still the copy.
                    }
                }
                else if (IsClipboardFormatAvailable(Rtf) && Read(Rtf, Content.MaxBlob) is { } rtf)
                {
                    int end = Array.IndexOf(rtf, (byte)0);
                    return new(new("rtf", text, end < 0 ? rtf : rtf[..end]), null);
                }
                return new(new(Content.Classify(text), text), null);
            }
        }
        // The app's own encoding first: it is lossless or the original, and smaller than a bitmap.
        foreach (var (format, kind) in new[] { (Png, "png"), (MimePng, "png"), (Jfif, "jpeg"), (MimeJpeg, "jpeg"), (Webp, "webp"),
            (ClipboardFormats.DibV5, "dib"), (ClipboardFormats.Dib, "dib") })
        {
            if (!IsClipboardFormatAvailable(format)) continue;
            var bytes = Read(format, kind == "dib" ? BitmapLimit : EncodedLimit);
            return bytes == null ? new(null, "an image over the size limit") : new(new(kind, "", bytes), null);
        }
        return new(null, null);
    }

    [DllImport("user32")] private static extern nint GetClipboardOwner();
    [DllImport("user32")] private static extern nint GetOpenClipboardWindow();
    [DllImport("user32")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32", SetLastError = true)] private static extern bool OpenClipboard(nint window);
    [DllImport("user32", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32", SetLastError = true)] private static extern uint EnumClipboardFormats(uint previous);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClipboardFormatNameW(uint format, StringBuilder name, int capacity);
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("gdi32")] private static extern uint GetEnhMetaFileBits(nint metafile, uint size, byte[]? data);
    [DllImport("gdi32", SetLastError = true)] private static extern nint SetEnhMetaFileBits(uint size, byte[] data);
    [DllImport("gdi32")] private static extern bool DeleteEnhMetaFile(nint metafile);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint handle);
}
