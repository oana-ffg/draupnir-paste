using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Draupnir;

// Win32 clipboard calls. Except where noted, call them on the clipboard thread while it has the
// clipboard open (ClipboardHost.LockedAsync). No OLE deserialization.
internal static class NativeClipboard
{
    // Encoded images over 25 MiB and bitmaps up to 64 MP are read; the image worker stores them downscaled.
    private const int EncodedLimit = 64 * 1024 * 1024, BitmapLimit = 256 * 1024 * 1024 + 128;
    internal static readonly uint Html = Register("HTML Format"), Rtf = Register("Rich Text Format"),
        Png = Register("PNG"), MimePng = Register("image/png"), Webp = Register("image/webp"),
        Jfif = Register("JFIF"), MimeJpeg = Register("image/jpeg"),
        Exclude = Register(ClipboardFormats.ExcludeName), History = Register(ClipboardFormats.HistoryName),
        Cloud = Register(ClipboardFormats.CloudName), Injected = Register(ClipboardFormats.InjectedName),
        ViewerIgnore = Register(ClipboardFormats.ViewerIgnoreName);

    internal static uint Register(string name)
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

    private static string? Name(uint format)
    {
        if (format < 0xC000) return null;
        var name = new StringBuilder(256);
        return GetClipboardFormatNameW(format, name, name.Capacity) > 0 ? name.ToString() : null;
    }

    internal static List<(uint Format, string? Name)> Formats()
    {
        var listed = new List<(uint, string?)>();
        Marshal.SetLastPInvokeError(0);
        for (uint format = EnumClipboardFormats(0); format != 0; format = EnumClipboardFormats(format))
            listed.Add((format, Name(format)));
        int error = Marshal.GetLastPInvokeError();
        if (error != 0) throw new Win32Exception(error);
        return listed;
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

    // A listed format's bytes. GlobalSize returns 0 both for an empty block and on failure, so the
    // last error tells an empty placeholder from data that cannot be read.
    internal static FormatRead Read(uint format, long limit, ByteBudget? budget = null)
    {
        nint handle = GetClipboardData(format);
        if (handle == 0) return new(ReadStatus.Unreadable);
        if (format == ClipboardFormats.EnhancedMetafile)
        {
            uint bits = GetEnhMetaFileBits(handle, 0, null);
            if (bits == 0) return new(ReadStatus.Unreadable);
            if (bits > limit) return new(ReadStatus.TooLarge);
            var metafile = new byte[bits];
            return GetEnhMetaFileBits(handle, bits, metafile) == bits ? new(ReadStatus.Data, metafile) : new(ReadStatus.Unreadable);
        }
        Marshal.SetLastPInvokeError(0);
        nuint size = GlobalSize(handle);
        if (size == 0) return new(Marshal.GetLastPInvokeError() == 0 ? ReadStatus.Empty : ReadStatus.Unreadable);
        if (size > (nuint)Math.Min(limit, int.MaxValue)) return new(ReadStatus.TooLarge);
        if (budget != null) return budget.Read((int)size, () => Copy(handle, (int)size));
        return Copy(handle, (int)size) is { } bytes ? new(ReadStatus.Data, bytes) : new(ReadStatus.Unreadable);
    }

    // A format's bytes for capture: null when absent, empty, larger than max, or unreadable.
    private static byte[]? Read(uint format, int max) => Read(format, (long)max) is { Status: ReadStatus.Data, Data: var data } ? data : null;

    internal static void Empty()
    {
        if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // Put one format on the clipboard. Also answers WM_RENDERFORMAT, where the requesting app
    // already has the clipboard open. A null data is offered with delayed rendering:
    // A null return is ambiguous with a null input handle. Check the captured last error
    // and require Windows to advertise the requested format before treating it as published.
    internal static void Set(uint format, byte[]? data)
    {
        if (data == null)
        {
            Marshal.SetLastPInvokeError(0);
            nint result = SetClipboardData(format, 0);
            int error = Marshal.GetLastPInvokeError();
            if (result == 0 && error != 0) throw new Win32Exception(error);
            if (!IsClipboardFormatAvailable(format)) throw new Win32Exception($"Windows did not list delayed clipboard format {format}.");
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
        // GMEM_MOVEABLE | GMEM_ZEROINIT: readers see GlobalSize, which can exceed the data.
        nint block = GlobalAlloc(0x0042, (nuint)Math.Max(1, data.Length));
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

    // The clipboard formats of a clip. PNG is optional when CF_DIBV5 is available.
    internal static ClipboardData Payload(Content clip, ConvertedImage? image)
    {
        if (image != null) return image.Payload(Png);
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
    internal static ClipboardRead Capture(ByteBudget images)
    {
        if (Excluded()) return new(null, null);
        int failures = 0;
        if (IsClipboardFormatAvailable(ClipboardFormats.Files))
        {
            // DROPFILES + NUL-separated paths. Never stat or open the files.
            var drop = Read(ClipboardFormats.Files, Content.MaxText * 2 + 64);
            int offset = drop is { Length: >= 20 } ? BitConverter.ToInt32(drop) : 0;
            if (drop != null && offset >= 20 && offset < drop.Length && BitConverter.ToInt32(drop, 16) != 0)
            {
                try
                {
                    string paths = Content.Utf16.GetString(drop, offset, (drop.Length - offset) & ~1);
                    int end = paths.IndexOf("\0\0", StringComparison.Ordinal);
                    if (end > 0) return new(new("file", paths[..end].Replace("\0", "\r\n")), null);
                }
                catch (DecoderFallbackException) { return TextOrImage(images, 1); }
            }
            failures++;
        }
        return TextOrImage(images, failures);
    }

    private static ClipboardRead TextOrImage(ByteBudget images, int failures)
    {
        if (IsClipboardFormatAvailable(ClipboardFormats.Unicode))
        {
            string? text = null;
            var raw = Read(ClipboardFormats.Unicode, Content.MaxText * 2 + 16);
            if (raw != null)
            {
                try { text = Content.DecodeText(raw); }
                catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
                {
                    return Image(images, failures + 1);
                }
            }
            if (text is { Length: > 0 } && Content.Utf8.GetByteCount(text) <= Content.MaxText)
            {
                if (IsClipboardFormatAvailable(Html))
                {
                    var html = Read(Html, Content.MaxBlob);
                    if (html == null) failures++;
                    else
                    {
                        try { return new(new("html", text, Content.HtmlFragment(html)), null, Failures: failures); }
                        catch (InvalidDataException) { failures++; }
                    }
                }
                if (IsClipboardFormatAvailable(Rtf))
                {
                    if (Read(Rtf, Content.MaxBlob) is { } rtf)
                    {
                        int end = Array.IndexOf(rtf, (byte)0);
                        if (end != 0) return new(new("rtf", text, end < 0 ? rtf : rtf[..end]), null, Failures: failures);
                    }
                    failures++;
                }
                return new(new(Content.Classify(text), text), null, Failures: failures);
            }
            failures++;
        }
        return Image(images, failures);
    }

    private static ClipboardRead Image(ByteBudget images, int failures)
    {
        if (Formats().Count == 0) return new(null, null);
        var image = CapturePolicy.Images([(Png, "png"), (MimePng, "png"), (Jfif, "jpeg"), (MimeJpeg, "jpeg"), (Webp, "webp"),
            (ClipboardFormats.DibV5, "dib"), (ClipboardFormats.Dib, "dib")], IsClipboardFormatAvailable,
            format => Read(format, format is ClipboardFormats.DibV5 or ClipboardFormats.Dib ? BitmapLimit : EncodedLimit, images), images);
        return image with { Failures = image.Failures + failures };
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
    [DllImport("user32", SetLastError = true)] private static extern nint GetClipboardData(uint format);
    [DllImport("user32", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("gdi32")] private static extern uint GetEnhMetaFileBits(nint metafile, uint size, byte[]? data);
    [DllImport("gdi32", SetLastError = true)] private static extern nint SetEnhMetaFileBits(uint size, byte[] data);
    [DllImport("gdi32")] private static extern bool DeleteEnhMetaFile(nint metafile);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32", SetLastError = true)] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint handle);
}
