using System.Globalization;

namespace Uniden.Protocol;

/// <summary>Parsers for the value conventions the SDS firmware uses in replies and XML attributes.</summary>
public static class UnidenValues
{
    /// <summary>0xFFFFFFFF: "nothing selected" (e.g. no department/TGID while scanning).</summary>
    public const uint NoIndex = uint.MaxValue;

    /// <summary>RSSI placeholder meaning "no reading".</summary>
    public const int NoRssi = -999;

    public static uint? ParseIndex(string? s) =>
        uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v != NoIndex ? v : null;

    public static bool? ParseOnOff(string? s) => s?.Trim() switch
    {
        "On" or "ON" or "on" => true,
        "Off" or "OFF" or "off" => false,
        _ => null,
    };

    public static int? ParseInt(string? s) =>
        int.TryParse(s?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>RSSI in dBm, or null for the -999 placeholder.</summary>
    public static int? ParseRssi(string? s) => ParseInt(s) is { } v && v != NoRssi ? v : null;

    /// <summary>Parses "&#160;774.568750MHz" (XML attributes) into Hz.</summary>
    public static long? ParseFrequencyHz(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        decimal scale = 1_000_000m;
        if (t.EndsWith("MHz", StringComparison.OrdinalIgnoreCase)) t = t[..^3];
        else if (t.EndsWith("kHz", StringComparison.OrdinalIgnoreCase)) { t = t[..^3]; scale = 1_000m; }
        return decimal.TryParse(t.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v > 0
            ? (long)Math.Round(v * scale)
            : null;
    }

    /// <summary>Parses the 8-digit plain-reply frequency (units of 100 Hz, e.g. "07704062" = 770.4062 MHz) into Hz.</summary>
    public static long? ParseFrequency100Hz(string? s) =>
        long.TryParse(s?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? v * 100 : null;

    /// <summary>Strips a display prefix such as "TGID:" or "UID:". Returns null for placeholders like "---".</summary>
    public static string? StripPrefix(string? s, string prefix)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim();
        if (t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) t = t[prefix.Length..].Trim();
        return t.Length == 0 || t.Trim('-').Length == 0 ? null : t;
    }
}
