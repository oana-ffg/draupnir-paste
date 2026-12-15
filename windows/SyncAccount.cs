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

    // Names one credential without holding it: what the account ledger keeps for forgotten,
    // revoked and rate-limited accounts.
    internal static string Digest(string config) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(config)));
}
