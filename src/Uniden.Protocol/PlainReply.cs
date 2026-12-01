using System.Globalization;

namespace Uniden.Protocol;

/// <summary>A comma-separated single-line reply, e.g. "VOL,5" or "DTM,1,2026,12,1,10,5,20,1".</summary>
public sealed class PlainReply
{
    private PlainReply(string raw, string command, IReadOnlyList<string> fields)
    {
        Raw = raw;
        Command = command;
        Fields = fields;
    }

    public string Raw { get; }

    /// <summary>The 3-letter echo ("ERR" for an unknown command).</summary>
    public string Command { get; }

    /// <summary>Everything after the command, split on commas. Fields are not trimmed.</summary>
    public IReadOnlyList<string> Fields { get; }

    /// <summary>Unknown command.</summary>
    public bool IsError => Command == "ERR";

    /// <summary>Command known but rejected (bad/missing arguments, wrong mode).</summary>
    public bool IsNg => Raw == "NG" || (Fields.Count == 1 && Fields[0] == "NG");

    public bool IsOk => Fields.Count == 1 && Fields[0] == "OK";

    public string? Field(int i) => i < Fields.Count ? Fields[i] : null;

    public static PlainReply Parse(string line)
    {
        var parts = line.Split(',');
        return new PlainReply(line, parts[0].Trim().ToUpperInvariant(), parts.Skip(1).ToList());
    }

    /// <summary>Throws <see cref="ScannerCommandException"/> on ERR/NG or an unexpected echo.</summary>
    public PlainReply EnsureSuccess(string expectedCommand)
    {
        if (IsError) throw new ScannerCommandException(expectedCommand, Raw, "unknown command (ERR)");
        if (IsNg) throw new ScannerCommandException(expectedCommand, Raw, "rejected (NG)");
        if (!string.Equals(Command, expectedCommand, StringComparison.OrdinalIgnoreCase))
            throw new ScannerCommandException(expectedCommand, Raw, $"unexpected reply '{Command}'");
        return this;
    }
}

public sealed class ScannerCommandException(string command, string reply, string reason)
    : Exception($"{command}: {reason}. Reply: {reply}")
{
    public string CommandName { get; } = command;
    public string Reply { get; } = reply;
}

/// <summary>Typed views of plain replies confirmed on SDS200 firmware 1.23.01.</summary>
public static class Replies
{
    /// <summary>"MDL,SDS200" → "SDS200".</summary>
    public static string Model(PlainReply r) => r.EnsureSuccess("MDL").Field(0)?.Trim() ?? "";

    /// <summary>"VER,Version 1.23.01" → "1.23.01".</summary>
    public static string Version(PlainReply r)
    {
        var v = r.EnsureSuccess("VER").Field(0)?.Trim() ?? "";
        return v.StartsWith("Version ", StringComparison.OrdinalIgnoreCase) ? v[8..].Trim() : v;
    }

    /// <summary>"VOL,5" → 5.</summary>
    public static int Volume(PlainReply r) => RequireInt(r.EnsureSuccess("VOL"), 0);

    /// <summary>"SQL,2" → 2.</summary>
    public static int Squelch(PlainReply r) => RequireInt(r.EnsureSuccess("SQL"), 0);

    /// <summary>"PWR,-999,07704062" → (null, 770406200 Hz).</summary>
    public static (int? RssiDbm, long? FrequencyHz) Power(PlainReply r)
    {
        r.EnsureSuccess("PWR");
        return (UnidenValues.ParseRssi(r.Field(0)), UnidenValues.ParseFrequency100Hz(r.Field(1)));
    }

    /// <summary>"DTM,&lt;dst&gt;,YYYY,MM,DD,hh,mm,ss,&lt;rtc ok&gt;" → scanner local time.</summary>
    public static ScannerClock DateTime(PlainReply r)
    {
        r.EnsureSuccess("DTM");
        var n = Enumerable.Range(0, 8).Select(i => UnidenValues.ParseInt(r.Field(i))).ToArray();
        System.DateTime? local = null;
        if (n[1] is { } y && n[2] is { } mo && n[3] is { } d && n[4] is { } h && n[5] is { } mi && n[6] is { } s)
        {
            try { local = new System.DateTime(y, mo, d, h, mi, s, DateTimeKind.Unspecified); }
            catch (ArgumentOutOfRangeException) { /* scanner clock not set */ }
        }
        return new ScannerClock(local, DaylightSaving: n[0] == 1, RtcOk: n[7] == 1);
    }

    /// <summary>"LCR,lat,lon,range" → location in decimal degrees and range in miles.</summary>
    public static ScannerLocation Location(PlainReply r)
    {
        r.EnsureSuccess("LCR");
        return new ScannerLocation(ParseDouble(r.Field(0)), ParseDouble(r.Field(1)), ParseDouble(r.Field(2)));
    }

    /// <summary>
    /// "FQK,s0,s1,...,s99" → one state per favorites quick key 0-99.
    /// Confirmed: 100 values, all 0 when no favorites list has a quick key. The meaning of 1 and 2 is [verify].
    /// </summary>
    public static IReadOnlyList<QuickKeyState> FavoritesQuickKeys(PlainReply r)
    {
        r.EnsureSuccess("FQK");
        return r.Fields.Select(f => UnidenValues.ParseInt(f) switch
        {
            1 => QuickKeyState.On,
            2 => QuickKeyState.Off,
            _ => QuickKeyState.NotAssigned,
        }).ToList();
    }

    private static int RequireInt(PlainReply r, int field) =>
        UnidenValues.ParseInt(r.Field(field)) ?? throw new ScannerCommandException(r.Command, r.Raw, $"field {field} is not a number");

    private static double? ParseDouble(string? s) =>
        double.TryParse(s?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>Quick key status as reported by FQK. NotAssigned = 0 is confirmed; On = 1 / Off = 2 is [verify].</summary>
public enum QuickKeyState
{
    NotAssigned = 0,
    On = 1,
    Off = 2,
}

public sealed record ScannerClock(System.DateTime? Local, bool DaylightSaving, bool RtcOk);

public sealed record ScannerLocation(double? Latitude, double? Longitude, double? RangeMiles);
