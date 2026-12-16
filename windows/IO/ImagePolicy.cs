using System;
using System.IO;
using System.Threading.Tasks;

namespace Draupnir;

internal static class ImagePolicy
{
    // The byte codes are internal to the image worker. Only PNG and JPEG
    // are emitted for storage, regardless of the input container.
    private static readonly string[] Kinds = ["", "dib", "png", "webp", "jpeg", "heic", "tiff"];
    internal static bool IsImage(string kind) => Array.IndexOf(Kinds, kind) > 0;
    internal static byte KindCode(string kind) => Array.IndexOf(Kinds, kind) is var code and > 0
        ? (byte)code
        : throw new InvalidDataException("Unknown image format.");
    internal static string InputKind(int code) => code > 0 && code < Kinds.Length
        ? Kinds[code]
        : throw new InvalidDataException("Unknown image code.");

    // One full BGRA bitmap including a padded V5 header must fit the empty capture queue.
    internal const int InputLimit = 256 * 1024 * 1024 + 128;
    internal const int EncodedLimit = 64 * 1024 * 1024;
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
    internal static async Task<(byte Kind, byte[] Data)> StillAsync(string input, Func<bool, Task<byte[]>> encode)
    {
        if (input is not ("jpeg" or "heic") && await encode(false) is { Length: > 0 and <= Content.MaxBlob } png) return (2, png);
        if (await encode(true) is { Length: > 0 and <= Content.MaxBlob } data) return (4, data);
        throw new InvalidDataException("The image exceeds 25 MiB even as JPEG.");
    }

    // An empty frame means the optional PNG did not fit. Never advertise that frame.
    internal static byte[] OptionalPng(MemoryStream output) => output.Length <= Content.MaxBlob ? output.ToArray() : [];
}
