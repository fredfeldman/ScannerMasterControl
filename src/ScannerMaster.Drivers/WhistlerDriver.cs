using System.Globalization;
using System.Text;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Whistler scanners over the binary Remote Control Interface Protocol (RCIP v1.7): TRX-1, TRX-2,
/// WS1080, WS1088, WS1095, WS1098; and, best effort, the older GRE-based WS1040/WS1065 (PSR-500/600).
/// Frames are STX code data ETX sum (sum = code + data + ETX, 8 bits) and replies are read by their
/// known lengths. Status comes from A (mode, squelch, frequency, modulation) and the L screen text
/// (scan list, object, talkgroup, radio ID); keys are sent with K. RCIP has no volume or squelch
/// commands. A missed reply right after a mode change is normal and is retried rather than treated
/// as a lost connection.
/// </summary>
public sealed class WhistlerDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 115200;
    private const byte Stx = 0x02, Etx = 0x03;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(400);

    /// <summary>SDS key codes → TRX/WS108x key numbers.</summary>
    public static readonly IReadOnlyDictionary<string, byte> Keys = new Dictionary<string, byte>
    {
        ["M"] = 17, ["E"] = 9, ["L"] = 1, ["F"] = 12, ["."] = 19,
        ["1"] = 29, ["2"] = 22, ["3"] = 30, ["4"] = 23, ["5"] = 31, ["6"] = 24, ["7"] = 32, ["8"] = 25, ["9"] = 33, ["0"] = 26,
        [">"] = 40, ["<"] = 41, ["^"] = 43,
    };

    private readonly PortReader _port;
    private readonly Dictionary<string, string> _tgNames = [];
    private ReceiverStatus _last = new() { Mode = "Scan" };
    private int _misses;
    private bool _psr;   // WS1040/WS1065 (PSR-500 type): 4-line screen, its own key numbers

    public WhistlerDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (Whistler)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    public static byte[] Frame(char code, params byte[] data)
    {
        var sum = (byte)code + Etx + data.Sum(b => b);
        return [Stx, (byte)code, .. data, Etx, (byte)sum];
    }

    /// <summary>Sends a command and reads the reply with that code and data length; null if it didn't come.</summary>
    private async Task<byte[]?> QueryAsync(char code, byte[] data, int replyLength, CancellationToken ct)
    {
        _port.Discard();
        await _port.WriteAsync(Frame(code, data), ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + Timeout;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if ((await _port.ReadExactAsync(1, deadline - DateTime.UtcNow, ct).ConfigureAwait(false))[0] != Stx) continue;
                var head = await _port.ReadExactAsync(1, deadline - DateTime.UtcNow, ct).ConfigureAwait(false);
                if (head[0] != (byte)code) continue;
                var rest = await _port.ReadExactAsync(replyLength + 2, deadline - DateTime.UtcNow, ct).ConfigureAwait(false);
                var body = rest[..replyLength];
                var sum = (byte)((byte)code + Etx + body.Sum(b => b));
                if (rest[replyLength] == Etx && rest[replyLength + 1] == sum) return body;
            }
        }
        catch (TimeoutException) { }
        return null;
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var v = await QueryAsync('V', [0x00], 13, ct).ConfigureAwait(false);
        if (v is not null)
        {
            var model = Encoding.ASCII.GetString(v, 1, 8).Trim();
            string Ver(byte b) => $"{b >> 4}.{b & 0x0F}";
            return (model, $"{Ver(v[10])} (DSP {Ver(v[11])})");
        }
        // The PSR-500-type models don't have V; they do answer A.
        if (await QueryAsync('A', [], 16, ct).ConfigureAwait(false) is null)
            throw new TimeoutException($"{_port.Description}: no Whistler scanner answered. It should be on, connected by USB, and not in a menu.");
        _psr = true;
        return ("WS1040/WS1065", "?");
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        var a = await QueryAsync('A', [], 16, ct).ConfigureAwait(false);
        var lcd = a is null ? null : await QueryAsync('L', [], _psr ? 66 : 99, ct).ConfigureAwait(false);
        if (a is null)
        {
            // Missed replies happen after mode changes; only a long silence means the scanner is gone.
            if (++_misses > 10) throw new TimeoutException($"{_port.Description}: the scanner stopped answering.");
            return _last;
        }
        _misses = 0;
        _last = Parse(a, lcd, _psr ? 4 : 6, _tgNames);
        return _last;
    }

    /// <summary>
    /// A: mode, sq, battL, battH, rssiL, rssiH, zmL, zmH, ledR, ledG, ledB, freq0..3 (LE Hz), rxmode.
    /// L: 16-character lines, then icon bytes (icons1 bits 0-2 = signal bars).
    /// Scan screen: line 1 scan list, line 2 object type (CONV/TGRP…), line 3 object name or TGID,
    /// line 4 mode and frequency (system name for a talkgroup), line 5 radio ID / tone.
    /// </summary>
    public static ReceiverStatus Parse(byte[] a, byte[]? lcd, int lineCount, Dictionary<string, string> tgNames)
    {
        var receiving = (a[1] & 0x03) != 0;
        var hz = (long)BitConverter.ToUInt32(a, 11);   // little-endian
        var rxMode = a[15] switch { 0 => "AM", 1 => "FM", 2 => "NFM", _ => null };
        var lines = new string[lineCount];
        int? bars = null;
        if (lcd is not null && lcd.Length >= lineCount * 16)
        {
            for (var i = 0; i < lineCount; i++)
                lines[i] = new string(lcd.AsSpan(i * 16, 16).ToArray().Select(b => b is >= 0x20 and < 0x7F ? (char)b : ' ').ToArray()).Trim();
            if (lcd.Length > lineCount * 16) bars = Math.Clamp(lcd[lineCount * 16] & 0x07, 0, 5);
        }
        else
        {
            for (var i = 0; i < lineCount; i++) lines[i] = "";
        }

        string? L(int i) => i < lines.Length && lines[i].Length > 0 ? lines[i] : null;
        var talkgroupObject = L(2)?.StartsWith("TGRP", StringComparison.OrdinalIgnoreCase) == true;
        string? tgid = null, name = L(3), unit = null;
        if (name is not null && name.StartsWith("TGID:", StringComparison.OrdinalIgnoreCase)) { tgid = name[5..].Trim(); name = null; }
        else if (talkgroupObject && name is not null && name.All(char.IsAsciiDigit)) { tgid = name; name = null; }
        if (L(5) is { } l5 && l5.StartsWith("RadioID:", StringComparison.OrdinalIgnoreCase)) unit = l5[8..].Trim();
        if (talkgroupObject && tgid is null && name is not null && L(5) is { } n5 && n5.All(char.IsAsciiDigit)) tgid = n5;

        // The screen alternates between a talkgroup's name and its number: remember the pairing so
        // the channel keeps one name for the whole call.
        var key = L(4) ?? "";
        if (tgid is not null && name is not null) tgNames[key + "|" + tgid] = name;
        if (talkgroupObject && name is not null) tgNames[key + "|last"] = name;
        if (name is null && tgid is not null) name = tgNames.GetValueOrDefault(key + "|" + tgid) ?? tgNames.GetValueOrDefault(key + "|last");

        var modWord = L(4)?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var modulation = modWord is "DMR" or "DMRs" or "P25" or "NXDN" or "AM" or "FM" or "NFM" or "WFM" ? modWord.TrimEnd('s') : rxMode;
        return new ReceiverStatus
        {
            Mode = a[0] switch { 0x0A => "Scan", 0x12 => "Search", 0x09 => "Monitor", _ => "Scan" },
            System = talkgroupObject ? L(4) : L(1),
            Department = talkgroupObject ? L(1) : null,
            Channel = receiving ? name : null,
            Tgid = receiving && (talkgroupObject || tgid is not null) ? tgid ?? "" : null,
            UnitId = unit,
            FrequencyHz = hz > 0 ? hz : null,
            Modulation = modulation,
            Receiving = receiving,
            SignalBars = bars ?? (receiving ? 3 : 0),
            RssiDbm = null,
            Lines = lines.Where(l => l.Length > 0).ToArray(),
        };
    }

    public Task<int?> GetVolumeAsync(CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => Task.FromResult(false);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => Task.FromResult(false);

    /// <summary>K has no reply. Only the TRX/WS108x key numbers are known.</summary>
    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct)
    {
        if (_psr || !Keys.TryGetValue(key, out var code)) return false;
        await _port.WriteAsync(Frame('K', code), ct).ConfigureAwait(false);
        return true;
    }

    public ValueTask DisposeAsync() => _port.DisposeAsync();

    internal static string Hex(byte[] b) => string.Join(' ', b.Select(x => x.ToString("X2", CultureInfo.InvariantCulture)));
}
