using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal static class Core
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [DllImport("draupnir_paste_core", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe nint draupnir_call(byte* input);
    [DllImport("draupnir_paste_core", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint draupnir_agent([MarshalAs(UnmanagedType.LPUTF8Str)] string input);
    [DllImport("draupnir_paste_core", CallingConvention = CallingConvention.Cdecl)]
    private static extern void draupnir_free(nint response);

    private static async Task<T> Serialized<T>(Func<T> invoke)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(invoke).ConfigureAwait(false); }
        finally { Gate.Release(); }
    }

    public static Task<string> AgentAsync(string request) => Serialized(() =>
    {
        if (request.Contains('\0')) throw new InvalidDataException("Invalid agent request.");
        nint reply = draupnir_agent(request);
        try { return Marshal.PtrToStringUTF8(reply) ?? throw new InvalidDataException("Missing reply."); }
        finally { if (reply != 0) draupnir_free(reply); }
    });

    // A network wait must never block captures or IPC. The Rust sync mutex
    // serializes these operations and only holds the store during local work.
    public static Task<JsonElement> SyncAsync(object request) => Task.Run(() => Call(request));

    public static Task<JsonElement> CallAsync(object request) => Serialized(() => Call(request));

    private static unsafe JsonElement Call(object request)
    {
        using var buffer = new MemoryStream();
        JsonSerializer.Serialize(buffer, request, Options);
        buffer.WriteByte(0);
        nint reply = 0;
        try
        {
            fixed (byte* bytes = buffer.GetBuffer()) reply = draupnir_call(bytes);
            if (reply == 0) throw new InvalidDataException("Missing reply.");
            var value = JsonSerializer.Deserialize<JsonElement>(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)reply));
            if (!value.Flag("ok")) throw new InvalidOperationException(value.Text("error"));
            return value;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.GetBuffer());
            if (reply != 0) draupnir_free(reply);
        }
    }

    public static string Text(this JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    public static bool Flag(this JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.True;
}
