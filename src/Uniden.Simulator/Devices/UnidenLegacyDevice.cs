using System.Globalization;
using System.Text;
using Uniden.Protocol;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated older Uniden scanner (BCD996P2, BCD325P2, BC125AT…): CR-terminated text commands
/// MDL, VER, GLG, STS, PWR, VOL, SQL, KEY, PRG/EPG. Like the BC125AT, the models without trunking only
/// take VOL and SQL in program mode.
/// </summary>
public sealed class UnidenLegacyDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private const int MaxLevel = 15;
    private readonly StringBuilder _line = new();
    private bool _programMode;

    private bool LevelsNeedProgramMode => !Scanner.Info.Trunking;

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b is (byte)'\r' or (byte)'\n')
            {
                var cmd = _line.ToString().Trim();
                _line.Clear();
                if (cmd.Length > 0) Send(Reply(cmd) + "\r");
            }
            else _line.Append((char)b);
        }
    }

    private string Reply(string command)
    {
        var p = command.Split(',');
        var name = p[0].ToUpperInvariant();
        int? arg = p.Length > 1 && int.TryParse(p[1], out var n) ? n : null;
        var a = Scanner.Now();
        switch (name)
        {
            case "MDL": return $"MDL,{Scanner.Model}";
            case "VER": return $"VER,Version {Scanner.Version}";
            case "PRG": _programMode = true; return "PRG,OK";
            case "EPG": _programMode = false; return "EPG,OK";
            case "GLG" when !_programMode: return Glg(a);
            case "STS" when !_programMode: return Sts(a);
            case "PWR" when !_programMode:
                return $"PWR,{SignalPercent(a) * 10},{Freq(a)}";
            case "VOL" or "SQL" when LevelsNeedProgramMode && !_programMode:
                return "ERR";
            case "VOL" when arg is { } v:
                Scanner.SetVolume(Scale(v, MaxLevel, 29)); return "VOL,OK";
            case "VOL": return $"VOL,{Scale(Scanner.Volume, 29, MaxLevel)}";
            case "SQL" when arg is { } q:
                Scanner.SetSquelch(Scale(q, MaxLevel, 19)); return "SQL,OK";
            case "SQL": return $"SQL,{Scale(Scanner.Squelch, 19, MaxLevel)}";
            case "KEY" when p.Length >= 2 && !_programMode: Scanner.Key(p[1]); return "KEY,OK";
            case "QSH" when p.Length >= 2 && !_programMode && Scanner.Info.Trunking && UnidenCommands.ParseQuickSearchFrequency(p[1]) is { } hz:
                // The trunking models have quick search; the BC125AT class answers ERR.
                Scanner.Hold(hz, p.Length > 3 ? p[3] : null);
                return "QSH,OK";
            case "KEY": return "KEY,NG";
            default: return "ERR";
        }
    }

    private static string Freq(SimActivity a) =>
        a.Channel.IsTalkgroup ? (a.System.SiteFrequencyHz / 100).ToString("D8", CultureInfo.InvariantCulture)
                              : (a.Channel.FrequencyHz / 100).ToString("D8", CultureInfo.InvariantCulture);

    /// <summary>GLG,FRQ/TGID,MOD,ATT,CTCSS/DCS,NAME1,NAME2,NAME3,SQL,MUT,SYS_TAG,CHAN_TAG,P25NAC; all blank while scanning.</summary>
    private static string Glg(SimActivity a)
    {
        // While held the frequency stays on show; the tone is decoded only while the squelch is open.
        if (!a.Receiving && !a.Held) return "GLG,,,,,,,,,,,,";
        var first = a.Channel.IsTalkgroup ? a.Channel.Tgid!.Value.ToString(CultureInfo.InvariantCulture) : Freq(a);
        var mod = a.Channel.IsTalkgroup ? "FM" : a.Channel.Modulation;
        var tone = a.Receiving || a.Channel.Digital ? SubAudio.Parse(a.Channel.Tone) : null;
        var code = tone?.UnidenCode ?? 0;
        var nac = a.Channel.IsTalkgroup ? "293" : tone is { Kind: SubAudioKind.Nac } n ? n.Value.ToString("X3", CultureInfo.InvariantCulture) : "NONE";
        return $"GLG,{first},{mod},0,{code},{a.System.Name},{a.Department.Name},{a.Channel.Name},{(a.Receiving ? 1 : 0)},0,NONE,NONE,{nac}";
    }

    /// <summary>STS,DSP_FORM,(line,mode)×4,SQL,MUT,BAT,WAT,SIG_LVL,BK_COLOR,BK_DIMMER.</summary>
    private string Sts(SimActivity a)
    {
        string[] lines = a.Receiving
            ? [a.System.Name, a.Department.Name, a.Channel.Name,
               a.Channel.IsTalkgroup ? $"TGID:{a.Channel.Tgid}" : $"{a.Channel.FrequencyHz / 1e6:0.0000}MHz"]
            : ["Scanning...", "", "", ""];
        var sig = a.Receiving ? Math.Clamp(SignalPercent(a) / 20, 1, 5) : 0;
        return "STS,1111," + string.Concat(lines.Select(l => l.Replace(",", " ") + ",,")) +
               $"{(a.Receiving ? 1 : 0)},{(a.Receiving ? 0 : 1)},0,0,{sig},BLUE,3";
    }
}
