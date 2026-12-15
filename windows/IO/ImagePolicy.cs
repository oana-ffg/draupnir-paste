using System;
using System.IO;
using System.Threading.Tasks;

namespace Draupnir;

internal static class ImagePolicy
{
    internal const int MaxPixels = 24_000_000;
    internal const int MaxDib = MaxPixels * 4 + 124;

    // Floor both dimensions, including the extreme aspect ratio where a scaled side would be
    // less than one pixel. Round-to-nearest can overshoot the pipe's hard pixel limit.
    internal static (uint Width, uint Height) Size(uint width, uint height, double scale)
    {
        uint Side(uint side) => Math.Clamp((uint)(side * scale), 1U, MaxPixels);
        return (Side(width), Side(height));
    }

    // Only freshly encoded pixels can leave the decoder. Never forward the source container,
    // ancillary metadata or additional frames, including when a single frame fits unchanged.
    internal static async Task<(byte Kind, byte[] Data)> StillAsync(bool jpeg, Func<bool, Task<byte[]>> encode)
    {
        if (!jpeg && await encode(false) is { Length: > 0 and <= Content.MaxBlob } png) return (2, png);
        if (await encode(true) is { Length: > 0 and <= Content.MaxBlob } data) return (4, data);
        throw new InvalidDataException("The image exceeds 25 MiB even as JPEG.");
    }

    // An empty frame means the optional PNG did not fit. Never advertise that frame.
    internal static byte[] OptionalPng(MemoryStream output) => output.Length <= Content.MaxBlob ? output.ToArray() : [];
}
