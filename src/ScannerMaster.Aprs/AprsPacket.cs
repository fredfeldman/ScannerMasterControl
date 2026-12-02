using System.Globalization;
using System.Text.RegularExpressions;

namespace ScannerMaster.Aprs;

public enum AprsType { Position, MicE, Object, Item, Message, Status, Weather, Telemetry, Nmea, Query, ThirdParty, Other }

/// <summary>The useful parts of an APRS packet. Fields that a packet doesn't carry are null or empty.</summary>
public sealed partial record AprsPacket
{
    public required string Source { get; init; }
    public required string Destination { get; init; }
    public string Path { get; init; } = "";
    public AprsType Type { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public char SymbolTable { get; init; } = '/';
    public char SymbolCode { get; init; } = ' ';
    public double? SpeedKnots { get; init; }
    public int? Course { get; init; }
    public int? AltitudeFeet { get; init; }
    /// <summary>Free text after the structured fields (or the status text).</summary>
    public string Comment { get; init; } = "";
    /// <summary>Messages: who it's for, the text and its message number.</summary>
    public string Addressee { get; init; } = "";
    public string MessageText { get; init; } = "";
    public string MessageId { get; init; } = "";
    /// <summary>Objects and items: their name, and false when killed.</summary>
    public string ObjectName { get; init; } = "";
    public bool ObjectAlive { get; init; } = true;
    /// <summary>Mic-E status such as "En Route".</summary>
    public string MicEStatus { get; init; } = "";
    /// <summary>Weather summary such as "72°F, wind 220° 5 mph gust 10, 45% humidity".</summary>
    public string Weather { get; init; } = "";
    /// <summary>The info field as received.</summary>
    public required string Info { get; init; }

    public bool HasPosition => Latitude is not null && Longitude is not null;

    /// <summary>The station or thing this packet describes: the object/item name, else the sender.</summary>
    public string Station => ObjectName.Length > 0 ? ObjectName : Source;

    public string SymbolName => AprsSymbols.Describe(SymbolTable, SymbolCode);

    public static AprsPacket Parse(Ax25Frame frame) =>
        Parse(frame.Source.ToString(), frame.Destination.ToString(), frame.Path, frame.InfoText);

    /// <summary>Parses an APRS info field. Never throws: anything it can't read is returned as <see cref="AprsType.Other"/>.</summary>
    public static AprsPacket Parse(string source, string destination, string path, string info)
    {
        var p = new AprsPacket { Source = source, Destination = destination, Path = path, Info = info, Type = AprsType.Other, Comment = info };
        if (info.Length == 0) return p;
        try
        {
            return info[0] switch
            {
                '!' or '=' => ParsePosition(p, info[1..], AprsType.Position),
                '/' or '@' => info.Length >= 8 ? ParsePosition(p, info[8..], AprsType.Position) : p,
                '`' or '\'' or (char)0x1C or (char)0x1D => ParseMicE(p, info, destination),
                ';' => ParseObject(p, info),
                ')' => ParseItem(p, info),
                ':' => ParseMessage(p, info),
                '>' => p with { Type = AprsType.Status, Comment = info[1..] },
                '_' => p with { Type = AprsType.Weather, Weather = ParseWeather(info.Length > 9 ? info[9..] : "", out _), Comment = "" },
                'T' => p with { Type = AprsType.Telemetry, Comment = info },
                '$' => ParseNmea(p, info),
                '?' => p with { Type = AprsType.Query, Comment = info },
                '}' => ParseThirdParty(p, info),
                _ => ParseFallback(p, info),
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return p;
        }
    }

    // ------------------------------------------------------------------ positions

    /// <summary>Uncompressed "DDMM.mmN/DDDMM.mmW$..." or compressed "/YYYYXXXX$csT..." position, then extensions and comment.</summary>
    private static AprsPacket ParsePosition(AprsPacket p, string s, AprsType type)
    {
        if (s.Length >= 19 && char.IsDigit(s[0]))
        {
            var lat = ParseLat(s[..8]);
            var lon = ParseLon(s[9..18]);
            if (lat is null || lon is null) return p;
            p = p with { Type = type, Latitude = lat, Longitude = lon, SymbolTable = s[8], SymbolCode = s[18] };
            var rest = s[19..];
            if (p.SymbolCode == '_')
            {
                var wx = ParseWeather(rest, out var used);
                if (wx.Length > 0) return Altitude(p with { Type = type == AprsType.Position ? AprsType.Weather : type, Weather = wx }, rest[used..]);
            }
            return Altitude(Extension(p, ref rest), rest);
        }
        if (s.Length >= 13 && IsCompressedTable(s[0]))
        {
            var latV = Base91(s.AsSpan(1, 4));
            var lonV = Base91(s.AsSpan(5, 4));
            if (latV is null || lonV is null) return p;
            p = p with
            {
                Type = type,
                Latitude = Math.Round(90 - latV.Value / 380926.0, 6),
                Longitude = Math.Round(-180 + lonV.Value / 190463.0, 6),
                SymbolTable = s[0] is >= 'a' and <= 'j' ? (char)(s[0] - 'a' + '0') : s[0],
                SymbolCode = s[9],
            };
            char c = s[10], sp = s[11], t = s[12];
            if (c != ' ')
            {
                if (((t - 33) & 0x18) == 0x10)
                    p = p with { AltitudeFeet = (int)Math.Round(Math.Pow(1.002, (c - 33) * 91 + (sp - 33))) };
                else if (c is >= '!' and <= 'z')
                    p = p with { Course = (c - 33) * 4, SpeedKnots = Math.Round(Math.Pow(1.08, sp - 33) - 1, 1) };
            }
            var rest = s[13..];
            if (p.SymbolCode == '_')
            {
                var wx = ParseWeather(rest, out var used);
                if (wx.Length > 0) return Altitude(p with { Type = type == AprsType.Position ? AprsType.Weather : type, Weather = wx }, rest[used..]);
            }
            return Altitude(p, rest);
        }
        return p;
    }

    private static bool IsCompressedTable(char c) => c is '/' or '\\' or (>= 'A' and <= 'Z') or (>= 'a' and <= 'j');

    /// <summary>"DDMM.mmN" (spaces allowed for position ambiguity).</summary>
    private static double? ParseLat(string s)
    {
        if (s.Length != 8 || s[4] != '.' || s[7] is not ('N' or 'S' or 'n' or 's')) return null;
        var digits = s[..7].Replace(' ', '0');
        if (!int.TryParse(digits[..2], NumberStyles.None, CultureInfo.InvariantCulture, out var deg) ||
            !double.TryParse(digits[2..7], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var min) ||
            deg > 90 || min >= 60) return null;
        var v = deg + min / 60;
        return Math.Round(s[7] is 'S' or 's' ? -v : v, 6);
    }

    /// <summary>"DDDMM.mmW".</summary>
    private static double? ParseLon(string s)
    {
        if (s.Length != 9 || s[5] != '.' || s[8] is not ('E' or 'W' or 'e' or 'w')) return null;
        var digits = s[..8].Replace(' ', '0');
        if (!int.TryParse(digits[..3], NumberStyles.None, CultureInfo.InvariantCulture, out var deg) ||
            !double.TryParse(digits[3..8], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var min) ||
            deg > 180 || min >= 60) return null;
        var v = deg + min / 60;
        return Math.Round(s[8] is 'W' or 'w' ? -v : v, 6);
    }

    private static int? Base91(ReadOnlySpan<char> s)
    {
        var v = 0;
        foreach (var c in s)
        {
            if (c is < '!' or > '{') return null;
            v = v * 91 + (c - 33);
        }
        return v;
    }

    /// <summary>Course/speed "CSE/SPD" data extension at the start of the comment.</summary>
    private static AprsPacket Extension(AprsPacket p, ref string rest)
    {
        var m = CourseSpeed().Match(rest);
        if (m.Success)
        {
            var cse = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var spd = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            rest = rest[7..];
            return p with { Course = cse is > 0 and <= 360 ? cse % 360 : null, SpeedKnots = spd };
        }
        return p;
    }

    /// <summary>Takes "/A=nnnnnn" (feet) out of the comment.</summary>
    private static AprsPacket Altitude(AprsPacket p, string comment)
    {
        var m = AltitudeTag().Match(comment);
        if (m.Success)
        {
            p = p with { AltitudeFeet = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) };
            comment = comment.Remove(m.Index, m.Length);
        }
        return p with { Comment = comment.Trim() };
    }

    [GeneratedRegex(@"^(\d{3})/(\d{3})")]
    private static partial Regex CourseSpeed();

    [GeneratedRegex(@"/A=(-?\d{5,6})")]
    private static partial Regex AltitudeTag();

    // ------------------------------------------------------------------ Mic-E

    private static readonly string[] MicEMessages =
        ["Emergency", "Priority", "Special", "Committed", "Returning", "In Service", "En Route", "Off Duty"];

    private static AprsPacket ParseMicE(AprsPacket p, string info, string destination)
    {
        var dest = destination.Split('-')[0];
        if (dest.Length < 6 || info.Length < 9) return p;

        var digits = new int[6];
        int std = 0, custom = 0;
        for (var i = 0; i < 6; i++)
        {
            var c = dest[i];
            digits[i] = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'A' and <= 'J' => c - 'A',
                >= 'P' and <= 'Y' => c - 'P',
                'K' or 'L' or 'Z' => 0,
                _ => throw new FormatException("Not a Mic-E destination"),
            };
            if (i < 3)
            {
                if (c is >= 'P' and <= 'Z') std |= 1 << (2 - i);
                else if (c is >= 'A' and <= 'K') custom |= 1 << (2 - i);
            }
        }
        var lat = digits[0] * 10 + digits[1] + (digits[2] * 10 + digits[3] + (digits[4] * 10 + digits[5]) / 100.0) / 60;
        if (dest[3] is not (>= 'P' and <= 'Z')) lat = -lat;
        var lonOffset = dest[4] is >= 'P' and <= 'Z' ? 100 : 0;
        var west = dest[5] is >= 'P' and <= 'Z';

        var d = info[1] - 28 + lonOffset;
        if (d is >= 180 and <= 189) d -= 80;
        else if (d is >= 190 and <= 199) d -= 190;
        var m = info[2] - 28;
        if (m >= 60) m -= 60;
        var h = info[3] - 28;
        var lon = d + (m + h / 100.0) / 60;
        if (west) lon = -lon;
        if (Math.Abs(lat) > 90 || Math.Abs(lon) > 180) return p;

        var sp = info[4] - 28;
        var dc = info[5] - 28;
        var se = info[6] - 28;
        var speed = sp * 10 + dc / 10;
        var course = dc % 10 * 100 + se;
        if (speed >= 800) speed -= 800;
        if (course >= 400) course -= 400;

        var status = custom != 0 ? "Custom " + (7 - custom) : MicEMessages[std];
        p = p with
        {
            Type = AprsType.MicE,
            Latitude = Math.Round(lat, 6),
            Longitude = Math.Round(lon, 6),
            SpeedKnots = speed,
            Course = course is > 0 and <= 360 ? course % 360 : null,
            SymbolCode = info[7],
            SymbolTable = info[8],
            MicEStatus = status,
        };

        var comment = info[9..];
        // Optional altitude: three base-91 characters then '}' (metres above -10 km).
        var brace = comment.IndexOf('}');
        if (brace >= 3 && Base91(comment.AsSpan(brace - 3, 3)) is { } alt)
        {
            p = p with { AltitudeFeet = (int)Math.Round((alt - 10000) * 3.28084) };
            comment = comment.Remove(brace - 3, 4);
        }
        // Radio type bytes (Kenwood '>' ']', Yaesu '`...' etc.) at the start or end aren't text.
        if (comment.Length > 0 && comment[0] is '>' or ']' or '`' or '\'') comment = comment[1..];
        return p with { Comment = comment.Trim() };
    }

    // ------------------------------------------------------------------ objects, items, messages

    private static AprsPacket ParseObject(AprsPacket p, string info)
    {
        // ;NNNNNNNNN*DDHHMMzPOSITION
        if (info.Length < 18 || info[10] is not ('*' or '_')) return p;
        var parsed = ParsePosition(p, info[18..], AprsType.Object);
        return parsed with { Type = AprsType.Object, ObjectName = info[1..10].Trim(), ObjectAlive = info[10] == '*' };
    }

    private static AprsPacket ParseItem(AprsPacket p, string info)
    {
        // )NAME!POSITION  (name 3-9 characters, ended by ! live or _ killed)
        var end = info.IndexOfAny(['!', '_'], 1);
        if (end is < 4 or > 10) return p;
        var parsed = ParsePosition(p, info[(end + 1)..], AprsType.Item);
        return parsed with { Type = AprsType.Item, ObjectName = info[1..end].Trim(), ObjectAlive = info[end] == '!' };
    }

    private static AprsPacket ParseMessage(AprsPacket p, string info)
    {
        // :ADDRESSEE:text{id
        if (info.Length < 11 || info[10] != ':') return p;
        var text = info[11..];
        var id = "";
        var brace = text.LastIndexOf('{');
        if (brace >= 0 && text.Length - brace <= 6)
        {
            id = text[(brace + 1)..].TrimEnd('}');
            text = text[..brace];
        }
        return p with { Type = AprsType.Message, Addressee = info[1..10].Trim(), MessageText = text, MessageId = id, Comment = "" };
    }

    private static AprsPacket ParseThirdParty(AprsPacket p, string info)
    {
        // }SRC>DEST,PATH:info — report the inner packet, keeping who relayed it in the path.
        var inner = info[1..];
        var gt = inner.IndexOf('>');
        var colon = inner.IndexOf(':');
        if (gt <= 0 || colon <= gt) return p with { Type = AprsType.ThirdParty };
        var header = inner[(gt + 1)..colon].Split(',');
        var result = Parse(inner[..gt], header[0], string.Join(",", header.Skip(1)), inner[(colon + 1)..]);
        return result with { Path = $"via {p.Source}" + (result.Path.Length > 0 ? "," + result.Path : "") };
    }

    private static AprsPacket ParseNmea(AprsPacket p, string info)
    {
        // $GPRMC,hhmmss,A,DDMM.mmm,N,DDDMM.mmm,W,speed,course,... or $GPGGA,hhmmss,DDMM.mmm,N,DDDMM.mmm,W,...
        var f = info.Split('*')[0].Split(',');
        int latIdx = f[0].EndsWith("RMC", StringComparison.Ordinal) ? 3 : f[0].EndsWith("GGA", StringComparison.Ordinal) ? 2 : -1;
        if (latIdx < 0 || f.Length < latIdx + 4) return p with { Type = AprsType.Nmea };
        double? Coord(string v, string hemi, int degDigits)
        {
            if (v.Length < degDigits + 2 || !double.TryParse(v[degDigits..], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var min) ||
                !int.TryParse(v[..degDigits], NumberStyles.None, CultureInfo.InvariantCulture, out var deg)) return null;
            var x = deg + min / 60;
            return Math.Round(hemi is "S" or "W" ? -x : x, 6);
        }
        var lat = Coord(f[latIdx], f[latIdx + 1], 2);
        var lon = Coord(f[latIdx + 2], f[latIdx + 3], 3);
        p = p with { Type = AprsType.Nmea, Latitude = lat, Longitude = lon, SymbolCode = '>', Comment = "" };
        if (latIdx == 3 && f.Length > 8)
        {
            if (double.TryParse(f[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var kn)) p = p with { SpeedKnots = kn };
            if (double.TryParse(f[8], NumberStyles.Float, CultureInfo.InvariantCulture, out var c)) p = p with { Course = (int)Math.Round(c) % 360 };
        }
        return p;
    }

    /// <summary>A position may also appear up to 40 characters into the info field.</summary>
    private static AprsPacket ParseFallback(AprsPacket p, string info)
    {
        var bang = info.IndexOf('!');
        if (bang is > 0 and <= 40) return ParsePosition(p, info[(bang + 1)..], AprsType.Position) is { HasPosition: true } found ? found : p;
        return p;
    }

    // ------------------------------------------------------------------ weather

    /// <summary>
    /// Reads "ddd/sss" wind then tagged fields (g gust, t temp °F, r/p/P rain hundredths of an inch,
    /// h humidity, b pressure tenths of hPa). Returns a readable summary and how many characters it used.
    /// </summary>
    private static string ParseWeather(string s, out int used)
    {
        var parts = new List<string>();
        var i = 0;
        int? windDir = null, wind = null, gust = null;
        var m = Regex.Match(s, @"^(\d{3}|\.{3}|\s{3})/(\d{3}|\.{3}|\s{3})");
        if (m.Success)
        {
            windDir = int.TryParse(m.Groups[1].Value, out var wd) ? wd : null;
            wind = int.TryParse(m.Groups[2].Value, out var ws) ? ws : null;
            i = 7;
        }
        else if (s.StartsWith('c') && s.Length >= 8 && s[4] == 's')
        {
            windDir = int.TryParse(s[1..4], out var wd) ? wd : null;
            wind = int.TryParse(s[5..8], out var ws) ? ws : null;
            i = 8;
        }

        string? temp = null, rain = null, hum = null, baro = null;
        while (i < s.Length)
        {
            var tag = s[i];
            var len = tag switch { 'g' or 't' or 'r' or 'p' or 'P' or 'L' or 'l' => 3, 'h' => 2, 'b' => 5, 's' => 3, '#' => 3, _ => 0 };
            if (len == 0 || i + 1 + len > s.Length) break;
            var v = s.Substring(i + 1, len);
            var ok = int.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n);
            if (!ok && v.Trim('.', ' ').Length > 0) break;
            if (ok)
                switch (tag)
                {
                    case 'g': gust = n; break;
                    case 't': temp = $"{n}°F"; break;
                    case 'r': rain = $"rain {n / 100.0:0.00} in/h"; break;
                    case 'h': hum = $"{(n == 0 ? 100 : n)}% humidity"; break;
                    case 'b': baro = $"{n / 10.0:0.0} hPa"; break;
                }
            i += 1 + len;
        }
        used = i;
        if (temp is not null) parts.Add(temp);
        if (wind is not null || windDir is not null)
            parts.Add($"wind {(windDir is { } d ? d + "° " : "")}{(wind is { } w ? w + " mph" : "")}{(gust is { } g ? $" gust {g}" : "")}".Trim());
        if (hum is not null) parts.Add(hum);
        if (baro is not null) parts.Add(baro);
        if (rain is not null) parts.Add(rain);
        return string.Join(", ", parts);
    }
}

/// <summary>Names for the common APRS symbols.</summary>
public static class AprsSymbols
{
    private static readonly Dictionary<char, string> Primary = new()
    {
        ['!'] = "Police", ['#'] = "Digipeater", ['$'] = "Phone", ['%'] = "DX cluster", ['&'] = "HF gateway",
        ['\''] = "Small aircraft", ['('] = "Mobile satellite station", ['*'] = "Snowmobile", ['+'] = "Red Cross",
        [','] = "Boy Scouts", ['-'] = "House", ['.'] = "X", ['/'] = "Red dot", [';'] = "Campground",
        ['<'] = "Motorcycle", ['='] = "Railroad engine", ['>'] = "Car", ['?'] = "Server", ['@'] = "Hurricane",
        ['A'] = "Aid station", ['B'] = "BBS", ['C'] = "Canoe", ['E'] = "Eyeball", ['F'] = "Tractor",
        ['G'] = "Grid square", ['H'] = "Hotel", ['I'] = "TCP/IP", ['K'] = "School", ['M'] = "MacAPRS",
        ['N'] = "NTS station", ['O'] = "Balloon", ['P'] = "Police", ['R'] = "RV", ['S'] = "Space shuttle",
        ['T'] = "SSTV", ['U'] = "Bus", ['V'] = "ATV", ['W'] = "National Weather Service", ['X'] = "Helicopter",
        ['Y'] = "Yacht", ['Z'] = "WinAPRS", ['['] = "Person", ['\\'] = "DF station", [']'] = "Mailbox",
        ['^'] = "Large aircraft", ['_'] = "Weather station", ['`'] = "Dish antenna", ['a'] = "Ambulance",
        ['b'] = "Bicycle", ['c'] = "Incident command post", ['d'] = "Fire department", ['e'] = "Horse",
        ['f'] = "Fire truck", ['g'] = "Glider", ['h'] = "Hospital", ['i'] = "IOTA", ['j'] = "Jeep",
        ['k'] = "Truck", ['l'] = "Laptop", ['m'] = "Mic-E repeater", ['n'] = "Node", ['o'] = "EOC",
        ['p'] = "Rover", ['q'] = "Grid square", ['r'] = "Repeater", ['s'] = "Boat", ['t'] = "Truck stop",
        ['u'] = "Truck (18-wheeler)", ['v'] = "Van", ['w'] = "Water station", ['x'] = "xAPRS",
        ['y'] = "House with Yagi", ['z'] = "Shelter",
    };

    private static readonly Dictionary<char, string> Alternate = new()
    {
        ['#'] = "Digipeater", ['&'] = "Gateway", ['-'] = "House (HF)", ['>'] = "Car", ['_'] = "Weather station",
        ['a'] = "ARES/RACES", ['k'] = "SUV", ['n'] = "Triangle", ['r'] = "Restroom", ['u'] = "Truck", ['v'] = "Van",
        ['O'] = "Balloon", ['^'] = "Aircraft", ['['] = "Wall cloud", ['W'] = "Weather site", ['s'] = "Ship",
        ['!'] = "Emergency", ['Y'] = "Radio", ['L'] = "Lighthouse", ['H'] = "Haze",
    };

    public static string Describe(char table, char code)
    {
        if (table == '/') return Primary.GetValueOrDefault(code, $"Symbol /{code}");
        var name = Alternate.GetValueOrDefault(code) ?? Primary.GetValueOrDefault(code);
        return name is null ? $"Symbol {table}{code}" : table == '\\' ? name : $"{name} ({table})";
    }
}
