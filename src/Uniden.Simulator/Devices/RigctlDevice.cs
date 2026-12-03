using System.Globalization;
using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated rigctl server, as the app would reach it over TCP. "rigctld" answers like hamlib rigctld
/// (\chk_vfo 0, f, m, l STRENGTH in dB relative to S9, \get_dcd, l/L AF and SQL 0.0-1.0); "Gqrx"
/// answers "_" with "Gqrx …", has no DCD, and reports STRENGTH and SQL in dBFS and AF in dB; "SDR++"
/// answers \chk_vfo with "CHKVFO 0" and only knows f and m. Anything else is RPRT 1 (or -11 on rigctld).
/// </summary>
public sealed class RigctlDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly StringBuilder _line = new();
    private double _gqrxAf = -6, _gqrxSql = -60;

    private string Kind => Scanner.Model;

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b == (byte)'\n')
            {
                var cmd = _line.ToString().Trim();
                _line.Clear();
                if (cmd.Length > 0 && Reply(cmd) is { } reply) Send(reply);
            }
            else _line.Append((char)b);
        }
    }

    private static string N(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);

    private string? Reply(string cmd)
    {
        var a = Scanner.Now();
        var hz = a.Channel.IsTalkgroup ? a.System.SiteFrequencyHz : a.Channel.FrequencyHz;
        var mode = a.Channel.Modulation == "AM" ? "AM" : "FM";
        var p = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var error = Kind == "rigctld" ? "RPRT -11\n" : "RPRT 1\n";
        switch (p[0])
        {
            case "q": return null;
            case @"\chk_vfo": return Kind == "SDR++" ? "CHKVFO 0\n" : "0\n";
            case "_" when Kind == "Gqrx": return "Gqrx 2.17.5\n";
            case "_" when Kind == "rigctld": return "Simulated radio\n";
            case "f": return $"{hz}\n";
            case "F" when p.Length > 1 && long.TryParse(p[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var setHz):
                return Set(() => Scanner.Hold(setHz));
            case "M" when p.Length > 1: return Set(() => { });
            case "m": return $"{mode}\n{(mode == "AM" ? 10000 : 12500)}\n";
        }
        if (Kind == "SDR++") return error;
        var signal = a.Receiving ? SignalPercent(a) : 0;
        if (Kind == "Gqrx")
        {
            return p switch
            {
                ["l", "STRENGTH"] => $"{N(a.Receiving ? -90 + signal * 0.6 : -105)}\n",
                ["l", "SQL"] => $"{N(_gqrxSql)}\n",
                ["l", "AF"] => $"{N(_gqrxAf)}\n",
                ["L", "SQL", var v] => Set(() => { _gqrxSql = double.Parse(v, CultureInfo.InvariantCulture); Scanner.SetSquelch(Scale((int)Math.Round(_gqrxSql + 150), 120, 19)); }),
                ["L", "AF", var v] => Set(() => { _gqrxAf = double.Parse(v, CultureInfo.InvariantCulture); Scanner.SetVolume(Scale((int)Math.Round(_gqrxAf + 40), 50, 29)); }),
                _ => error,
            };
        }
        return p switch
        {
            ["l", "STRENGTH"] => $"{(a.Receiving ? -40 + signal * 70 / 100 : -54)}\n",
            [@"\get_dcd"] => a.Receiving ? "1\n" : "0\n",
            ["l", "AF"] => $"{(Scanner.Volume / 29.0).ToString("0.######", CultureInfo.InvariantCulture)}\n",
            ["l", "SQL"] => $"{(Scanner.Squelch / 19.0).ToString("0.######", CultureInfo.InvariantCulture)}\n",
            ["L", "AF", var v] => Set(() => Scanner.SetVolume((int)Math.Round(double.Parse(v, CultureInfo.InvariantCulture) * 29))),
            ["L", "SQL", var v] => Set(() => Scanner.SetSquelch((int)Math.Round(double.Parse(v, CultureInfo.InvariantCulture) * 19))),
            _ => error,
        };
    }

    private static string Set(Action apply)
    {
        apply();
        return "RPRT 0\n";
    }
}
