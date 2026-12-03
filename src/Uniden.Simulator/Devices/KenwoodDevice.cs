using System.Globalization;
using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated Kenwood radio. TS models (TS-590SG) speak ";"-terminated CAT: ID, AI/AIn, FA, MD,
/// SM0, BY, AG0/AG0nnn, SQ0/SQ0nnn, UP, DN; "?;" for anything else. TH models (TH-D74) speak
/// CR-terminated commands with a space and the band: ID, FV, FQ 0, MD 0, BY 0, SM 0, AG/AG nnn,
/// SQ 0/SQ 0,n; "?" for anything else. Only band A is simulated, and it follows the shared timetable.
/// </summary>
public sealed class KenwoodDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly StringBuilder _line = new();

    private bool Handheld => Scanner.Model.StartsWith("TH", StringComparison.OrdinalIgnoreCase);

    /// <summary>Auto-information setting; starts on so the driver has to turn it off.</summary>
    public int AutoInfo { get; private set; } = 1;

    public List<string> Steps { get; } = [];

    private static string Id(string model) => model switch
    {
        "TS-2000" => "019", "TS-480" => "020", "TS-590S" => "021", "TS-990S" => "022", "TS-890S" => "024", _ => "023",
    };

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            var end = Handheld ? b is (byte)'\r' or (byte)'\n' : b == (byte)';';
            if (!end)
            {
                _line.Append((char)b);
                continue;
            }
            var cmd = _line.ToString().Trim();
            _line.Clear();
            if (cmd.Length == 0) continue;
            if (Handheld) Send(Th(cmd) + "\r");
            else if (Ts(cmd) is { } reply) Send(reply + ";");
        }
    }

    private string? Ts(string cmd)
    {
        var a = Scanner.Now();
        var name = cmd.Length >= 2 ? cmd[..2] : cmd;
        var arg = cmd.Length > 2 ? cmd[2..] : "";
        switch (name)
        {
            case "ID": return $"ID{Id(Scanner.Model)}";
            case "AI" when arg.Length == 0: return $"AI{AutoInfo}";
            case "AI": AutoInfo = arg[0] - '0'; return null;
            case "FA" when arg.Length == 11: Scanner.Hold(long.Parse(arg, CultureInfo.InvariantCulture)); return null;
            case "FA": return $"FA{a.Channel.FrequencyHz:D11}";
            case "MD" when arg.Length == 1: return null;
            case "MD": return $"MD{(a.Channel.Modulation == "AM" ? 5 : 4)}";
            case "SM" when arg == "0": return $"SM0{(a.Receiving ? SignalPercent(a) * 30 / 100 : 0):D4}";
            case "BY": return $"BY{(a.Receiving ? 1 : 0)}0";
            case "AG" when arg == "0": return $"AG0{Scale(Scanner.Volume, 29, 255):D3}";
            case "AG" when arg.Length == 4: Scanner.SetVolume(Scale(int.Parse(arg[1..], CultureInfo.InvariantCulture), 255, 29)); return null;
            case "SQ" when arg == "0": return $"SQ0{Scale(Scanner.Squelch, 19, 255):D3}";
            case "SQ" when arg.Length == 4: Scanner.SetSquelch(Scale(int.Parse(arg[1..], CultureInfo.InvariantCulture), 255, 19)); return null;
            case "UP" or "DN": Steps.Add(name); return null;
            default: return "?";
        }
    }

    private string Th(string cmd)
    {
        var a = Scanner.Now();
        var parts = cmd.Split(' ', 2);
        var arg = parts.Length > 1 ? parts[1] : "";
        switch (parts[0])
        {
            case "ID" when arg.Length == 0: return $"ID {Scanner.Model}";
            case "FV" when arg.Length == 0: return "FV 1.10";
            case "FQ" when arg == "0": return $"FQ 0,{a.Channel.FrequencyHz:D10}";
            case "MD" when arg == "0": return $"MD 0,{(a.Channel.Modulation == "AM" ? 2 : 0)}";
            case "BY" when arg == "0": return $"BY 0,{(a.Receiving ? 1 : 0)}";
            case "SM" when arg == "0": return $"SM 0,{(a.Receiving ? Math.Clamp(SignalPercent(a) / 20, 1, 5) : 0)}";
            case "AG" when arg.Length == 0: return $"AG {Scale(Scanner.Volume, 29, 200):D3}";
            case "AG" when int.TryParse(arg, out var v): Scanner.SetVolume(Scale(v, 200, 29)); return $"AG {v:D3}";
            case "SQ" when arg == "0": return $"SQ 0,{Scale(Scanner.Squelch, 19, 5)}";
            case "SQ" when arg.StartsWith("0,", StringComparison.Ordinal) && int.TryParse(arg[2..], out var q):
                Scanner.SetSquelch(Scale(q, 5, 19));
                return $"SQ 0,{q}";
            default: return "?";
        }
    }
}
