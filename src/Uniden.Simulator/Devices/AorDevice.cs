using System.Globalization;
using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated AOR AR-DV1 in memory scan: CR-terminated commands, replies "&lt;cmd&gt;&lt;value&gt; " + CR LF,
/// "?" for errors. Answers VR, RX (MSbbcc RF… MDdan LMkkkc TTtag), LM, AG/AGnn (volume 00-99),
/// NQ/NQnn (noise squelch 00-99), ZK/ZJ and EX.
/// </summary>
public sealed class AorDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly StringBuilder _line = new();

    public bool RemoteMode { get; private set; }

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        RemoteMode = true;   // the AR-DV1 enters remote mode on the first byte
        foreach (var b in data)
        {
            if (b is (byte)'\r' or (byte)'\n')
            {
                var cmd = _line.ToString().Trim();
                _line.Clear();
                if (cmd.Length > 0) Send(Reply(cmd) + "\r\n");
            }
            else _line.Append((char)b);
        }
    }

    private string Reply(string cmd)
    {
        var a = Scanner.Now();
        var name = cmd.Length >= 2 ? cmd[..2].ToUpperInvariant() : cmd;
        var arg = cmd.Length > 2 && int.TryParse(cmd[2..], out var n) ? n : (int?)null;
        switch (name)
        {
            case "VR": return $"VR{Scanner.Version} ";
            case "RX": return Rx(a);
            case "LM": return $"LM{Lm(a)} ";
            case "AG" when arg is { } v: Scanner.SetVolume(Scale(v, 99, 29)); return " ";
            case "AG": return $"AG{Scale(Scanner.Volume, 29, 99):D2} ";
            case "NQ" when arg is { } q: Scanner.SetSquelch(Scale(q, 99, 19)); return " ";
            case "NQ": return $"NQ{Scale(Scanner.Squelch, 19, 99):D2} ";
            case "ZK" or "ZJ": return " ";
            case "EX": RemoteMode = false; return " ";
            default: return "?";
        }
    }

    private string Lm(SimActivity a) =>
        a.Receiving ? $"{SignalPercent(a) * 255 / 100:D3}1" : "0000";

    private string Rx(SimActivity a)
    {
        var mhz = (a.Channel.FrequencyHz / 1e6).ToString("0000.00000", CultureInfo.InvariantCulture);
        var analog = a.Channel.Modulation == "AM" ? '1' : '0';
        var index = Array.IndexOf(Scanner.Lists.SelectMany(l => l.Systems).SelectMany(s => s.Departments).SelectMany(d => d.Channels).ToArray(), a.Channel);
        var tag = a.Receiving ? a.Channel.Name : "";
        return $"RX MS00{Math.Max(0, index):D2} RF{mhz} ST000.01 MD00{analog} LM{Lm(a)} TT{tag} ";
    }
}
