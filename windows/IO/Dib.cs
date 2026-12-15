using System;
using System.Buffers.Binary;

namespace Draupnir;

// An image in the clipboard formats ordinary Windows apps read.
internal sealed record ConvertedImage(byte[] Png, byte[] Dib)
{
    internal ClipboardData Payload(uint pngFormat)
    {
        if (Dib.Length is <= 124 or > ImagePolicy.MaxDib || Png.Length > Content.MaxBlob)
            throw new System.IO.InvalidDataException("Invalid clipboard image size.");
        var payload = new ClipboardData([]);
        if (Png.Length != 0) payload.Formats.Add((pngFormat, Png));
        payload.Formats.Add((ClipboardFormats.DibV5, Dib));
        return payload;
    }
}

internal static class Dib
{
    private const int HeaderSize = 124;

    // A CF_DIBV5 (BITMAPV5HEADER + pixels, no file header) from top-down 32-bit BGRA pixels with
    // straight alpha. Rows are stored bottom-up, as most readers expect.
    internal static byte[] V5(int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4 != bgra.Length)
            throw new ArgumentException("The pixel buffer does not match the image size.", nameof(bgra));
        int stride = width * 4;
        var dib = new byte[checked(HeaderSize + bgra.Length)];
        var header = dib.AsSpan(0, HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header, HeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height); // positive: bottom-up
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], 1); // planes
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], 32); // bits per pixel
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 3); // BI_BITFIELDS
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], bgra.Length);
        BinaryPrimitives.WriteInt32LittleEndian(header[24..], 2835); // 72 DPI, in pixels per metre
        BinaryPrimitives.WriteInt32LittleEndian(header[28..], 2835);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], 0x00FF0000); // red mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[44..], 0x0000FF00); // green mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[48..], 0x000000FF); // blue mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[52..], 0xFF000000); // alpha mask
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], 0x73524742); // LCS_sRGB
        BinaryPrimitives.WriteUInt32LittleEndian(header[108..], 4); // LCS_GM_IMAGES
        for (int row = 0; row < height; row++)
            bgra.Slice(row * stride, stride).CopyTo(dib.AsSpan(HeaderSize + (height - 1 - row) * stride, stride));
        return dib;
    }
}
