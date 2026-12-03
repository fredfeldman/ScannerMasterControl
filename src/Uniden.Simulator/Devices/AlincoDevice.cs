using System.Globalization;
using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated Alinco receiver on the AL~ commands: each command is echoed, then answered on the next
/// line. As a DJ-X100 it answers WHO, VER, DJ-X100 (session start), FREQ ("MHz, MHz"), VOLnn and SQLnn;
/// as a DX-R8 it answers WHO, RR_RXF (Hz) and RR_RFM (mode). Anything else is NG.
/// </summary>
public sealed class AlincoDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly StringBuilder _line = new();

    private bool X100 => Scanner.Model == "DJ-X100";

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b is (byte)'\r' or (byte)'\n')
            {
                var cmd = _line.ToString().Trim();
                _line.Clear();
                if (cmd.Length > 0) Send($"{cmd}\r\n{Reply(cmd)}\r\n");
            }
            else _line.Append((char)b);
        }
    }

    private string Reply(string cmd)
    {
        if (!cmd.StartsWith("AL~", StringComparison.Ordinal)) return "NG";
        var c = cmd[3..];
        var a = Scanner.Now();
        var mhz = (a.Channel.FrequencyHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture);
        if (c == "WHO") return Scanner.Model;
        if (X100)
        {
            if (c == "VER") return "ver 1.00-003";
            if (c == "DJ-X100") return "OK";
            if (c == "FREQ") return $"{mhz}, {mhz}";
            if (c.StartsWith("VOL", StringComparison.Ordinal) && int.TryParse(c[3..], out var v)) { Scanner.SetVolume(Scale(v, 32, 29)); return "OK"; }
            if (c.StartsWith("SQL", StringComparison.Ordinal) && int.TryParse(c[3..], out var q)) { Scanner.SetSquelch(Scale(q, 32, 19)); return "OK"; }
            return "NG";
        }
        return c switch
        {
            "RR_RXF" => a.Channel.FrequencyHz.ToString(CultureInfo.InvariantCulture),
            "RR_RFM" => a.Channel.Modulation == "AM" ? "04" : "05",
            _ => "NG",
        };
    }
}
