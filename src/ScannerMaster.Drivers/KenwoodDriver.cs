using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Kenwood radios used as receivers. Two dialects, told apart by how the radio answers ID:
/// <list type="bullet">
/// <item>TS series (TS-480, TS-590S/SG, TS-890S, TS-990S, TS-2000): ";"-terminated CAT. ID → "IDnnn;";
/// FA (11 digits, Hz), MD (OM0 on the TS-990S), SM (S-meter), BY (busy = squelch open), AG (AF gain
/// 0-255) and SQ (squelch 0-255). Auto-information is turned off while connected (AI0) and put back
/// on disconnect.</item>
/// <item>TH-D74/TH-D75 (and, partly, TH-D72/TH-F6A): CR-terminated, a space after the command.
/// ID → "ID TH-D74"; FQ/MD/BY/SM/SQ take the band (0 = A); AG is AF volume 0-200; SQ is 0-5.</item>
/// </list>
/// Only reads and receive-side settings (volume, squelch, up/down) are sent: nothing that transmits.
/// Sources: hamlib's kenwood backend (kenwood.c, ts480/590/890s/990s/2000.c, th.c, thd74.c),
/// the TS-990S PC command manual, and LA3QMA's TH-D74 command notes.
/// </summary>
public sealed class KenwoodDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 9600;

    public enum Dialect { Ts, Th }

    /// <summary>TS-series ID numbers.</summary>
    public static readonly IReadOnlyDictionary<string, string> TsModels = new Dictionary<string, string>
    {
        ["019"] = "TS-2000", ["020"] = "TS-480", ["021"] = "TS-590S", ["022"] = "TS-990S", ["023"] = "TS-590SG", ["024"] = "TS-890S",
    };

    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(600);

    private readonly PortReader _port;
    private Dialect _dialect;
    private string _model = "Kenwood";
    private string? _savedAi;
    private string _agCommand = "AG0";
    private bool _noBusy;

    private readonly SemicolonCat _cat;

    public KenwoodDriver(ITransport transport)
    {
        _port = new PortReader(transport);
        _cat = new SemicolonCat(_port);
    }

    public string Description => $"{_port.Description} (Kenwood)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Dialect Detected => _dialect;

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    private Task<string?> TsAsync(string command, CancellationToken ct, TimeSpan? timeout = null) => _cat.QueryAsync(command, ct, timeout);

    /// <summary>TH: sends "cmd" + CR and returns the reply line, or null for "?" / "N".</summary>
    private async Task<string?> ThAsync(string command, CancellationToken ct, TimeSpan? timeout = null)
    {
        _port.Discard();
        await _port.WriteLineAsync(command, "\r", ct).ConfigureAwait(false);
        var head = command.Split(' ')[0];
        var deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException($"{_port.Description}: no reply to {head}.");
            var line = await _port.ReadLineAsync(left, ct).ConfigureAwait(false);
            if (line is "?" or "N") return null;
            if (line.StartsWith(head, StringComparison.Ordinal)) return line;
        }
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        try
        {
            if (await TsAsync("ID", ct, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false) is { } id && id.Length >= 5)
            {
                _dialect = Dialect.Ts;
                var number = id[2..].Trim();
                _model = TsModels.GetValueOrDefault(number, $"Kenwood ID {number}");
                _savedAi = await _cat.AutoInfoOffAsync(ct).ConfigureAwait(false);
                if (_model == "TS-890S") _agCommand = await ProbeAgAsync(ct).ConfigureAwait(false);
                return (_model, $"ID {number}");
            }
        }
        catch (TimeoutException) { }

        // The handhelds wait for CR; the CR first clears whatever the TS probe left in their buffer.
        // Its "?" for the TS probe comes back first; let it arrive so the next query discards it.
        await _port.WriteAsync([(byte)'\r'], ct).ConfigureAwait(false);
        await Task.Delay(150, ct).ConfigureAwait(false);
        var th = await ThAsync("ID", ct).ConfigureAwait(false)
                 ?? throw new IOException($"{_port.Description}: the radio refused ID.");
        _dialect = Dialect.Th;
        _model = th.Length > 3 ? th[3..].Trim() : "Kenwood TH";
        string fv;
        try { fv = Value(await ThAsync("FV", ct).ConfigureAwait(false), "FV") ?? "?"; }
        catch (TimeoutException) { fv = "?"; }
        return (_model, fv);
    }

    /// <summary>The TS-890S's AF gain command isn't documented here: try the forms hamlib tries.</summary>
    private async Task<string> ProbeAgAsync(CancellationToken ct)
    {
        foreach (var cmd in new[] { "AG", "AG1", "AG0" })
        {
            try
            {
                if (await TsAsync(cmd, ct).ConfigureAwait(false) is { } r && r.Length >= cmd.Length + 3 && r[cmd.Length..].All(char.IsAsciiDigit)) return cmd;
            }
            catch (TimeoutException) { }
        }
        return "AG0";
    }

    private static string? Value(string? reply, string head) =>
        reply is not null && reply.StartsWith(head, StringComparison.Ordinal) ? reply[head.Length..].Trim() : null;

    public Task<ReceiverStatus> PollAsync(CancellationToken ct) =>
        _dialect == Dialect.Ts ? PollTsAsync(ct) : PollThAsync(ct);

    private async Task<ReceiverStatus> PollTsAsync(CancellationToken ct)
    {
        var fa = await TsAsync("FA", ct).ConfigureAwait(false);
        var md = _model == "TS-990S" ? await TsAsync("OM0", ct).ConfigureAwait(false) : await TsAsync("MD", ct).ConfigureAwait(false);
        var sm = await TsAsync(_model == "TS-890S" ? "SM" : "SM0", ct).ConfigureAwait(false);
        string? by = null;
        if (!_noBusy)
        {
            by = await TsAsync("BY", ct).ConfigureAwait(false);
            if (by is null) _noBusy = true;
        }
        return ParseTs(_model, fa, md, sm, by);
    }

    /// <summary>Builds the status from TS replies (each without its ";").</summary>
    public static ReceiverStatus ParseTs(string model, string? fa, string? md, string? sm, string? by)
    {
        long? hz = fa is { Length: > 2 } && long.TryParse(fa[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var f) ? f : null;
        var modeCode = md is null ? null : model == "TS-990S" ? (md.Length >= 4 ? md[3] : (char?)null) : (md.Length >= 3 ? md[2] : null);
        var modulation = modeCode is { } c ? TsModeName(c) : null;
        int? raw = sm is { Length: > 2 } && int.TryParse(sm[(model == "TS-890S" ? 2 : 3)..], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null;
        var (max, s9) = TsMeterScale(model);
        var open = by is { Length: >= 3 } ? by[2] == '1' : raw is { } r && r > 0;
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = modulation,
            Receiving = open,
            SignalBars = raw is { } b ? Math.Clamp((int)Math.Round(b * 5.0 / max), 0, 5) : null,
            RssiDbm = raw is { } d ? MeterToDbm(d, s9, max) : null,
            Lines = hz is { } h ? [$"{StatusXml.FormatMhz(h)} MHz {modulation}".Trim()] : [],
        };
    }

    /// <summary>S-meter full scale and the reading at S9, per model (hamlib calibration tables).</summary>
    public static (int Max, int S9) TsMeterScale(string model) => model switch
    {
        "TS-480" => (20, 10),
        "TS-890S" or "TS-990S" => (70, 35),
        _ => (30, 15),   // TS-590S/SG, TS-2000 main band
    };

    /// <summary>Linear below S9 (S0 = S9 - 54 dB) and above it (full scale = S9 + 60 dB); S9 = -73 dBm.</summary>
    public static int MeterToDbm(int raw, int s9, int max) =>
        raw <= s9 ? -127 + (int)Math.Round(raw * 54.0 / s9) : -73 + (int)Math.Round((raw - s9) * 60.0 / (max - s9));

    public static string TsModeName(char code) => code switch
    {
        '1' => "LSB", '2' => "USB", '3' => "CW", '4' => "FM", '5' => "AM", '6' => "FSK", '7' => "CW-R", '9' => "FSK-R",
        'A' => "PSK", 'B' => "PSK-R",
        'C' => "LSB-D", 'D' => "USB-D", 'E' => "FM-D", 'F' => "AM-D",   // TS-990S data modes
        _ => $"Mode {code}",
    };

    private async Task<ReceiverStatus> PollThAsync(CancellationToken ct)
    {
        var fq = await ThAsync("FQ 0", ct).ConfigureAwait(false);
        string? md = null, by = null, sm = null;
        try { md = await ThAsync("MD 0", ct).ConfigureAwait(false); } catch (TimeoutException) { }
        try { by = await ThAsync("BY 0", ct).ConfigureAwait(false); } catch (TimeoutException) { }
        try { sm = await ThAsync("SM 0", ct).ConfigureAwait(false); } catch (TimeoutException) { }
        return ParseTh(_model, fq, md, by, sm);
    }

    /// <summary>Builds the status from TH replies: "FQ 0,0145125000", "MD 0,0", "BY 0,1", "SM 0,3".</summary>
    public static ReceiverStatus ParseTh(string model, string? fq, string? md, string? by, string? sm)
    {
        static string? Field(string? reply, int index)
        {
            if (reply is null || reply.Length < 3) return null;
            var parts = reply[2..].Trim().Split(',');
            return index < parts.Length ? parts[index].Trim() : null;
        }
        long? hz = Field(fq, 1) is { Length: >= 10 } f && long.TryParse(f, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
        if (hz is null && Field(fq, 0) is { Length: >= 10 } f0 && long.TryParse(f0, NumberStyles.None, CultureInfo.InvariantCulture, out var v0)) hz = v0;   // TH-F6A: "FQ freq,step"
        var modulation = Field(md, 1) is [var m] ? ThModeName(m) : null;
        var open = Field(by, 1) == "1";
        int? bars = Field(sm, 1) is { } s && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n, 0, 5) : null;
        if (!open) bars = 0;
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = modulation,
            Receiving = open,
            SignalBars = bars ?? (open ? 3 : 0),
            Lines = hz is { } h ? [$"{StatusXml.FormatMhz(h)} MHz {modulation}".Trim()] : [],
        };
    }

    public static string ThModeName(char code) => code switch
    {
        '0' => "FM", '1' => "DV", '2' => "AM", '3' => "LSB", '4' => "USB", '5' => "CW", '6' => "NFM", '7' => "DR", '8' => "WFM", '9' => "CW-R",
        _ => $"Mode {code}",
    };

    private async Task<int?> TsLevelAsync(string cmd, int max, int appMax, CancellationToken ct) =>
        await _cat.LevelAsync(cmd, ct).ConfigureAwait(false) is { } v ? Levels.ToApp(v, max, appMax) : null;

    private Task<bool> TsSetLevelAsync(string cmd, int app, int max, int appMax, CancellationToken ct) =>
        _cat.SetLevelAsync(cmd, Levels.FromApp(app, max, appMax), ct);

    private async Task<int?> ThLevelAsync(string cmd, string head, int max, int appMax, CancellationToken ct)
    {
        var r = await ThAsync(cmd, ct).ConfigureAwait(false);
        var value = r?[head.Length..].Trim().Split(',')[^1];
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? Levels.ToApp(v, max, appMax) : null;
    }

    private string TsSquelch => _model == "TS-890S" ? "SQ" : "SQ0";

    public Task<int?> GetVolumeAsync(CancellationToken ct) => _dialect == Dialect.Ts
        ? TsLevelAsync(_agCommand, 255, Levels.AppMaxVolume, ct)
        : ThLevelAsync("AG", "AG", 200, Levels.AppMaxVolume, ct);

    public async Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct)
    {
        if (_dialect == Dialect.Ts) return await TsSetLevelAsync(_agCommand, appLevel, 255, Levels.AppMaxVolume, ct).ConfigureAwait(false);
        return await ThAsync($"AG {Levels.FromApp(appLevel, 200, Levels.AppMaxVolume):D3}", ct).ConfigureAwait(false) is not null;
    }

    public Task<int?> GetSquelchAsync(CancellationToken ct) => _dialect == Dialect.Ts
        ? TsLevelAsync(TsSquelch, 255, Levels.AppMaxSquelch, ct)
        : ThLevelAsync("SQ 0", "SQ", 5, Levels.AppMaxSquelch, ct);

    public async Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct)
    {
        if (_dialect == Dialect.Ts) return await TsSetLevelAsync(TsSquelch, appLevel, 255, Levels.AppMaxSquelch, ct).ConfigureAwait(false);
        return await ThAsync($"SQ 0,{Levels.FromApp(appLevel, 5, Levels.AppMaxSquelch)}", ct).ConfigureAwait(false) is not null;
    }

    /// <summary>TS: the knob keys step the VFO (UP/DN, no reply). The handhelds take no keys.</summary>
    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct)
    {
        if (_dialect != Dialect.Ts) return false;
        var cmd = key switch { ">" => "UP", "<" => "DN", _ => null };
        if (cmd is null) return false;
        await _cat.SendAsync(cmd, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// TS series: FA (11 digits, Hz) and MD (4 FM, 5 AM), then FA is read back to check. The TH handhelds set
    /// frequencies only through a long FO record, which isn't attempted, so they can't be tuned from here.
    /// </summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        if (_dialect != Dialect.Ts) return false;
        await _cat.SendAsync($"FA{hz:D11}", ct).ConfigureAwait(false);
        var mode = modulation?.ToUpperInvariant() switch { "AM" => "5", "FM" or "NFM" or "WFM" => "4", _ => null };
        if (mode is not null && _model != "TS-990S") await _cat.SendAsync("MD" + mode, ct).ConfigureAwait(false);
        var fa = await TsAsync("FA", ct).ConfigureAwait(false);
        return fa is { Length: > 2 } && long.TryParse(fa[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var now) && now == hz;
    }

    public async ValueTask DisposeAsync()
    {
        if (_dialect == Dialect.Ts) await _cat.RestoreAsync(_savedAi).ConfigureAwait(false);
        await _port.DisposeAsync().ConfigureAwait(false);
    }
}
