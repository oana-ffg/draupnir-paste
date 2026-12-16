using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal static class Framing
{
    internal const int Limit = 1024 * 1024;

    internal static async Task<string> ReadLineAsync(Stream pipe, CancellationToken token)
    {
        // A single, bounded frame avoids leaving old buffers behind as a stream grows.
        byte[] frame = ArrayPool<byte>.Shared.Rent(Limit);
        try
        {
            int length = 0;
            while (length < Limit)
            {
                int read = await pipe.ReadAsync(frame.AsMemory(length, Limit - length), token);
                if (read == 0) throw new EndOfStreamException();
                int newline = Array.IndexOf(frame, (byte)'\n', length, read);
                length += read;
                if (newline < 0) continue;
                if (newline != length - 1) throw new InvalidDataException("Multiple messages.");
                return Content.Utf8.GetString(frame, 0, newline);
            }
            throw new InvalidDataException("Agent request exceeds limit.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    internal static async Task WriteLineAsync(Stream pipe, string reply, CancellationToken token)
    {
        byte[] frame = Content.Utf8.GetBytes(reply + "\n");
        try { await pipe.WriteAsync(frame, token); }
        finally { CryptographicOperations.ZeroMemory(frame); }
    }
}
