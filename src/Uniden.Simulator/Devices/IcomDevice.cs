namespace Uniden.Simulator.Devices;

/// <summary>
/// A simulated Icom receiver on CI-V (FE FE to from cmd … FD). Answers read frequency (03), read mode
/// (04), squelch status (15 01), S-meter (15 02), AF gain and squelch level (14 01 / 14 03), scan
/// start/stop (0E) and read ID (19 00, also on the broadcast address). Like a one-wire CI-V bus it
/// echoes every frame it receives, unless <see cref="Echo"/> is off.
/// </summary>
public sealed class IcomDevice : DeviceTransport
{
    private readonly List<byte> _buffer = [];

    public IcomDevice(SimulatedScanner scanner) : base(scanner) =>
        Address = scanner.Model switch { "IC-R30" => 0x9C, _ => 0x96 };

    public byte Address { get; }

    public bool Echo { get; set; } = true;

    public bool Scanning { get; private set; } = true;

    protected override void OnReceived(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            _buffer.Add(b);
            if (b != 0xFD) continue;
            var frame = _buffer.ToArray();
            _buffer.Clear();
            if (Echo) Send(frame);
            var start = Array.IndexOf(frame, (byte)0xFE);
            if (start < 0 || frame.Length - start < 6 || frame[start + 1] != 0xFE) continue;
            var f = frame[start..];
            var to = f[2];
            var from = f[3];
            var body = f[4..^1];
            if (to != Address && !(to == 0x00 && body is [0x19, 0x00])) continue;
            if (Reply(body) is { } reply) Send([0xFE, 0xFE, from, Address, .. reply, 0xFD]);
        }
    }

    private byte[]? Reply(byte[] body)
    {
        var a = Scanner.Now();
        var hz = a.Channel.IsTalkgroup ? a.System.SiteFrequencyHz : a.Channel.FrequencyHz;
        return body switch
        {
            [0x03] => [0x03, .. FrequencyBcd(hz)],
            [0x04] => [0x04, a.Channel.Modulation == "AM" ? (byte)0x02 : (byte)0x05, 0x01],
            [0x15, 0x01] => [0x15, 0x01, a.Receiving ? (byte)0x01 : (byte)0x00],
            [0x15, 0x02] => [0x15, 0x02, .. LevelBcd(a.Receiving ? SignalPercent(a) * 241 / 100 : 0)],
            [0x14, 0x01] => [0x14, 0x01, .. LevelBcd(Scale(Scanner.Volume, 29, 255))],
            [0x14, 0x03] => [0x14, 0x03, .. LevelBcd(Scale(Scanner.Squelch, 19, 255))],
            [0x14, 0x01, var hi, var lo] => Set(() => Scanner.SetVolume(Scale(FromLevelBcd(hi, lo), 255, 29))),
            [0x14, 0x03, var hi, var lo] => Set(() => Scanner.SetSquelch(Scale(FromLevelBcd(hi, lo), 255, 19))),
            [0x0E, 0x00] => Set(() => Scanning = false),
            [0x0E, 0x01] => Set(() => Scanning = true),
            [0x19, 0x00] => [0x19, 0x00, Address],
            [0x05, .. var digits] when digits.Length == 5 => Set(() => Scanner.Hold(FromBcd(digits))),
            [0x06, ..] => [0xFB],
            _ => [0xFA],
        };
    }

    private static byte[] Set(Action apply)
    {
        apply();
        return [0xFB];
    }

    /// <summary>5 bytes of little-endian packed BCD: 10 Hz/1 Hz, 1 kHz/100 Hz, … 1 GHz/100 MHz.</summary>
    public static byte[] FrequencyBcd(long hz)
    {
        var bytes = new byte[5];
        for (var i = 0; i < 5; i++)
        {
            var two = (int)(hz % 100);
            bytes[i] = (byte)(((two / 10) << 4) | (two % 10));
            hz /= 100;
        }
        return bytes;
    }

    private static long FromBcd(byte[] littleEndian)
    {
        long value = 0, scale = 1;
        foreach (var b in littleEndian)
        {
            value += ((b & 0x0F) + (b >> 4) * 10) * scale;
            scale *= 100;
        }
        return value;
    }

    private static byte[] LevelBcd(int value)
    {
        value = Math.Clamp(value, 0, 255);
        return [(byte)(value / 100), (byte)(((value / 10 % 10) << 4) | (value % 10))];
    }

    private static int FromLevelBcd(byte hi, byte lo) => (hi & 0x0F) * 100 + (lo >> 4) * 10 + (lo & 0x0F);
}
