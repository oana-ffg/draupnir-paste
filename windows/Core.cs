using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Stable failure codes of native bridge v2 (docs/bridge.md) that this shell branches on or produces.
internal static class CoreCode
{
    internal const string Error = "error";
    internal const string Invalid = "invalid";
    internal const string TooLarge = "too_large";
    internal const string NotFound = "not_found";
    internal const string Refused = "refused";
    internal const string Expired = "expired";
    internal const string Busy = "busy";
    internal const string Unauthorized = "unauthorized";
    internal const string StorageUnavailable = "storage_unavailable";
    internal const string VaultUnavailable = "vault_unavailable";
    internal const string NewerSchema = "newer_schema";
}

// A failed core operation. Branch on Code; Message is written for people and never holds clip content.
internal sealed class CoreException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

// The 32-byte vault private key in a pinned array, so no compacting GC leaves a copy behind.
internal sealed class VaultKey : IDisposable
{
    internal byte[] Bytes { get; } = GC.AllocateArray<byte>(32, pinned: true);

    // Take ownership of a decrypted key and wipe the source array.
    internal static VaultKey Take(byte[] source)
    {
        try
        {
            if (source.Length != 32) throw new CryptographicException("Invalid vault key.");
            var key = new VaultKey();
            source.CopyTo(key.Bytes, 0);
            return key;
        }
        finally { CryptographicOperations.ZeroMemory(source); }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(Bytes);
}

internal static class Core
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    [DllImport("draupnir_paste_core", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe nint draupnir_call(byte* input);
    [DllImport("draupnir_paste_core", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint draupnir_agent([MarshalAs(UnmanagedType.LPUTF8Str)] string input);
    [DllImport("draupnir_paste_core", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe nint draupnir_vault([MarshalAs(UnmanagedType.LPUTF8Str)] string operation,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string id, byte* privateKey, byte* entryKey);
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

    // `maintain` and `paths` copy and verify files without the core's history lock, so they run
    // outside the gate and never hold up captures, the shelf or agents. A second one meanwhile
    // fails with `busy`.
    public static Task<JsonElement> FileWorkAsync(object request) => Task.Run(() => Call(request));

    // List, reveal or rescue vault entries through the native entry point, which keeps
    // the private key out of JSON. Pass an empty id to list.
    public static Task<JsonElement> VaultAsync(string operation, string id, VaultKey key) => Serialized(() =>
    {
        unsafe
        {
            fixed (byte* privateKey = key.Bytes) return Reply(draupnir_vault(operation, id, privateKey, null));
        }
    });

    private static unsafe JsonElement Call(object request)
    {
        using var buffer = new MemoryStream();
        JsonSerializer.Serialize(buffer, request, Options);
        buffer.WriteByte(0);
        try
        {
            fixed (byte* bytes = buffer.GetBuffer()) return Reply(draupnir_call(bytes));
        }
        finally { CryptographicOperations.ZeroMemory(buffer.GetBuffer()); }
    }

    private static unsafe JsonElement Reply(nint reply)
    {
        if (reply == 0) throw new CoreException(CoreCode.Error, "The core returned no reply.");
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)reply));
            if (!value.Flag("ok"))
                throw new CoreException(value.Text("code") is { Length: > 0 } code ? code : CoreCode.Error, value.Text("error"));
            return value;
        }
        finally { draupnir_free(reply); }
    }

    public static string Text(this JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    public static bool Flag(this JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.True;
    public static long Number(this JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number) ? number : 0;
    // A reply's `problems`: conditions that did not stop the operation, each a code and a message.
    public static List<(string Code, string Message)> Problems(this JsonElement reply) =>
        reply.TryGetProperty("problems", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(problem => (problem.Text("code"), problem.Text("message"))).ToList()
            : [];
}
