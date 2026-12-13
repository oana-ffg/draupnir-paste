using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Draupnir;

internal static class NativeClipboard
{
    private const uint Unicode = 13, Files = 15, Dib = 8, DibV5 = 17;
    private static readonly uint Html = Register("HTML Format"), Rtf = Register("Rich Text Format"),
        Png = Register("PNG"), MimePng = Register("image/png"), Webp = Register("image/webp"),
        Exclude = Register("ExcludeClipboardContentFromMonitorProcessing"),
        History = Register("CanIncludeInClipboardHistory"), Cloud = Register("CanUploadToCloudClipboard"),
        Injected = Register("agent-injected");
    internal static readonly uint[] Ignore =
        [Exclude, Injected, Register("Clipboard Viewer Ignore"), Register("Password")];

    private static uint Register(string name)
    {
        uint format = RegisterClipboardFormatW(name);
        return format != 0 ? format : throw new InvalidOperationException("Clipboard format registration failed.");
    }

    // Always perform reads, comparisons and writes under the same native lock.
    // No OLE deserialization, no awaits while a thread holds the clipboard.
    internal static T Locked<T>(nint hwnd, Func<T> body, CancellationToken token = default)
    {
        for (int retry = 0; ; retry++)
        {
            token.ThrowIfCancellationRequested();
            if (OpenClipboard(hwnd)) break;
            if (retry >= 20) throw new IOException("Clipboard is busy.");
            Thread.Sleep(20);
        }
        try { return body(); }
        finally
        {
            if (!CloseClipboard()) App.Report("Windows failed to release the clipboard.");
        }
    }

    private static byte[] Read(uint format, int max)
    {
        nint handle = GetClipboardData(format);
        nuint size = GlobalSize(handle);
        if (handle == 0 || size == 0 || size > (nuint)max)
            throw new InvalidDataException("Unavailable or oversized clipboard data.");
        nint ptr = GlobalLock(handle);
        if (ptr == 0) throw new IOException("Cannot lock clipboard memory.");
        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    private static bool Excluded()
    {
        if (Ignore.Any(IsClipboardFormatAvailable)) return true;
        foreach (var flag in new[] { History, Cloud })
        {
            if (!IsClipboardFormatAvailable(flag)) continue;
            var bytes = Read(flag, 16);
            if (bytes.Length < 4 || BitConverter.ToUInt32(bytes) != 1) return true;
        }
        return false;
    }

    internal static Content? Capture()
    {
        if (Excluded()) return null;
        if (IsClipboardFormatAvailable(Files))
        {
            // DROPFILES + NUL-separated paths. Never stat or open the files.
            var drop = Read(Files, Content.MaxText * 2 + 64);
            if (drop.Length < 20 || BitConverter.ToInt32(drop, 16) == 0)
                throw new InvalidDataException("Unsupported file list.");
            int offset = BitConverter.ToInt32(drop);
            if (offset < 20 || offset >= drop.Length)
                throw new InvalidDataException("Invalid file list.");
            string paths = Content.Utf16.GetString(drop, offset, (drop.Length - offset) & ~1);
            int end = paths.IndexOf("\0\0", StringComparison.Ordinal);
            if (end <= 0) throw new InvalidDataException("Incomplete file list.");
            return new("file", paths[..end].Replace("\0", "\r\n"));
        }
        if (IsClipboardFormatAvailable(Unicode))
        {
            var text = Content.DecodeText(Read(Unicode, Content.MaxText * 2 + 16));
            if (IsClipboardFormatAvailable(Html))
                return new("html", text, Content.HtmlFragment(Read(Html, Content.MaxBlob)));
            if (IsClipboardFormatAvailable(Rtf))
            {
                var rtf = Read(Rtf, Content.MaxBlob);
                int end = Array.IndexOf(rtf, (byte)0);
                return new("rtf", text, end < 0 ? rtf : rtf[..end]);
            }
            if (text.Length != 0) return new(Content.Classify(text), text);
        }
        foreach (var format in new[] { Png, MimePng, Webp, Dib, DibV5 })
        {
            if (!IsClipboardFormatAvailable(format)) continue;
            bool bitmap = format is Dib or DibV5;
            return new(bitmap ? "dib" : format == Webp ? "webp" : "png", "",
                Read(format, bitmap ? 64 * 1024 * 1024 + 128 : Content.MaxBlob));
        }
        return null;
    }

    internal static Dictionary<uint, byte[]> Snapshot(nint hwnd)
    {
        const string error = "Cannot restore the current clipboard safely. Use Copy for manual paste.";
        if (GetClipboardSequenceNumber() == 0 || (GetClipboardOwner() != hwnd && Excluded()))
            throw new InvalidOperationException(error);

        // Only known HGLOBAL formats can be round-tripped. Do not fetch any
        // contents if even one advertised format is private or unsupported.
        var formats = new List<uint>();
        uint f = 0;
        while ((f = EnumClipboardFormats(f)) != 0)
        {
            if (!(f is 1 or 7 or Unicode or 16 || f == Html || f == Rtf || f == History ||
                f == Cloud || f == Exclude || f == Injected || f == Png || f == MimePng || f == Webp))
                throw new InvalidOperationException(error);
            formats.Add(f);
        }
        if (Marshal.GetLastPInvokeError() != 0) throw new InvalidOperationException(error);
        uint before = GetClipboardSequenceNumber();
        int remaining = Content.MaxBlob;
        Dictionary<uint, byte[]> prior = [];
        foreach (var format in formats)
        {
            var data = Read(format, remaining);
            remaining -= data.Length;
            prior.Add(format, data);
        }
        // Delayed rendering may advance the sequence while materializing.
        if (before != GetClipboardSequenceNumber()) throw new InvalidOperationException(error);
        return prior;
    }

    internal static Dictionary<uint, byte[]> Prepare(Content clip)
    {
        var formats = new Dictionary<uint, byte[]>
        {
            [Exclude] = new byte[4], [History] = new byte[4], [Cloud] = new byte[4],
            [Injected] = BitConverter.GetBytes(1)
        };
        if (clip.Data is { Length: > 0 } data)
        {
            switch (clip.Kind)
            {
                case "png": formats.Add(Png, data); break;
                case "webp": formats.Add(Webp, data); break;
                case "html": formats.Add(Html, Content.HtmlClipboard(data)); break;
                case "rtf": formats.Add(Rtf, [.. data, 0]); break;
            }
        }
        if (clip.Text.Contains('\0')) throw new InvalidDataException("Text contains a NUL character.");
        if (clip.Text.Length != 0) formats.Add(Unicode, Content.Utf16.GetBytes(clip.Text + "\0"));
        if (formats.Count == 4) throw new InvalidDataException("No pasteable content.");
        return formats;
    }

    internal static void Replace(Dictionary<uint, byte[]> formats)
    {
        if (!EmptyClipboard()) throw new IOException("Cannot clear the clipboard.");
        foreach (var (format, bytes) in formats)
        {
            nint block = GlobalAlloc(0x42, (nuint)bytes.Length); // GMEM_MOVEABLE | GMEM_ZEROINIT
            if (block == 0) throw new OutOfMemoryException();
            try
            {
                var ptr = GlobalLock(block);
                if (ptr == 0) throw new IOException("Cannot allocate clipboard memory.");
                try { Marshal.Copy(bytes, 0, ptr, bytes.Length); }
                finally { GlobalUnlock(block); }
                if (SetClipboardData(format, block) == 0)
                    throw new IOException("Clipboard update failed.");
                block = 0; // ownership transferred to Windows
            }
            finally { if (block != 0) GlobalFree(block); }
        }
    }

    [DllImport("user32")] internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32")] internal static extern nint GetClipboardOwner();
    [DllImport("user32")] internal static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32")] internal static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32")] private static extern bool CloseClipboard();
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32", SetLastError = true)] private static extern uint EnumClipboardFormats(uint previous);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint handle);
}
