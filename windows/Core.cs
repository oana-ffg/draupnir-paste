using System;
using System.Buffers;
using System.Buffers.Text;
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
internal sealed class CoreException(string code, string message, int? currentDays = null) : Exception(code switch
{
    "update_required" => "The relay requires a newer Draupnir. Update this app to resume sync.",
    "worker_outdated" => "The relay does not support sync protocol v2. Update the sync Worker first.",
    "account_key_mismatch" => "The encryption key does not match this relay account. Check the pairing before syncing again.",
    "account_unverified" => "The relay has no key check for this account. Sync a previously paired device first.",
    _ => message
})
{
    internal string Code { get; } = code;
    internal int? CurrentDays { get; } = currentDays;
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

    private readonly object gate = new();
    private bool disposed;
    private int leases;

    // Disposal closes admission immediately without blocking the dispatcher.
    // Already admitted native calls finish before their pinned bytes are wiped.
    internal T Use<T>(Func<byte[], T> invoke)
    {
        lock (gate)
        {
            if (disposed) throw new OperationCanceledException();
            leases++;
        }
        try { return invoke(Bytes); }
        finally
        {
            lock (gate)
                if (--leases == 0 && disposed) CryptographicOperations.ZeroMemory(Bytes);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (leases == 0) CryptographicOperations.ZeroMemory(Bytes);
        }
    }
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

    public static Task<string> AgentAsync(string request, Func<string?>? beforeDispatch = null) => Serialized(() =>
    {
        if (request.Contains('\0')) throw new InvalidDataException("Invalid agent request.");
        if (beforeDispatch?.Invoke() is { } refusal) return refusal;
        nint reply = draupnir_agent(request);
        try { return Marshal.PtrToStringUTF8(reply) ?? throw new InvalidDataException("Missing reply."); }
        finally { if (reply != 0) draupnir_free(reply); }
    });

    // A network wait must never block captures or IPC. The Rust sync mutex
    // serializes these operations and only holds the store during local work.
    public static Task<JsonElement> SyncAsync(object request) => Task.Run(() => Call(request));

    public static Task<JsonElement> CallAsync(object request, CancellationToken token = default) => Serialized(() =>
    {
        token.ThrowIfCancellationRequested();
        return Call(request);
    });

    // Hold the same gate as deposits through the final count, challenge and proof. There is
    // no ML-KEM key on Windows. The replacement private key never goes through JSON.
    internal static Task ResetVaultAsync(long expectedEntries, VaultKey key, CancellationToken token = default) => Serialized(() =>
    {
        long count = Call(new { op = "vaultSummary" }).GetProperty("count").GetInt64();
        if (count != expectedEntries) throw new VaultChangedException(count);
        string id = Call(new { op = "vaultResetChallenge" }).Text("id");
        token.ThrowIfCancellationRequested();
        try { return Vault("vaultReset", id, key); }
        catch (CoreException ex) when (ex.Code == CoreCode.Error)
        {
            // The core could have committed before the reply failed. Keep the staged key.
            throw new IOException("The reset outcome is unknown. Restart Draupnir to check the vault binding.", ex);
        }
    });

    // A new vault key pair. The private key goes from the core's reply straight into a pinned
    // array; it never becomes a managed string, and the core wipes its reply when it is freed.
    public static Task<(VaultKey Private, byte[] Public)> KeypairAsync() => Serialized(() =>
    {
        unsafe
        {
            fixed (byte* request = "{\"op\":\"keypair\"}\0"u8)
            {
                nint reply = draupnir_call(request);
                if (reply == 0) throw new CoreException(CoreCode.Error, "The core returned no reply.");
                try { return ParseKeypair(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)reply)); }
                finally { draupnir_free(reply); }
            }
        }
    });

    // A `keypair` reply: {"ok":true,"privateKey":<Base64>,"publicKey":<Base64>} or a failure.
    internal static (VaultKey Private, byte[] Public) ParseKeypair(ReadOnlySpan<byte> reply)
    {
        var key = new VaultKey();
        try
        {
            var reader = new Utf8JsonReader(reply);
            bool ok = false, havePrivate = false;
            byte[]? publicKey = null;
            string code = CoreCode.Error, error = "The core's key pair reply is invalid.";
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                string name = reader.GetString()!;
                reader.Read();
                switch (name)
                {
                    case "ok": ok = reader.TokenType == JsonTokenType.True; break;
                    case "code" when reader.TokenType == JsonTokenType.String: code = reader.GetString()!; break;
                    case "error" when reader.TokenType == JsonTokenType.String: error = reader.GetString()!; break;
                    case "publicKey" when reader.TokenType == JsonTokenType.String: publicKey = reader.GetBytesFromBase64(); break;
                    case "privateKey" when reader.TokenType == JsonTokenType.String && !reader.ValueIsEscaped:
                        havePrivate = Base64.DecodeFromUtf8(reader.ValueSpan, key.Bytes, out _, out int written) == OperationStatus.Done && written == 32;
                        break;
                }
            }
            if (!ok) throw new CoreException(code, error);
            if (!havePrivate || publicKey is not { Length: 32 }) throw new CoreException(CoreCode.Error, "The core's key pair reply is invalid.");
            return (key, publicKey);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    // `maintain` and `paths` copy and verify files without the core's history lock, so they run
    // outside the gate and never hold up captures, the shelf or agents. A second one meanwhile
    // fails with `busy`.
    public static Task<JsonElement> FileWorkAsync(object request, CancellationToken token = default) => Task.Run(() => Call(request), token);

    // List, reveal or rescue vault entries through the native entry point, which keeps
    // the private key out of JSON. Pass an empty id to list.
    public static Task<JsonElement> VaultAsync(string operation, string id, VaultKey key, CancellationToken token = default) => Serialized(() =>
    {
        token.ThrowIfCancellationRequested();
        return Vault(operation, id, key);
    });

    private static unsafe JsonElement Vault(string operation, string id, VaultKey key) => key.Use(bytes =>
    {
        fixed (byte* privateKey = bytes) return Reply(draupnir_vault(operation, id, privateKey, null));
    });

    private static unsafe JsonElement Call(object request)
    {
        using var buffer = new MemoryStream();
        try
        {
            JsonSerializer.Serialize(buffer, request, Options);
            buffer.WriteByte(0);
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
                throw new CoreException(value.Text("code") is { Length: > 0 } code ? code : CoreCode.Error, value.Text("error"),
                    value.TryGetProperty("days", out var days) && days.TryGetInt32(out int current) ? current : null);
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
