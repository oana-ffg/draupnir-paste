using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Draupnir;

// The sync configuration the core returns (an opaque JSON object that holds the relay's origin
// and this device's credential), read only for what the shell shows or compares.
internal static class SyncAccount
{
    // The relay's HTTPS origin, or null when the configuration cannot be read.
    internal static string? Origin(string config)
    {
        try { return ValidateOrigin(JsonSerializer.Deserialize<JsonElement>(config).Text("url")); }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { return null; }
    }

    // An HTTPS origin without credentials, path or query, as typed for a new account.
    internal static string ValidateOrigin(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath != "/" ||
            !url.GetLeftPart(UriPartial.Authority).Equals(address.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Enter an HTTPS origin without credentials, path or query.");
        return url.GetLeftPart(UriPartial.Authority);
    }

    // Pairing tickets are valid inputs to join, never saved credentials. Match the core's
    // stored configuration and hash the credential independently of JSON formatting.
    internal static bool Valid(Preferences value)
    {
        if (value.SyncConfig is not { Length: <= 8192 } config || Origin(config) == null) return false;
        using var doc = JsonDocument.Parse(config);
        var obj = doc.RootElement;
        return obj.GetPropertyCount() == 4 && Guid.TryParseExact(obj.Text("deviceId"), "D", out var device) &&
            Guid.TryParseExact(value.DeviceId, "D", out var saved) &&
            device == saved && Key(obj.Text("root")) && Key(obj.Text("token")) &&
            (value.EnrollmentDigest == null || Key(value.EnrollmentDigest));
    }

    private static bool Key(string input)
    {
        Span<byte> bytes = stackalloc byte[32];
        try { return input.Length == 44 && Convert.TryFromBase64String(input, bytes, out int count) && count == 32; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string Digest(string config, string field = "token")
    {
        using var doc = JsonDocument.Parse(config);
        byte[] bytes = Encoding.UTF8.GetBytes(doc.RootElement.Text(field));
        try { return Convert.ToHexString(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
