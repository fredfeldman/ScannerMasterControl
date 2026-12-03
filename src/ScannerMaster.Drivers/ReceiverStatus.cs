namespace ScannerMaster.Drivers;

/// <summary>
/// What a driver read from its scanner in one poll, in the app's terms. Volume and squelch are on the
/// app's scale (0-29 and 0-19, as on the SDS); drivers convert from their own ranges.
/// </summary>
public sealed record ReceiverStatus
{
    /// <summary>Shown as the scanner's mode, e.g. "Scan", "Hold", "VFO".</summary>
    public string Mode { get; init; } = "Scan";

    public string? System { get; init; }
    public string? Department { get; init; }

    /// <summary>Channel name; when null the frequency (or talkgroup) is used as the name.</summary>
    public string? Channel { get; init; }

    public long? FrequencyHz { get; init; }
    public string? Modulation { get; init; }

    /// <summary>Talkgroup for a trunked call; null on a conventional channel.</summary>
    public string? Tgid { get; init; }

    public string? UnitId { get; init; }
    public string? Service { get; init; }

    /// <summary>Squelch open: a transmission is being heard.</summary>
    public bool Receiving { get; init; }

    /// <summary>0-5 bars.</summary>
    public int? SignalBars { get; init; }

    public int? RssiDbm { get; init; }
    public int? Volume { get; init; }
    public int? Squelch { get; init; }
    public bool Hold { get; init; }

    /// <summary>The CTCSS tone, DCS code or P25 NAC the scanner detected, when it reports one.</summary>
    public Uniden.Protocol.SubAudio? SubAudio { get; init; }

    /// <summary>Text lines from the scanner's own display, when it reports them.</summary>
    public IReadOnlyList<string> Lines { get; init; } = [];
}

/// <summary>Converts between the app's volume/squelch scale and a driver's own range.</summary>
public static class Levels
{
    public const int AppMaxVolume = 29;
    public const int AppMaxSquelch = 19;

    public static int ToApp(int value, int max, int appMax) =>
        max <= 0 ? 0 : (int)Math.Round(Math.Clamp(value, 0, max) * (double)appMax / max);

    public static int FromApp(int value, int max, int appMax) =>
        (int)Math.Round(Math.Clamp(value, 0, appMax) * (double)max / appMax);
}
