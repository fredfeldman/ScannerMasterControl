using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Yaesu radios with the older 5-byte binary CAT: every command is four parameter bytes and an opcode,
/// with no framing, and the serial line is 8N2.
/// <list type="bullet">
/// <item>FT-817/818, FT-857, FT-897: 03 reads frequency (4 bytes big-endian BCD, 10 Hz units) and mode;
/// E7 reads the receive status (bits 0-3 S-meter, bit 7 set = squelched). No volume or squelch
/// commands. The three models answer alike, so they are reported together.</item>
/// <item>VR-5000: has no frequency read at all. CAT is switched on with 00 00 00 00 00 (and off again on
/// disconnect); E7 then gives the S-meter (bits 0-5) and squelch (bit 7 set = open). Only the
/// signal and squelch state can be shown.</item>
/// </list>
/// The 00 opcode means "lock" on the FT-817 family, so it is only sent once 03 has gone unanswered.
/// Sources: hamlib's ft817.c, ft857.c and vr5000.c, and the VR-5000 manual's CAT chapter.
/// </summary>
public sealed class YaesuBinaryDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 4800;

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(500);

    private readonly PortReader _port;
    private bool _vr5000;
    private bool _catOn;

    public YaesuBinaryDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (Yaesu 5-byte CAT)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(_vr5000 ? 600 : 250);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    public static byte[] Command(byte opcode, byte p1 = 0, byte p2 = 0, byte p3 = 0, byte p4 = 0) => [p1, p2, p3, p4, opcode];

    private async Task<byte[]> QueryAsync(byte opcode, int replyLength, CancellationToken ct, TimeSpan? timeout = null)
    {
        _port.Discard();
        await _port.WriteAsync(Command(opcode), ct).ConfigureAwait(false);
        return await _port.ReadExactAsync(replyLength, timeout ?? Timeout, ct).ConfigureAwait(false);
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        try
        {
            await QueryAsync(0x03, 5, ct).ConfigureAwait(false);
            return ("FT-817/857/897", "binary CAT");
        }
        catch (TimeoutException) { }

        // No frequency read: try the VR-5000, which needs CAT switched on first.
        await _port.WriteAsync(Command(0x00), ct).ConfigureAwait(false);
        _catOn = true;
        await Task.Delay(200, ct).ConfigureAwait(false);
        try
        {
            await QueryAsync(0xE7, 1, ct, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{_port.Description}: no Yaesu radio answered. Check the CAT baud rate in the radio's menu and the cable.");
        }
        _vr5000 = true;
        return ("VR-5000", "binary CAT");
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        if (_vr5000) return ParseVr5000((await QueryAsync(0xE7, 1, ct, TimeSpan.FromSeconds(1)).ConfigureAwait(false))[0]);
        var fm = await QueryAsync(0x03, 5, ct).ConfigureAwait(false);
        var st = await QueryAsync(0xE7, 1, ct).ConfigureAwait(false);
        return Parse(fm, st[0]);
    }

    /// <summary>03 reply (4 bytes BCD in 10 Hz, mode) and the E7 status byte of an FT-817/857/897.</summary>
    public static ReceiverStatus Parse(byte[] freqMode, byte status)
    {
        long tens = 0;
        for (var i = 0; i < 4; i++) tens = tens * 100 + (freqMode[i] >> 4) * 10 + (freqMode[i] & 0x0F);
        var hz = tens * 10;
        var modulation = ModeName(freqMode[4]);
        var open = (status & 0x80) == 0;
        var s = status & 0x0F;
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = modulation,
            Receiving = open,
            SignalBars = open ? Math.Clamp((int)Math.Round(s * 5.0 / 15), 0, 5) : 0,
            RssiDbm = open ? (s <= 9 ? -127 + s * 6 : -73 + (s - 9) * 10) : null,
            Lines = [$"{StatusXml.FormatMhz(hz)} MHz {modulation}".Trim()],
        };
    }

    /// <summary>VR-5000 E7: S-meter in bits 0-5, bit 7 set while the squelch is open.</summary>
    public static ReceiverStatus ParseVr5000(byte status)
    {
        var open = (status & 0x80) != 0;
        var s = status & 0x3F;
        return new ReceiverStatus
        {
            Mode = "VFO",
            // The VR-5000 can't say what it is tuned to: name the call so the log doesn't show "(unknown)".
            Channel = open ? "Frequency not reported" : null,
            Receiving = open,
            SignalBars = open ? Math.Clamp((int)Math.Round(s * 5.0 / 32), 1, 5) : 0,
            Lines = [open ? "Squelch open" : "Squelch closed"],
        };
    }

    public static string ModeName(byte mode) => (mode & 0x7F) switch
    {
        0x00 => "LSB", 0x01 => "USB", 0x02 => "CW", 0x03 => "CW-R", 0x04 => "AM", 0x06 => "WFM", 0x08 => "FM", 0x0A => "DIG", 0x0C => "PKT",
        var m => $"Mode {m:X2}h",
    };

    public Task<int?> GetVolumeAsync(CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => Task.FromResult(false);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => Task.FromResult(false);
    public Task<bool> KeyAsync(string key, string mode, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// FT-817/857/897: 01 sets the frequency (4 bytes big-endian BCD, 10 Hz units) and 07 the mode (04 AM, 08 FM);
    /// the frequency is read back to check. The VR-5000 can't be tuned here.
    /// </summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        if (_vr5000) return false;
        var tens = hz / 10;
        var bcd = new byte[4];
        for (var i = 3; i >= 0; i--)
        {
            bcd[i] = (byte)(((tens / 10 % 10) << 4) | (tens % 10));
            tens /= 100;
        }
        _port.Discard();
        await _port.WriteAsync(Command(0x01, bcd[0], bcd[1], bcd[2], bcd[3]), ct).ConfigureAwait(false);
        byte? mode = modulation?.ToUpperInvariant() switch { "AM" => 0x04, "FM" or "NFM" => 0x08, "WFM" => 0x06, _ => null };
        if (mode is { } m)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            await _port.WriteAsync(Command(0x07, m), ct).ConfigureAwait(false);
        }
        await Task.Delay(100, ct).ConfigureAwait(false);
        var now = await QueryAsync(0x03, 5, ct).ConfigureAwait(false);
        return Parse(now, 0x80).FrequencyHz == hz / 10 * 10;
    }

    public async ValueTask DisposeAsync()
    {
        if (_catOn)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await _port.WriteAsync(Command(0x80), cts.Token).ConfigureAwait(false);   // CAT off
            }
            catch { /* the port may already be gone */ }
        }
        await _port.DisposeAsync().ConfigureAwait(false);
    }
}
