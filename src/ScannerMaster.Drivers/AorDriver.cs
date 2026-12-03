using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// AOR receivers: AR-DV1, AR5001D/AR5700D and AR8200/AR8600 (ASCII two-letter commands ending in CR;
/// "?" means an error). Status comes from RX (frequency, mode, memory/search state, text tag) plus LM
/// (signal and squelch). Which dialect is spoken is worked out from the replies:
/// <list type="bullet">
/// <item>AR-DV1: RX reports the frequency in MHz with a decimal point; volume AG 00-99, squelch NQ 00-99.</item>
/// <item>AR5001D/AR5700D: VR answers "VER-…"; volume VL 000-255, squelch NQ 000-255.</item>
/// <item>AR8200/AR8600: neither; volume and squelch are knobs the PC can't reach.</item>
/// </list>
/// The front panel is locked while the PC is connected; "EX" is sent on disconnect to release it.
/// Sources: AOR's AR-DV1 and AR5001D command lists, AR5700D additions, and hamlib's aor backend.
/// </summary>
public sealed class AorDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 115200;

    public enum Dialect { ArDv1, Ar5001D, Ar8x00 }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly PortReader _port;
    private Dialect _dialect = Dialect.Ar8x00;
    private string? _lastGood;

    public AorDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (AOR)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Dialect Detected => _dialect;

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    /// <summary>Sends a command; returns the reply line ("" for a bare acknowledgement), or null for "?".</summary>
    private async Task<string?> QueryAsync(string command, CancellationToken ct)
    {
        _port.Discard();
        await _port.WriteLineAsync(command, "\r", ct).ConfigureAwait(false);
        var line = await _port.ReadLineAsync(Timeout, ct, keepEmpty: true).ConfigureAwait(false);
        // With result codes on (RE1) an AR-DV1 puts two digits first, e.g. "20AG50".
        if (line.Length > 2 && char.IsAsciiDigit(line[0]) && char.IsAsciiDigit(line[1]) && char.IsAsciiLetter(line[2])) line = line[2..];
        return line.StartsWith('?') ? null : line;
    }

    /// <summary>The value after a two-letter reply header ("AG50" → "50").</summary>
    private static string? Value(string? reply, string cmd) =>
        reply is not null && reply.StartsWith(cmd, StringComparison.Ordinal) ? reply[cmd.Length..].Trim() : null;

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var vr = await QueryAsync("VR", ct).ConfigureAwait(false);
        var rx = await QueryAsync("RX", ct).ConfigureAwait(false)
                 ?? throw new IOException($"{_port.Description}: the receiver refused RX.");
        _dialect = DetectDialect(vr, rx);
        var version = vr is null ? "?" : vr.StartsWith("VER-", StringComparison.Ordinal) ? vr[4..] : vr.TrimStart('V', 'R', ' ');
        var model = _dialect switch
        {
            Dialect.ArDv1 => "AR-DV1",
            Dialect.Ar5001D => "AR5001D/AR5700D",
            _ => "AR8200/AR8600",
        };
        return (model, version.Length == 0 ? "?" : version);
    }

    public static Dialect DetectDialect(string? vr, string rx)
    {
        var rf = Token(rx, "RF");
        if (rf is not null && rf.Contains('.')) return Dialect.ArDv1;
        if (vr is not null && vr.StartsWith("VER-", StringComparison.Ordinal)) return Dialect.Ar5001D;
        return Dialect.Ar8x00;
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        var rx = await QueryAsync("RX", ct).ConfigureAwait(false) ?? _lastGood ?? "";
        _lastGood = rx;
        var lm = _dialect == Dialect.ArDv1 && Token(rx, "LM") is not null ? null : await QueryAsync("LM", ct).ConfigureAwait(false);
        return Parse(_dialect, rx, lm);
    }

    public static ReceiverStatus Parse(Dialect dialect, string rx, string? lm)
    {
        var hz = Frequency(Token(rx, "RF"));
        var modulation = ModeName(dialect, Token(rx, "MD"));
        var tag = TextAfter(rx, " TT") ?? TextAfter(rx, " TM");
        var (open, bars) = Meter(dialect, lm ?? (Token(rx, "LM") is { } l ? "LM" + l : null));
        var head = rx.TrimStart().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t != "RX") ?? "";
        var mode = head.Length >= 2 ? head[..2] : head;
        var memory = mode is "MR" or "MS" or "SM";
        return new ReceiverStatus
        {
            Mode = mode switch
            {
                "VF" or "VA" or "VB" or "VV" => "VFO",
                "VS" or "SR" or "SS" => "Search",
                "MR" => "Memory",
                "MS" or "SM" => "Scan",
                _ => "VFO",
            },
            System = memory && head.Length >= 4 && char.IsAsciiDigit(head[2]) ? $"Bank {head[2..4]}" : null,
            Channel = string.IsNullOrWhiteSpace(tag) ? null : tag.Trim(),
            FrequencyHz = hz,
            Modulation = modulation,
            Receiving = open,
            SignalBars = bars,
            Lines = hz is { } f ? [$"{StatusXml.FormatMhz(f)} MHz {modulation}".Trim()] : [],
        };
    }

    /// <summary>"RF0145.12500" (MHz) or "RF0145125000" (Hz).</summary>
    public static long? Frequency(string? rf)
    {
        if (string.IsNullOrEmpty(rf)) return null;
        if (rf.Contains('.'))
            return double.TryParse(rf, NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) ? (long)Math.Round(mhz * 1e6) : null;
        return long.TryParse(rf, NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? h : null;
    }

    public static string? ModeName(Dialect dialect, string? md)
    {
        if (string.IsNullOrEmpty(md)) return null;
        switch (dialect)
        {
            case Dialect.ArDv1 when md.Length >= 3:
                // MDdan: d = digital mode being decoded, a = decode setting, n = analogue mode.
                var digital = md[0] switch { '1' => "D-STAR", '2' => "YAESU", '3' => "ALINCO", '4' => "NXDN", '5' => "P25", '6' => "dPMR", '7' => "DMR", _ => null };
                return digital ?? md[2] switch { '0' => "FM", '1' => "AM", '2' => "SAH", '3' => "SAL", '4' => "USB", '5' => "LSB", '6' => "CW", _ => null };
            case Dialect.Ar5001D when int.TryParse(md, out var m):
                return m switch
                {
                    0 => "FM", 1 => "FMST", 2 => "AM", 3 => "SAM", 4 => "USB", 5 => "LSB", 6 => "CW", 7 => "ISB", 8 => "AIQ",
                    40 => "Auto", 41 => "NXDN", 42 => "dPMR", 43 => "DMR", 45 => "P25", 46 => "D-STAR", 47 => "YAESU", 48 => "ALINCO",
                    >= 21 and <= 35 => "WFM", _ => null,
                };
            case Dialect.Ar8x00 when int.TryParse(md, out var m):
                return m switch { 0 => "WFM", 1 => "NFM", 2 => "AM", 3 => "USB", 4 => "LSB", 5 => "CW", 6 => "SFM", 7 => "WAM", 8 => "NAM", _ => null };
            default:
                return null;
        }
    }

    /// <summary>
    /// Squelch state and bars from an LM reply. AR-DV1 "LMkkkc" (c = 0 closed); AR5001D "LMaxx"
    /// (a = '%' closed, xx hex); AR8200/AR8600 "LMnn" with '%' somewhere when closed (sources differ on where).
    /// </summary>
    public static (bool Open, int? Bars) Meter(Dialect dialect, string? lm)
    {
        if (lm is null || !lm.StartsWith("LM", StringComparison.Ordinal)) return (false, null);
        var v = lm[2..];
        switch (dialect)
        {
            case Dialect.ArDv1 when v.Length >= 4:
                var level = int.TryParse(v[..3], out var k) ? k : 0;
                return (v[3] != '0', Math.Clamp((int)Math.Round(level * 5 / 255.0), 0, 5));
            case Dialect.Ar5001D when v.Length >= 3:
                var hex = int.TryParse(v[1..3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var x) ? x : 0;
                return (v[0] != '%', Math.Clamp((int)Math.Round(hex * 5 / 255.0), 0, 5));
            default:
                var digits = new string(v.Where(char.IsAsciiDigit).ToArray());
                var raw = int.TryParse(digits, out var d) ? d : 0;
                return (!v.Contains('%'), Math.Clamp((int)Math.Round(raw * 5 / 140.0), 0, 5));
        }
    }

    /// <summary>The value of a "XXvalue" token in a space-separated reply.</summary>
    private static string? Token(string reply, string name) =>
        reply.Split(' ', StringSplitOptions.RemoveEmptyEntries)
             .FirstOrDefault(t => t.StartsWith(name, StringComparison.Ordinal) && t.Length > name.Length)?[name.Length..];

    private static string? TextAfter(string reply, string marker)
    {
        var i = reply.IndexOf(marker, StringComparison.Ordinal);
        return i < 0 ? null : reply[(i + marker.Length)..];
    }

    private (string Cmd, int Max)? VolumeCommand => _dialect switch
    {
        Dialect.ArDv1 => ("AG", 99),
        Dialect.Ar5001D => ("VL", 255),
        _ => null,
    };

    private (string Cmd, int Max)? SquelchCommand => _dialect switch
    {
        Dialect.ArDv1 => ("NQ", 99),
        Dialect.Ar5001D => ("NQ", 255),
        _ => null,
    };

    private async Task<int?> GetLevelAsync((string Cmd, int Max)? c, int appMax, CancellationToken ct)
    {
        if (c is not { } cmd) return null;
        var v = Value(await QueryAsync(cmd.Cmd, ct).ConfigureAwait(false), cmd.Cmd)?.TrimStart('+');
        return int.TryParse(v, out var n) ? Levels.ToApp(n, cmd.Max, appMax) : null;
    }

    private async Task<bool> SetLevelAsync((string Cmd, int Max)? c, int app, int appMax, CancellationToken ct)
    {
        if (c is not { } cmd) return false;
        var digits = cmd.Max > 99 ? 3 : 2;
        var value = Levels.FromApp(app, cmd.Max, appMax).ToString($"D{digits}", CultureInfo.InvariantCulture);
        return await QueryAsync(cmd.Cmd + value, ct).ConfigureAwait(false) is not null;
    }

    public Task<int?> GetVolumeAsync(CancellationToken ct) => GetLevelAsync(VolumeCommand, Levels.AppMaxVolume, ct);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => SetLevelAsync(VolumeCommand, appLevel, Levels.AppMaxVolume, ct);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => GetLevelAsync(SquelchCommand, Levels.AppMaxSquelch, ct);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => SetLevelAsync(SquelchCommand, appLevel, Levels.AppMaxSquelch, ct);

    /// <summary>The knob steps to the next/previous channel or frequency (AR-DV1 ZK/ZJ).</summary>
    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct) => (_dialect, key) switch
    {
        (Dialect.ArDv1, ">") => await QueryAsync("ZK", ct).ConfigureAwait(false) is not null,
        (Dialect.ArDv1, "<") => await QueryAsync("ZJ", ct).ConfigureAwait(false) is not null,
        _ => false,
    };

    /// <summary>
    /// RF sets the VFO frequency: in MHz with a decimal point on the AR-DV1 (as it reports it), in Hz (10 digits)
    /// on the others, as hamlib does. The mode is left alone (each model numbers modes differently). [verify]
    /// </summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        var rf = _dialect == Dialect.ArDv1
            ? "RF" + (hz / 1e6).ToString("0000.00000", CultureInfo.InvariantCulture)
            : "RF" + hz.ToString("D10", CultureInfo.InvariantCulture);
        return await QueryAsync(rf, ct).ConfigureAwait(false) is not null;
    }

    public async ValueTask DisposeAsync()
    {
        // Give the front panel back.
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await _port.WriteLineAsync("EX", "\r", cts.Token).ConfigureAwait(false);
        }
        catch { /* best effort: the port may already be gone */ }
        await _port.DisposeAsync().ConfigureAwait(false);
    }
}
