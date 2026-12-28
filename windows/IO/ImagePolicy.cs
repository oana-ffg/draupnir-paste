using System;
using System.IO;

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
}
