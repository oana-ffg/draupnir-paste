using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Draupnir;

internal sealed record Content(string Kind, string Text, byte[]? Data = null)
{
    internal const int MaxBlob = 25 * 1024 * 1024;
    internal const int MaxText = 1024 * 1024;
    // The largest clipboard bitmap read; larger images are stored downscaled.
    internal const long MaxBitmapPixels = (ImagePolicy.InputLimit - 128) / 4;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal static readonly UnicodeEncoding Utf16 = new(false, false, true);

    internal static Content FromItem(JsonElement item) => new(
        item.GetProperty("kind").GetString()!,
        item.GetProperty("text").GetString()!,
        item.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
            ? data.GetBytesFromBase64() : null);

    internal static string Classify(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return "url";
        return Regex.IsMatch(value, @"\A#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})\z",
            RegexOptions.CultureInvariant) ? "color" : "text";
    }

    internal static string DecodeText(byte[] bytes)
    {
        for (int i = 0; i + 1 < bytes.Length; i += 2)
            if (bytes[i] == 0 && bytes[i + 1] == 0)
                return Utf16.GetString(bytes, 0, i);
        throw new InvalidDataException("Missing text terminator.");
    }

    // Recognize a bounded RTF envelope, without interpreting the document. Discard
    // allocation padding after the terminator. Fall back to plain text on bad framing.
    internal static byte[]? RtfDocument(byte[] bytes)
    {
        int end = Array.IndexOf(bytes, (byte)0);
        ReadOnlySpan<byte> document = bytes.AsSpan(0, end < 0 ? bytes.Length : end);
        if (!document.StartsWith("{\\rtf1"u8) || !document.TrimEnd(" \r\n\t"u8).EndsWith("}"u8)) return null;
        return end < 0 ? bytes : bytes[..end];
    }

    // CF_HTML uses byte offsets, including its own ASCII header. Only retain the
    // fragment so a clip from another OS never contains Windows-only framing.
    internal static byte[] HtmlFragment(byte[] bytes)
    {
        var header = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        int Offset(string field)
        {
            foreach (var line in header.Split(['\r', '\n']))
                if (line.StartsWith(field, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line.AsSpan(field.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                    return n;
            throw new InvalidDataException("Invalid HTML clipboard header.");
        }
        int start = Offset("StartFragment:"), end = Offset("EndFragment:");
        if (start < 0 || start >= end || end > bytes.Length)
            throw new InvalidDataException("Invalid HTML fragment bounds.");
        try { Utf8.GetCharCount(bytes, start, end - start); }
        catch (DecoderFallbackException) { throw new InvalidDataException("The HTML fragment is not UTF-8."); }
        return bytes[start..end];
    }

    internal static byte[] HtmlClipboard(byte[] fragment)
    {
        const string prefix = "<html><body><!--StartFragment-->";
        const string suffix = "<!--EndFragment--></body></html>";
        static string Header(int start, int end) => FormattableString.Invariant(
            $"Version:1.0\r\nStartHTML:{start:D10}\r\nEndHTML:{end:D10}\r\nStartFragment:{start+prefix.Length:D10}\r\nEndFragment:{end-suffix.Length:D10}\r\n");
        int start = Header(0, suffix.Length).Length;
        var end = checked(start + prefix.Length + fragment.Length + suffix.Length);
        return [.. Encoding.ASCII.GetBytes(Header(start, end) + prefix), .. fragment, .. Encoding.ASCII.GetBytes(suffix), 0];
    }

    // A clipboard DIB has no BITMAPFILEHEADER. Accept uncompressed and bit-field bitmaps of 1 to 32
    // bits per pixel up to MaxBitmapPixels, and reject linked or embedded colour profiles (no path
    // access by a codec).
    internal const int BitmapHeaderSize = 14;
    internal static byte[] BitmapHeader(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40) throw new InvalidDataException("Incomplete image header.");
        static int Field(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
        int size = Field(dib, 0), width = Field(dib, 4), height = Field(dib, 8);
        int compression = Field(dib, 16), colors = Field(dib, 32);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        int palette = bits <= 8 ? 1 << bits : 256;
        if (size is not (40 or 108 or 124) || size > dib.Length || width <= 0 ||
            height == 0 || (long)width * Math.Abs((long)height) > MaxBitmapPixels ||
            bits is not (1 or 4 or 8 or 16 or 24 or 32) || !(compression == 0 || (compression == 3 && bits is 16 or 32)) ||
            colors < 0 || colors > palette ||
            (size >= 108 && Field(dib, 56) is 0x4c494e4b or 0x4d424544) ||
            (size == 124 && (Field(dib, 112) != 0 || Field(dib, 116) != 0)))
            throw new InvalidDataException("Unsupported image format.");
        // Bit masks follow a 40-byte header; a colour table follows the header and the masks.
        long table = (bits <= 8 && colors == 0 ? palette : colors) * 4L;
        long offset = size + (size == 40 && compression == 3 ? 12 : 0) + table;
        if (offset + ((width * (long)bits + 31) / 32 * 4) * Math.Abs((long)height) > dib.Length)
            throw new InvalidDataException("Incomplete image.");
        byte[] header = new byte[BitmapHeaderSize];
        "BM"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), checked(dib.Length + header.Length));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(10), (int)offset + header.Length);
        return header;
    }
}
