using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal static class Framing
{
    internal const int Limit = 1024 * 1024;

    internal static async Task<string> ReadLineAsync(Stream pipe, CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        using var request = new MemoryStream();
        while (request.Length < Limit)
        {
            int read = await pipe.ReadAsync(buffer, token);
            if (read == 0) throw new EndOfStreamException();
            int newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (newline >= 0 && newline != read - 1) throw new InvalidDataException("Multiple messages.");
            request.Write(buffer, 0, newline == -1 ? read : newline);
            if (newline >= 0 && request.Length < Limit)
                return Content.Utf8.GetString(request.GetBuffer(), 0, (int)request.Length);
        }
        throw new InvalidDataException("Agent request exceeds limit.");
    }
}
