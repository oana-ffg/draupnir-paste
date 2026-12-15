using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Draupnir;

// What cards and capture notices say, shared with the macOS drawer (SHELLS §4).
internal static class CardText
{
    internal const int MaxLabelBytes = 128;

    // A label too long for the core, or null. The core judges the rest, such as credential-like labels.
    internal static string? LabelProblem(string label) =>
        Encoding.UTF8.GetByteCount(label) > MaxLabelBytes ? $"A label can have at most {MaxLabelBytes} bytes." : null;

    // Generate password takes any length the core's `generate` accepts.
    internal const int MinPasswordLength = 12, MaxPasswordLength = 128, DefaultPasswordLength = 24;

    // A typed password length: plain digits within the core's range, or null.
    internal static int? PasswordLength(string text) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int length) &&
        length is >= MinPasswordLength and <= MaxPasswordLength ? length : null;

    internal static bool IsImage(string kind) => kind is "png" or "webp" or "jpeg";

    internal static string Outcome(System.Text.Json.JsonElement row)
    {
        string outcome = row.Text("outcome");
        if (row.Text("op") != "paste-once" || outcome != "ok") return outcome.Length == 0 ? "running" : outcome;
        return row.Text("delivery") switch
        {
            "refused" => "refused · " + row.Text("code"),
            "delivered" => "data requested",
            "not_requested" => "no request observed",
            _ => "approved · result unknown"
        };
    }

    // A private clip, masked: its length from the list preview, which stops at 512 characters.
    internal static string PrivateMask(string kind, string preview)
    {
        if (IsImage(kind)) return "•••••• · Image · Possible secret";
        int count = new StringInfo(preview).LengthInTextElements;
        return $"•••••• · {(count < 512 ? count.ToString(CultureInfo.CurrentCulture) : "512+")} characters · Possible secret";
    }

    internal static string VaultCard(string kind) => kind == "password" ? "Generated password" : "Protected " + kind;

    // Said once when a copy does not land in ordinary history, so it never just disappears.
    internal static string? ClassNotice(string verdict) => verdict switch
    {
        "private" => "Kept on this computer only as a possible secret.",
        "secret" => "Moved to the Sensitive Vault.",
        _ => null
    };

    // The device dot: the macOS hue hash of the device label's UTF-8 bytes, at saturation 0.55
    // and full brightness, so a device has the same colour on both desktops.
    internal static (byte Red, byte Green, byte Blue) DeviceColor(string device)
    {
        int hue = Encoding.UTF8.GetBytes(device).Aggregate(0, (hash, value) => (hash * 31 + value) % 360);
        const double saturation = 0.55;
        double sector = hue / 60.0, fraction = sector - Math.Floor(sector);
        double low = 1 - saturation, falling = 1 - fraction * saturation, rising = 1 - (1 - fraction) * saturation;
        var (red, green, blue) = (int)sector switch
        {
            0 => (1.0, rising, low),
            1 => (falling, 1.0, low),
            2 => (low, 1.0, rising),
            3 => (low, falling, 1.0),
            4 => (rising, low, 1.0),
            _ => (1.0, low, falling)
        };
        static byte Channel(double value) => (byte)Math.Round(value * 255);
        return (Channel(red), Channel(green), Channel(blue));
    }
}
