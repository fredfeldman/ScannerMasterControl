using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Icom receivers over CI-V: IC-R8600, IC-R30, IC-R9500, IC-R75, IC-R20 and others. Binary frames
/// FE FE &lt;to&gt; &lt;from&gt; &lt;cmd&gt; [sub] [data] FD; replies FB (OK) or FA (NG). The receiver's
/// address is found by asking for its ID on the broadcast address, then by trying the usual ones.
/// Shows frequency, mode, S-meter and squelch state; sets AF gain and squelch; "S" starts and "H" stops
/// a scan. Frames sent by this PC (echoed on a one-wire CI-V bus) are ignored.
/// </summary>
public sealed class IcomCivDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 19200;
    public const byte Controller = 0xE0;

    /// <summary>Default CI-V addresses of Icom receivers.</summary>
    public static readonly IReadOnlyDictionary<byte, string> Models = new Dictionary<byte, string>
    {
        [0x96] = "IC-R8600",
        [0x9C] = "IC-R30",
        [0x72] = "IC-R9500",
        [0x5A] = "IC-R75",
        [0x6C] = "IC-R20",
        [0x4A] = "IC-R8500",
        [0x08] = "IC-R7100",
        [0x1A] = "IC-R7000",
    };

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(600);

    private readonly PortReader _port;
    private byte? _address;

    /// <param name="address">The receiver's CI-V address, or null to find it.</param>
    public IcomCivDriver(ITransport transport, byte? address = null)
    {
        _port = new PortReader(transport);
        _address = address;
    }

    public string Description => $"{_port.Description} (Icom CI-V{(_address is { } a ? $" {a:X2}h" : "")})";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    public static byte[] Frame(byte to, params byte[] body) => [0xFE, 0xFE, to, Controller, .. body, 0xFD];

    /// <summary>Sends a command; returns the reply body after the addresses (cmd, sub, data), or null for NG.</summary>
    private async Task<byte[]?> QueryAsync(byte to, byte[] body, CancellationToken ct, TimeSpan? timeout = null)
    {
        _port.Discard();
        await _port.WriteAsync(Frame(to, body), ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException($"{_port.Description}: no CI-V reply.");
            var frame = await _port.ReadFrameAsync(0xFD, left, ct).ConfigureAwait(false);
            var start = Array.IndexOf(frame, (byte)0xFE);
            if (start < 0 || frame.Length - start < 6 || frame[start + 1] != 0xFE) continue;
            var f = frame[start..];
            if (f[2] != Controller) continue;                         // our own echo, or for someone else
            if (to != 0x00 && f[3] != to) continue;
            var reply = f[4..^1];
            if (reply is [0xFA]) return null;
            if (reply is [0xFB]) return reply;
            if (reply.Length > 0 && reply[0] != body[0]) continue;     // a reply to something else
            if (to == 0x00) _address = f[3];
            return reply;
        }
    }

    private async Task<byte[]?> QueryAsync(byte[] body, CancellationToken ct) =>
        await QueryAsync(_address ?? throw new InvalidOperationException("Not identified."), body, ct).ConfigureAwait(false);

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        if (_address is null)
        {
            try
            {
                if (await QueryAsync(0x00, [0x19, 0x00], ct).ConfigureAwait(false) is [0x19, 0x00, var id, ..]) _address = id;
            }
            catch (TimeoutException) { }
        }
        if (_address is null)
        {
            foreach (var candidate in Models.Keys)
            {
                try
                {
                    if (await QueryAsync(candidate, [0x03], ct, TimeSpan.FromMilliseconds(300)).ConfigureAwait(false) is not null)
                    {
                        _address = candidate;
                        break;
                    }
                }
                catch (TimeoutException) { }
            }
        }
        if (_address is not { } addr)
            throw new TimeoutException($"{_port.Description}: no Icom receiver answered. Check the CI-V baud rate (Menu › Set › Connectors › CI-V) and the cable.");
        return (Models.GetValueOrDefault(addr, $"Icom {addr:X2}h"), $"CI-V {addr:X2}h");
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        var freq = await QueryAsync([0x03], ct).ConfigureAwait(false);
        var mode = await QueryAsync([0x04], ct).ConfigureAwait(false);
        var sql = await QueryAsync([0x15, 0x01], ct).ConfigureAwait(false);
        var meter = await QueryAsync([0x15, 0x02], ct).ConfigureAwait(false);
        var level = meter is [0x15, 0x02, var hi, var lo, ..] ? (int)FromBcd([lo, hi]) : (int?)null;
        var hz = freq is [0x03, .. var digits] ? (long?)FromBcd(digits) : null;
        var open = sql is [0x15, 0x01, 0x01, ..];
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = mode is [0x04, var m, ..] ? ModeName(m) : null,
            Receiving = open,
            SignalBars = level is { } l ? Math.Clamp((int)Math.Round(l / 241.0 * 5), 0, 5) : null,
            RssiDbm = level is { } s ? SMeterToDbm(s) : null,
            Lines = hz is { } h ? [$"{StatusXml.FormatMhz(h)} MHz {(mode is [0x04, var mm, ..] ? ModeName(mm) : "")}".Trim()] : [],
        };
    }

    /// <summary>Icom meter scale: 0 = S0, 120 = S9 (about -73 dBm), 241 = S9+60 dB.</summary>
    public static int SMeterToDbm(int level) =>
        level <= 120 ? -127 + (int)Math.Round(level * 54 / 120.0) : -73 + (int)Math.Round((level - 120) * 60 / 121.0);

    public static string ModeName(byte mode) => mode switch
    {
        0x00 => "LSB", 0x01 => "USB", 0x02 => "AM", 0x03 => "CW", 0x04 => "RTTY", 0x05 => "FM",
        0x06 => "WFM", 0x07 => "CW-R", 0x08 => "RTTY-R", 0x17 => "DV",
        // The IC-R8600's other digital modes (P25, NXDN, dPMR, DCR) use codes not confirmed here.
        _ => $"Mode {mode:X2}h",
    };

    /// <summary>Little-endian packed BCD (frequency) or big-endian when reversed by the caller (levels).</summary>
    public static long FromBcd(ReadOnlySpan<byte> littleEndian)
    {
        long value = 0, scale = 1;
        foreach (var b in littleEndian)
        {
            value += (b & 0x0F) * scale + (b >> 4) * scale * 10;
            scale *= 100;
        }
        return value;
    }

    /// <summary>0-255 as two big-endian BCD bytes (0x02 0x55 = 255), as CI-V level commands use.</summary>
    public static byte[] LevelBcd(int value)
    {
        value = Math.Clamp(value, 0, 255);
        return [(byte)(value / 100), (byte)(((value / 10 % 10) << 4) | (value % 10))];
    }

    private async Task<int?> GetLevelAsync(byte sub, int appMax, CancellationToken ct) =>
        await QueryAsync([0x14, sub], ct).ConfigureAwait(false) is [0x14, _, var hi, var lo, ..]
            ? Levels.ToApp((int)FromBcd([lo, hi]), 255, appMax) : null;

    private async Task<bool> SetLevelAsync(byte sub, int app, int appMax, CancellationToken ct) =>
        await QueryAsync([0x14, sub, .. LevelBcd(Levels.FromApp(app, 255, appMax))], ct).ConfigureAwait(false) is [0xFB];

    public Task<int?> GetVolumeAsync(CancellationToken ct) => GetLevelAsync(0x01, Levels.AppMaxVolume, ct);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => SetLevelAsync(0x01, appLevel, Levels.AppMaxVolume, ct);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => GetLevelAsync(0x03, Levels.AppMaxSquelch, ct);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => SetLevelAsync(0x03, appLevel, Levels.AppMaxSquelch, ct);

    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct) => key switch
    {
        "S" => await QueryAsync([0x0E, 0x01], ct).ConfigureAwait(false) is [0xFB],   // start scan
        "H" => await QueryAsync([0x0E, 0x00], ct).ConfigureAwait(false) is [0xFB],   // stop scan
        _ => false,
    };

    /// <summary>Little-endian packed BCD of <paramref name="value"/> in <paramref name="bytes"/> bytes (CI-V frequency).</summary>
    public static byte[] ToBcd(long value, int bytes)
    {
        var result = new byte[bytes];
        for (var i = 0; i < bytes; i++)
        {
            result[i] = (byte)(((value / 10 % 10) << 4) | (value % 10));
            value /= 100;
        }
        return result;
    }

    /// <summary>Stops a scan (0E 00), sets the frequency (05, five BCD bytes) and, when given, the mode (06).</summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        try { await QueryAsync([0x0E, 0x00], ct).ConfigureAwait(false); }
        catch (TimeoutException) { }
        if (await QueryAsync([0x05, .. ToBcd(hz, 5)], ct).ConfigureAwait(false) is not [0xFB]) return false;
        byte[]? mode = modulation?.ToUpperInvariant() switch
        {
            "AM" => [0x06, 0x02],
            "FM" => [0x06, 0x05, 0x01],
            "NFM" => [0x06, 0x05, 0x02],
            "WFM" => [0x06, 0x06],
            _ => null,
        };
        if (mode is not null)
        {
            try { await QueryAsync(mode, ct).ConfigureAwait(false); }
            catch (TimeoutException) { }   // the frequency is what matters
        }
        return true;
    }

    public ValueTask DisposeAsync() => _port.DisposeAsync();
}
