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

    // A clipboard DIB has no BITMAPFILEHEADER. Accept only packed true-color
    // bitmaps and reject linked/embedded profiles (no path access by a codec).
    internal static byte[] WrapBitmap(byte[] dib)
    {
        if (dib.Length < 40) throw new InvalidDataException("Incomplete image header.");
        int field(int offset) => BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(offset));
        int size = field(0), width = field(4), height = field(8), compression = field(16);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        if (size is not (40 or 108 or 124) || size > dib.Length || width <= 0 ||
            height == 0 || (long)width * Math.Abs((long)height) > 16_777_216 ||
            bits is not (24 or 32) || compression is not (0 or 3) || field(32) != 0 ||
            (size >= 108 && field(56) is 0x4c494e4b or 0x4d424544) ||
            (size == 124 && (field(112) != 0 || field(116) != 0)))
            throw new InvalidDataException("Unsupported image format.");
        int offset = size + (size == 40 && compression == 3 ? 12 : 0);
        if (offset + ((width * bits + 31L) / 32 * 4) * Math.Abs((long)height) > dib.Length)
            throw new InvalidDataException("Incomplete image.");
        byte[] bmp = new byte[dib.Length + 14];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), offset + 14);
        dib.CopyTo(bmp, 14);
        return bmp;
    }
}
