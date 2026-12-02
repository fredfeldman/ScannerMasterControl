using System.Text;

namespace ScannerMaster.Aprs;

/// <summary>One AX.25 address: callsign, SSID and (for digipeaters) whether it has repeated the frame.</summary>
public sealed record Ax25Address(string Call, int Ssid, bool Repeated)
{
    public override string ToString() => Ssid == 0 ? Call : $"{Call}-{Ssid}";
}

/// <summary>An AX.25 frame (FCS already checked and removed).</summary>
public sealed class Ax25Frame
{
    public required Ax25Address Destination { get; init; }
    public required Ax25Address Source { get; init; }
    public required IReadOnlyList<Ax25Address> Digipeaters { get; init; }
    public byte Control { get; init; }
    public byte? Pid { get; init; }
    public required byte[] Info { get; init; }

    /// <summary>A UI frame with "no layer 3" PID: what APRS uses.</summary>
    public bool IsAprs => Control == 0x03 && Pid == 0xF0;

    /// <summary>Digipeater path in TNC2 style; "*" follows the last digipeater that has repeated it.</summary>
    public string Path
    {
        get
        {
            var last = -1;
            for (var i = 0; i < Digipeaters.Count; i++) if (Digipeaters[i].Repeated) last = i;
            return string.Join(",", Digipeaters.Select((d, i) => i == last ? d + "*" : d.ToString()));
        }
    }

    /// <summary>Info field as text. APRS is ASCII; other bytes are kept as Latin-1 so nothing is lost.</summary>
    public string InfoText => Encoding.Latin1.GetString(Info);

    /// <summary>TNC2 monitor format: <c>SRC&gt;DEST,PATH:info</c>.</summary>
    public string ToTnc2()
    {
        var path = Path;
        return $"{Source}>{Destination}{(path.Length > 0 ? "," + path : "")}:{InfoText}";
    }

    public static Ax25Frame? TryParse(ReadOnlySpan<byte> f)
    {
        var addresses = new List<Ax25Address>();
        var i = 0;
        while (true)
        {
            if (i + 7 > f.Length || addresses.Count >= 10) return null;
            var a = f.Slice(i, 7);
            var call = new StringBuilder(6);
            for (var k = 0; k < 6; k++)
            {
                if ((a[k] & 1) != 0) return null;
                var c = (char)(a[k] >> 1);
                if (c is not (' ' or (>= '0' and <= '9') or (>= 'A' and <= 'Z'))) return null;
                call.Append(c);
            }
            addresses.Add(new Ax25Address(call.ToString().TrimEnd(), (a[6] >> 1) & 0x0F, (a[6] & 0x80) != 0));
            i += 7;
            if ((a[6] & 1) != 0) break;
        }
        if (addresses.Count < 2 || i >= f.Length || addresses[0].Call.Length == 0 || addresses[1].Call.Length == 0) return null;

        var control = f[i++];
        byte? pid = null;
        // I frames and UI frames carry a PID.
        if ((control & 1) == 0 || (control & 0xEF) == 0x03)
        {
            if (i >= f.Length) return null;
            pid = f[i++];
        }
        return new Ax25Frame
        {
            Destination = addresses[0],
            Source = addresses[1],
            Digipeaters = addresses.Skip(2).Select(d => d).ToList(),
            Control = control,
            Pid = pid,
            Info = f[i..].ToArray(),
        };
    }

    /// <summary>Builds a UI frame (for tests and the self test). <paramref name="path"/> like "WIDE1-1,WIDE2-1".</summary>
    public static byte[] BuildUi(string source, string destination, string path, string info)
    {
        var calls = new List<string> { destination, source };
        calls.AddRange(path.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var bytes = new List<byte>();
        for (var n = 0; n < calls.Count; n++)
        {
            var c = calls[n];
            var repeated = c.EndsWith('*');
            c = c.TrimEnd('*');
            var dash = c.IndexOf('-');
            var name = (dash >= 0 ? c[..dash] : c).ToUpperInvariant().PadRight(6)[..6];
            var ssid = dash >= 0 ? int.Parse(c[(dash + 1)..]) : 0;
            foreach (var ch in name) bytes.Add((byte)(ch << 1));
            var last = n == calls.Count - 1;
            bytes.Add((byte)(0x60 | (ssid << 1) | (last ? 1 : 0) | (repeated ? 0x80 : 0)));
        }
        bytes.Add(0x03);
        bytes.Add(0xF0);
        bytes.AddRange(Encoding.Latin1.GetBytes(info));
        return bytes.ToArray();
    }
}
