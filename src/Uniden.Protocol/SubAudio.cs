using System.Globalization;
using System.Text.RegularExpressions;

namespace Uniden.Protocol;

public enum SubAudioKind
{
    /// <summary>A CTCSS (PL) tone.</summary>
    Ctcss,
    /// <summary>A DCS (DPL) code.</summary>
    Dcs,
    /// <summary>A P25 network access code.</summary>
    Nac,
}

/// <summary>
/// The sub-audio that tells channels on one frequency apart: a CTCSS tone (in tenths of a Hz), a DCS code
/// (its three octal digits read as a number, 23 for "023") or a P25 NAC (0-FFFh). Shown and stored as
/// "CTCSS 156.7", "DCS 023" or "NAC 293". <see cref="Parse"/> reads the many ways scanners, RadioReference
/// and CHIRP write them.
/// </summary>
public readonly partial record struct SubAudio(SubAudioKind Kind, int Value)
{
    /// <summary>The 50 standard CTCSS tones, in Hz, in the order Uniden numbers them (codes 64-113).</summary>
    public static IReadOnlyList<double> CtcssTones { get; } =
    [
        67.0, 69.3, 71.9, 74.4, 77.0, 79.7, 82.5, 85.4, 88.5, 91.5, 94.8, 97.4, 100.0, 103.5, 107.2, 110.9, 114.8, 118.8, 123.0, 127.3,
        131.8, 136.5, 141.3, 146.2, 151.4, 156.7, 159.8, 162.2, 165.5, 167.9, 171.3, 173.8, 177.3, 179.9, 183.5, 186.2, 189.9, 192.8, 196.6, 199.5,
        203.5, 206.5, 210.7, 218.1, 225.7, 229.1, 233.6, 241.8, 250.3, 254.1,
    ];

    /// <summary>The 104 standard DCS codes, in the order Uniden numbers them (codes 128-231).</summary>
    public static IReadOnlyList<int> DcsCodes { get; } =
    [
        23, 25, 26, 31, 32, 36, 43, 47, 51, 53, 54, 65, 71, 72, 73, 74, 114, 115, 116, 122, 125, 131, 132, 134, 143, 145, 152, 155, 156, 162,
        165, 172, 174, 205, 212, 223, 225, 226, 243, 244, 245, 246, 251, 252, 255, 261, 263, 265, 266, 271, 274, 306, 311, 315, 325, 331, 332, 343,
        346, 351, 356, 364, 365, 371, 411, 412, 413, 423, 431, 432, 445, 446, 452, 454, 455, 462, 464, 465, 466, 503, 506, 516, 523, 526, 532, 546,
        565, 606, 612, 624, 627, 631, 632, 654, 662, 664, 703, 712, 723, 731, 732, 734, 743, 754,
    ];

    public static SubAudio Ctcss(double hz) => new(SubAudioKind.Ctcss, (int)Math.Round(hz * 10));
    public static SubAudio Dcs(int code) => new(SubAudioKind.Dcs, code);
    public static SubAudio Nac(int nac) => new(SubAudioKind.Nac, nac);

    public double Hz => Value / 10.0;

    public override string ToString() => Kind switch
    {
        SubAudioKind.Ctcss => $"CTCSS {Hz.ToString("0.0", CultureInfo.InvariantCulture)}",
        SubAudioKind.Dcs => $"DCS {Value:D3}",
        _ => $"NAC {Value:X3}",
    };

    /// <summary>
    /// Uniden's tone code, as older Uniden scanners report it in GLG and take it in channel commands:
    /// 0 none, 64-113 CTCSS, 128-231 DCS. Null for a NAC or a tone outside the standard lists.
    /// </summary>
    public int? UnidenCode => Kind switch
    {
        SubAudioKind.Ctcss when IndexOfTone(Hz) is { } i => 64 + i,
        SubAudioKind.Dcs when IndexOf(DcsCodes, Value) is { } i => 128 + i,
        _ => null,
    };

    /// <summary>
    /// The audio option field of a C-Freq record in an SDS/HomePatrol favorites file, as the scanner writes it:
    /// "TONE=C151.4", "TONE=D023", "NAC=293" (hex). Seen on a real card; a NAC search is "NAC=Srch".
    /// </summary>
    public string UnidenAudioOption => Kind switch
    {
        SubAudioKind.Ctcss => $"TONE=C{Hz.ToString("0.0", CultureInfo.InvariantCulture)}",
        SubAudioKind.Dcs => $"TONE=D{Value:D3}",
        _ => $"NAC={Value:X3}",
    };

    public static SubAudio? FromUnidenCode(int code) => code switch
    {
        >= 64 and <= 113 => Ctcss(CtcssTones[code - 64]),
        >= 128 and <= 231 => Dcs(DcsCodes[code - 128]),
        _ => null,
    };

    private static int? IndexOfTone(double hz)
    {
        for (var i = 0; i < CtcssTones.Count; i++) if (Math.Abs(CtcssTones[i] - hz) < 0.05) return i;
        return null;
    }

    private static int? IndexOf(IReadOnlyList<int> list, int value)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return null;
    }

    [GeneratedRegex(@"NAC\s*[:=]?\s*\$?([0-9A-F]{1,3})H?\b", RegexOptions.IgnoreCase)]
    private static partial Regex NacPattern();

    [GeneratedRegex(@"(?:DCS|DPL|\bD)\s*[:=]?\s*([0-7]{3})\s*[NIR]?\b|\b([0-7]{3})\s*(?:DCS|DPL)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DcsPattern();

    [GeneratedRegex(@"(\d{2,3}(?:\.\d)?)")]
    private static partial Regex NumberPattern();

    /// <summary>
    /// Reads a tone or code as scanners and lists write it: "CTCSS 156.7", "C156.7Hz", "TONE=C156.7", "156.7 PL",
    /// "156.7"; "DCS 023", "D023N", "023 DPL"; "NAC 293", "NAC 293h", "P25 NAC:44Ah", "293 NAC". Null for none,
    /// "Off", "All", "Search" and anything not understood.
    /// </summary>
    public static SubAudio? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (t.ToUpperInvariant() is "NONE" or "OFF" or "ALL" or "SEARCH" or "SRCH" or "---" or "0" or "N/A" or "CSQ") return null;

        if (NacPattern().Match(t) is { Success: true } nac)
            return Nac(int.Parse(nac.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        if (Regex.Match(t, @"\b([0-9A-F]{1,3})H?\s*NAC\b", RegexOptions.IgnoreCase) is { Success: true } nac2)
            return Nac(int.Parse(nac2.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture));

        if (DcsPattern().Match(t) is { Success: true } dcs)
        {
            var digits = dcs.Groups[1].Success ? dcs.Groups[1].Value : dcs.Groups[2].Value;
            return Dcs(int.Parse(digits, CultureInfo.InvariantCulture));
        }

        var upper = t.ToUpperInvariant();
        // A bare three-digit code with a leading zero ("023") is DCS; tones always have a decimal point or are 67+.
        if (Regex.IsMatch(t, @"^0[0-7]{2}$")) return Dcs(int.Parse(t, CultureInfo.InvariantCulture));
        if (NumberPattern().Match(t) is { Success: true } number
            && double.TryParse(number.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var hz)
            && hz is >= 60 and <= 260
            && (upper.Contains("CTCSS") || upper.Contains("PL") || upper.Contains("TONE") || upper.Contains("HZ") || upper.StartsWith('C') || number.Groups[1].Value.Contains('.') || number.Value == t))
        {
            // Snap to the standard tone when the text rounds it ("156.70", "100").
            return IndexOfTone(hz) is { } i ? Ctcss(CtcssTones[i]) : Ctcss(hz);
        }
        return null;
    }
}
