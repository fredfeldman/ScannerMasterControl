using System.Globalization;
using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated Uniden HomePatrol-1 on its tab-separated RMT commands with a decimal checksum
/// (sum of every character up to and including the last tab). Answers MODEL, VERSION, STATUS, VOL/SQL
/// (0-15) and the CHOLD/CNEXT/CPREV/CAVOID/JPM keys; a wrong checksum or unknown command gets ERR.
/// </summary>
public sealed class HomePatrolDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private const int MaxLevel = 15;
    private readonly StringBuilder _line = new();

    public List<string> Actions { get; } = [];

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b is (byte)'\r' or (byte)'\n')
            {
                var cmd = _line.ToString();
                _line.Clear();
                if (cmd.Length > 0) Send(Reply(cmd) + "\r");
            }
            else _line.Append((char)b);
        }
    }

    private static string Line(params string[] fields)
    {
        var body = string.Concat(fields.Select(f => f + "\t"));
        return body + body.Sum(c => (int)c).ToString(CultureInfo.InvariantCulture);
    }

    private string Reply(string cmd)
    {
        var last = cmd.LastIndexOf('\t');
        if (last < 0 || cmd[(last + 1)..] != cmd[..(last + 1)].Sum(c => (int)c).ToString(CultureInfo.InvariantCulture)) return "ERR";
        var f = cmd[..last].Split('\t');
        if (f.Length < 2 || f[0] != "RMT") return "ERR";
        var a = Scanner.Now();
        switch (f[1])
        {
            case "MODEL": return Line("RMT", "MODEL", "HomePatrol-1");
            case "VERSION": return Line("RMT", "VERSION", "2.05", "1.00.00", "");
            case "STATUS": return Status(a);
            case "VOL" when f.Length == 2: return Line("RMT", "VOL", Scale(Scanner.Volume, 29, MaxLevel).ToString(CultureInfo.InvariantCulture));
            case "VOL": Scanner.SetVolume(Scale(int.Parse(f[2], CultureInfo.InvariantCulture), MaxLevel, 29)); return Line("RMT", "VOL", "OK");
            case "SQL" when f.Length == 2: return Line("RMT", "SQL", Scale(Scanner.Squelch, 19, MaxLevel).ToString(CultureInfo.InvariantCulture));
            case "SQL": Scanner.SetSquelch(Scale(int.Parse(f[2], CultureInfo.InvariantCulture), MaxLevel, 19)); return Line("RMT", "SQL", "OK");
            case "CHOLD" or "CNEXT" or "CPREV" or "CAVOID" or "JPM":
                Actions.Add(string.Join(' ', f[1..]));
                return Line("RMT", f[1], "OK");
            default: return "ERR";
        }
    }

    private string Status(SimActivity a)
    {
        var freq = !a.Receiving ? ""
            : a.Channel.IsTalkgroup ? $"TGID:{a.Channel.Tgid}"
            : (a.Channel.FrequencyHz / 1e6).ToString("0.0000", CultureInfo.InvariantCulture);
        string R(string? s) => a.Receiving ? s ?? "" : "";
        return Line("RMT", "STATUS", freq, R(a.Channel.Modulation), "0", "", "", R(a.Channel.Service),
            R(a.System.Name), R(a.Department.Name), R(a.Channel.Name),
            a.Receiving ? "1" : "0", "0", a.Receiving ? Math.Clamp(SignalPercent(a) / 20, 1, 5).ToString(CultureInfo.InvariantCulture) : "0",
            "Sim Favorites", R(a.UnitId), "0", "0", "0");
    }
}
