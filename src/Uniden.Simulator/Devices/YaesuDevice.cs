using System.Globalization;
using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated Yaesu FT-991A on ";"-terminated CAT: ID, AI/AIn, FA (9 digits), MD0, SM0 (0-255), BY,
/// AG0/AG0nnn (0-255), SQ0/SQ0nnn (0-100), UP, DN; "?;" for anything else.
/// </summary>
public sealed class YaesuCatDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly StringBuilder _line = new();

    public int AutoInfo { get; private set; } = 1;

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (b != (byte)';')
            {
                _line.Append((char)b);
                continue;
            }
            var cmd = _line.ToString().Trim();
            _line.Clear();
            if (cmd.Length > 0 && Reply(cmd) is { } reply) Send(reply + ";");
        }
    }

    private string? Reply(string cmd)
    {
        var a = Scanner.Now();
        var name = cmd.Length >= 2 ? cmd[..2] : cmd;
        var arg = cmd.Length > 2 ? cmd[2..] : "";
        switch (name)
        {
            case "ID": return "ID0670";
            case "AI" when arg.Length == 0: return $"AI{AutoInfo}";
            case "AI": AutoInfo = arg[0] - '0'; return null;
            case "FA": return $"FA{a.Channel.FrequencyHz:D9}";
            case "MD" when arg == "0": return $"MD0{(a.Channel.Modulation == "AM" ? 5 : 4)}";
            case "SM" when arg == "0": return $"SM0{(a.Receiving ? SignalPercent(a) * 255 / 100 : 5):D3}";
            case "BY": return $"BY{(a.Receiving ? 1 : 0)}0";
            case "AG" when arg == "0": return $"AG0{Scale(Scanner.Volume, 29, 255):D3}";
            case "AG" when arg.Length == 4: Scanner.SetVolume(Scale(int.Parse(arg[1..], CultureInfo.InvariantCulture), 255, 29)); return null;
            case "SQ" when arg == "0": return $"SQ0{Scale(Scanner.Squelch, 19, 100):D3}";
            case "SQ" when arg.Length == 4: Scanner.SetSquelch(Scale(int.Parse(arg[1..], CultureInfo.InvariantCulture), 100, 19)); return null;
            case "UP" or "DN": return null;
            default: return "?";
        }
    }
}

/// <summary>
/// A simulated Yaesu radio on the 5-byte binary CAT. As an FT-817 it answers 03 (frequency in BCD,
/// mode) and E7 (status: S-meter, bit 7 = squelched). As a VR-5000 it ignores everything until CAT is
/// switched on (00), then answers only E7 (S-meter bits 0-5, bit 7 = squelch open).
/// </summary>
public sealed class YaesuBinaryDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly List<byte> _buffer = [];

    private bool Vr5000 => Scanner.Model == "VR-5000";

    public bool CatOn { get; private set; }

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            _buffer.Add(b);
            if (_buffer.Count < 5) continue;
            var opcode = _buffer[4];
            _buffer.Clear();
            if (Reply(opcode) is { } reply) Send(reply);
        }
    }

    private byte[]? Reply(byte opcode)
    {
        var a = Scanner.Now();
        var s = a.Receiving ? SignalPercent(a) : 0;
        if (Vr5000)
        {
            switch (opcode)
            {
                case 0x00: CatOn = true; return null;
                case 0x80: CatOn = false; return null;
                case 0xE7 when CatOn: return [(byte)((a.Receiving ? 0x80 : 0) | (s * 32 / 100))];
                default: return null;
            }
        }
        switch (opcode)
        {
            case 0x03:
                var tens = a.Channel.FrequencyHz / 10;
                var bcd = new byte[4];
                for (var i = 3; i >= 0; i--)
                {
                    var two = (int)(tens % 100);
                    bcd[i] = (byte)(((two / 10) << 4) | (two % 10));
                    tens /= 100;
                }
                return [.. bcd, a.Channel.Modulation == "AM" ? (byte)0x04 : (byte)0x08];
            case 0xE7:
                return [(byte)((a.Receiving ? 0 : 0x80) | (s * 15 / 100))];
            case 0x00 or 0x80:
                return [0x00];
            default:
                return null;
        }
    }
}
