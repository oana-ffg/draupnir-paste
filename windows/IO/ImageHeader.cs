using System;
using System.Buffers.Binary;

namespace Draupnir;

// Image dimensions read from the file header, so an oversized image is refused before decoding.
internal static class ImageHeader
{
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];

    // The size of a PNG or JPEG, or null for anything else or a damaged header.
    internal static (int Width, int Height)? Size(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual(PngSignature) && data[12..16].SequenceEqual("IHDR"u8))
            return Positive(BinaryPrimitives.ReadInt32BigEndian(data[16..]), BinaryPrimitives.ReadInt32BigEndian(data[20..]));
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8) return JpegSize(data);
        return null;
    }

    // Walk the JPEG segments to the first start-of-frame marker.
    private static (int, int)? JpegSize(ReadOnlySpan<byte> data)
    {
        int index = 2;
        while (index + 9 < data.Length)
        {
            if (data[index] != 0xFF) return null;
            byte marker = data[index + 1];
            if (marker == 0xFF)
            {
                index++; // fill byte
                continue;
            }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD8))
            {
                index += 2; // markers without a length
                continue;
            }
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[(index + 2)..]);
            if (length < 2) return null;
            // SOF0–SOF15 except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return Positive(BinaryPrimitives.ReadUInt16BigEndian(data[(index + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(index + 5)..]));
            index += 2 + length;
        }
        return null;
    }

    private static (int, int)? Positive(int width, int height) => width > 0 && height > 0 ? (width, height) : null;
}
