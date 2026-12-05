using System.Globalization;

namespace Uniden.Protocol;

/// <summary>Key press modes for KEY.</summary>
public enum KeyMode
{
    Press,   // P
    Long,    // L
    Hold,    // H (press and hold until Release)
    Release, // R
}

/// <summary>What AVD does to an item.</summary>
public enum AvoidMode
{
    Permanent = 1,
    Temporary = 2,
    Stop = 3,
}

/// <summary>
/// Builders for command lines (without the trailing CR). Commands with arguments that have
/// not been confirmed on hardware are marked [verify]; check them with smc-probe before relying on them.
/// </summary>
public static class UnidenCommands
{
    public const string Model = "MDL";
    public const string Version = "VER";
    public const string GetScannerInfo = "GSI";
    public const string StopPush = "PSI,0";
    public const string GetVolume = "VOL";
    public const string GetSquelch = "SQL";
    public const string GetPower = "PWR";
    public const string GetDateTime = "DTM";
    public const string GetLocation = "LCR";
    public const string GetFavoritesQuickKeys = "FQK";

    /// <summary>
    /// Sets all 100 favorites quick key states at once (FQK,s0,...,s99). Keys that are NotAssigned
    /// are sent as 0 and left alone by the scanner. [verify] on a scanner that has quick keys assigned.
    /// </summary>
    public static string SetFavoritesQuickKeys(IReadOnlyList<QuickKeyState> states)
    {
        if (states.Count != 100) throw new ArgumentException("Exactly 100 quick key states are required.", nameof(states));
        return "FQK," + string.Join(',', states.Select(s => ((int)s).ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Start PSI pushes every <paramref name="intervalMs"/> ms (0 stops). Confirmed: replies "PSI,OK".</summary>
    public static string PushScannerInfo(int intervalMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(intervalMs);
        return string.Create(CultureInfo.InvariantCulture, $"PSI,{intervalMs}");
    }

    /// <summary>GLT,&lt;type&gt;[,args]. Confirmed for FL; others [verify].</summary>
    public static string GetList(GltListType type, params uint[] indexes) =>
        indexes.Length == 0
            ? $"GLT,{GltReply.Code(type)}"
            : $"GLT,{GltReply.Code(type)},{string.Join(',', indexes.Select(i => i.ToString(CultureInfo.InvariantCulture)))}";

    /// <summary>Sets volume. Range [verify] (SDS200 shows VOL=5 of an unconfirmed maximum).</summary>
    public static string SetVolume(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        return string.Create(CultureInfo.InvariantCulture, $"VOL,{level}");
    }

    /// <summary>Sets squelch. Range [verify].</summary>
    public static string SetSquelch(int level)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(level);
        return string.Create(CultureInfo.InvariantCulture, $"SQL,{level}");
    }

    /// <summary>KEY,&lt;code&gt;,&lt;mode&gt;. Key codes are firmware-defined [verify].</summary>
    public static string Key(string code, KeyMode mode = KeyMode.Press)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (code.Contains(',') || code.Contains('\r')) throw new ArgumentException("Invalid key code.", nameof(code));
        var m = mode switch
        {
            KeyMode.Press => "P",
            KeyMode.Long => "L",
            KeyMode.Hold => "H",
            KeyMode.Release => "R",
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        return $"KEY,{code},{m}";
    }

    /// <summary>
    /// The HLD/AVD item type for a favorites-list element (its GLT tag): SYS, DEPT, or CHN for a talkgroup or
    /// conventional channel. Null for anything else (favorites lists, sites).
    /// </summary>
    public static string? HoldAvoidType(string? gltTag) => gltTag switch
    {
        "SYS" => "SYS",
        "DEPT" => "DEPT",
        "TGID" or "CFREQ" => "CHN",
        _ => null,
    };

    /// <summary>
    /// HLD,[type],[index]: hold on a system, department or channel, by its GLT Index, as the BCDx36HP/SDS
    /// specification gives it [verify] on an SDS100/200.
    /// </summary>
    public static string Hold(string type, uint index) => string.Create(CultureInfo.InvariantCulture, $"HLD,{CheckType(type)},{index}");

    /// <summary>AVD,[type],[index],[status]: avoid (for good or until power-off) or stop avoiding [verify].</summary>
    public static string Avoid(string type, uint index, AvoidMode mode) =>
        string.Create(CultureInfo.InvariantCulture, $"AVD,{CheckType(type)},{index},{(int)mode}");

    /// <summary>JPM,SCN_MODE,[index]: go to a channel and carry on scanning from there [verify].</summary>
    public static string JumpToChannel(uint channelIndex) => string.Create(CultureInfo.InvariantCulture, $"JPM,SCN_MODE,{channelIndex}");

    private static string CheckType(string type) =>
        type is "SYS" or "DEPT" or "CHN" ? type : throw new ArgumentException("The type must be SYS, DEPT or CHN.", nameof(type));

    /// <summary>
    /// QSH: hold on one frequency in quick search. The BCDx36HP specification gives only "QSH,[FRQ]", which is
    /// what an SDS gets. The frequency is written as older Uniden models write it, eight digits in 100 Hz units
    /// ("01544300" = 154.43 MHz) [verify] on an SDS100/200. For the app's bridged scanners a modulation can follow
    /// in the older QSH field order (QSH,FRQ,RSV,MOD); real SDS scanners never get it.
    /// </summary>
    public static string QuickSearchHold(long hz, string? modulation = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(hz);
        var frq = (hz / 100).ToString("D8", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(modulation) ? $"QSH,{frq}" : $"QSH,{frq},,{modulation.Trim().ToUpperInvariant()}";
    }

    /// <summary>Reads QSH's frequency field (100 Hz units) back to Hz; null if it isn't one.</summary>
    public static long? ParseQuickSearchFrequency(string field) =>
        field.Trim() is { Length: >= 5 and <= 9 } f && f.All(char.IsAsciiDigit) ? long.Parse(f, CultureInfo.InvariantCulture) * 100 : null;
}
