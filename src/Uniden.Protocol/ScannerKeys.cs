namespace Uniden.Protocol;

/// <summary>
/// KEY command codes. These come from Uniden's BCDx36HP remote spec, the predecessor of the SDS command set.
/// [verify] each on SDS100/SDS200 firmware; the UI console can be used to try alternatives.
/// </summary>
public static class ScannerKeys
{
    public const string Menu = "M";
    public const string Function = "F";
    public const string Avoid = "L";
    public const string Replay = "Y";

    /// <summary>Soft key under the display: System (press = hold system).</summary>
    public const string System = "A";
    /// <summary>Soft key under the display: Department (press = hold department).</summary>
    public const string Department = "B";
    /// <summary>Soft key under the display: Channel (press = hold channel).</summary>
    public const string Channel = "C";

    public const string Enter = "E";
    public const string Dot = ".";

    public const string KnobLeft = "<";
    public const string KnobRight = ">";
    public const string KnobPush = "^";

    public static string Digit(int d)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(d);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(d, 9);
        return d.ToString(global::System.Globalization.CultureInfo.InvariantCulture);
    }
}
