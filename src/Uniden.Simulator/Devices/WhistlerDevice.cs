using System.Text;

namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated Whistler TRX-1/TRX-2 speaking RCIP: STX code data ETX sum frames. Answers V (version and
/// model), A (status), L (six 16-character screen lines and three icon bytes, laid out like a real
/// TRX scan screen) and takes K (keys, no reply). Like the real scanner, a talkgroup call alternates
/// its screen between the talkgroup's name and its number. As a GRE PSR-500/PSR-600 it has no V, a
/// 4-line screen (66-byte L) and sets status bit 5 on the mobile.
/// </summary>
public sealed class WhistlerDevice(SimulatedScanner scanner) : DeviceTransport(scanner)
{
    private readonly List<byte> _buffer = [];
    private int _screenFlip;

    public List<byte> KeysPressed { get; } = [];

    private bool Psr => Scanner.Info.Family == "gre-psr";

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data) _buffer.Add(b);
        while (TryTakeFrame(out var code, out var body))
        {
            if (Reply(code, body) is { } reply) Send(Frame(code, reply));
        }
    }

    /// <summary>Commands have known lengths: V and K carry one data byte, A/L/P none.</summary>
    private bool TryTakeFrame(out char code, out byte[] body)
    {
        code = '\0';
        body = [];
        while (_buffer.Count > 0 && _buffer[0] != 0x02) _buffer.RemoveAt(0);
        if (_buffer.Count < 2) return false;
        var len = (char)_buffer[1] is 'V' or 'K' or 'C' ? 1 : 0;
        if (_buffer.Count < 4 + len) return false;
        code = (char)_buffer[1];
        body = _buffer.GetRange(2, len).ToArray();
        _buffer.RemoveRange(0, 4 + len);
        return true;
    }

    public static byte[] Frame(char code, byte[] data)
    {
        var sum = (byte)((byte)code + 0x03 + data.Sum(b => b));
        return [0x02, (byte)code, .. data, 0x03, sum];
    }

    private byte[]? Reply(char code, byte[] body)
    {
        var a = Scanner.Now();
        switch (code)
        {
            case 'V' when Psr:
                return null;
            case 'V':
                return [0x00, .. Encoding.ASCII.GetBytes(Scanner.Model.PadRight(8)[..8]), 0x10, 0x50, 0x50, 0x21];
            case 'A':
                var hz = a.Channel.IsTalkgroup ? a.System.SiteFrequencyHz : a.Channel.FrequencyHz;
                var rssi = a.Receiving ? SignalPercent(a) * 10 : 30;
                var sq = (byte)((a.Receiving ? 0x03 : 0x00) | (Psr && Scanner.Model == "PSR-600" ? 0x20 : 0));
                return [0x0A, sq, 0x00, 0x80, (byte)rssi, (byte)(rssi >> 8), 0, 0, 0, a.Receiving ? (byte)1 : (byte)0, 0,
                        (byte)hz, (byte)(hz >> 8), (byte)(hz >> 16), (byte)(hz >> 24), a.Channel.Modulation == "AM" ? (byte)0 : (byte)2];
            case 'L' when Psr:
                return [.. PsrScreen(a), (byte)(a.Receiving ? Math.Clamp(SignalPercent(a) / 20, 1, 5) : 0), 0x40];
            case 'L':
                return [.. Screen(a), (byte)(a.Receiving ? Math.Clamp(SignalPercent(a) / 20, 1, 5) : 0), 0x40, 0x03];
            case 'K':
                KeysPressed.Add(body[0]);
                return null;
            default:
                return null;
        }
    }

    /// <summary>System, group, channel, then the frequency or talkgroup number.</summary>
    private static byte[] PsrScreen(SimActivity a)
    {
        string[] lines = !a.Receiving
            ? ["Scanning", "", "", ""]
            : [a.System.Name, a.Department.Name, a.Channel.Name,
               a.Channel.IsTalkgroup ? $"TGID:{a.Channel.Tgid}" : (a.Channel.FrequencyHz / 1e6).ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)];
        return Encoding.ASCII.GetBytes(string.Concat(lines.Select(l => l.PadRight(16)[..16])));
    }

    private byte[] Screen(SimActivity a)
    {
        string[] lines;
        if (!a.Receiving)
        {
            lines = ["", "Scanning", "", "", "", ""];
        }
        else if (a.Channel.IsTalkgroup)
        {
            // Alternates between name and number, as a TRX-2 does on a trunked talkgroup.
            var number = _screenFlip++ % 2 == 1;
            lines = ["", "Sim Scanlist", "TGRP        psdr", number ? a.Channel.Tgid!.ToString()! : a.Channel.Name,
                     a.System.Name, number ? $"RadioID: {a.UnitId}" : ""];
        }
        else
        {
            var mod = a.Channel.Modulation == "AM" ? "AM" : "FM";
            lines = ["", "Sim Scanlist", "CONV        psdr", a.Channel.Name, $"{mod}{(a.Channel.FrequencyHz / 1e6).ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture),14}", ""];
        }
        return Encoding.ASCII.GetBytes(string.Concat(lines.Select(l => l.PadRight(16)[..16])));
    }
}
