using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Yaesu radios with the ";"-terminated ASCII CAT ("newcat"): FT-991/991A, FT-710, FT-891, FT-450/450D,
/// FTDX10, FTDX101D/MP, FTDX3000 and others. ID → "IDnnnn;"; FA (frequency in Hz), MD0 (mode),
/// SM0 (S-meter 0-255), BY (busy = squelch open, where the radio has it), AG0 (AF gain 0-255) and
/// SQ0 (squelch, 0-100 on most models). Auto-information is turned off while connected.
/// Only reads and receive-side settings are sent: nothing that transmits.
/// Sources: hamlib's newcat backend and the FT-991A and FTDX10 CAT reference manuals.
/// </summary>
public sealed class YaesuCatDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 4800;

    public static readonly IReadOnlyDictionary<string, string> Models = new Dictionary<string, string>
    {
        ["0570"] = "FT-991", ["0670"] = "FT-991A", ["0800"] = "FT-710", ["0761"] = "FTDX10", ["0681"] = "FTDX101D",
        ["0682"] = "FTDX101MP", ["0241"] = "FT-450", ["0244"] = "FT-450D", ["0135"] = "FT-891", ["0650"] = "FT-891", ["0462"] = "FTDX3000",
    };

    /// <summary>S-meter reading above which the squelch is taken as open on radios without BY.</summary>
    public const int OpenThreshold = 20;

    private readonly PortReader _port;
    private readonly SemicolonCat _cat;
    private string _model = "Yaesu";
    private string? _savedAi;
    private bool _noBusy;

    public YaesuCatDriver(ITransport transport)
    {
        _port = new PortReader(transport);
        _cat = new SemicolonCat(_port);
    }

    public string Description => $"{_port.Description} (Yaesu CAT)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    /// <summary>Squelch full scale: 100 on current models, 255 on the FT-450 and FTDX3000.</summary>
    public static int SquelchMax(string model) => model is "FT-450" or "FT-450D" or "FTDX3000" ? 255 : 100;

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var id = await _cat.QueryAsync("ID", ct).ConfigureAwait(false)
                 ?? throw new IOException($"{_port.Description}: the radio refused ID.");
        var number = id[2..].Trim();
        _model = Models.GetValueOrDefault(number, $"Yaesu ID {number}");
        _savedAi = await _cat.AutoInfoOffAsync(ct).ConfigureAwait(false);
        return (_model, $"ID {number}");
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        var fa = await _cat.QueryAsync("FA", ct).ConfigureAwait(false);
        var md = await _cat.QueryAsync("MD0", ct).ConfigureAwait(false);
        var sm = await _cat.QueryAsync("SM0", ct).ConfigureAwait(false);
        string? by = null;
        if (!_noBusy)
        {
            by = await _cat.QueryAsync("BY", ct).ConfigureAwait(false);
            if (by is null) _noBusy = true;
        }
        return Parse(fa, md, sm, by);
    }

    /// <summary>Builds the status from the replies (each without ";"): "FA145125000", "MD04", "SM0120", "BY10".</summary>
    public static ReceiverStatus Parse(string? fa, string? md, string? sm, string? by)
    {
        long? hz = fa is { Length: > 2 } && long.TryParse(fa[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var f) ? f : null;
        var modulation = md is { Length: >= 4 } ? ModeName(md[3]) : null;
        int? raw = sm is { Length: > 3 } && int.TryParse(sm[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : null;
        var open = by is { Length: >= 3 } ? by[2] == '1' : raw is { } r && r > OpenThreshold;
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = modulation,
            Receiving = open,
            SignalBars = raw is { } b ? Math.Clamp((int)Math.Round(b * 5.0 / 255), 0, 5) : null,
            RssiDbm = raw is { } d ? MeterToDbm(d) : null,
            Lines = hz is { } h ? [$"{StatusXml.FormatMhz(h)} MHz {modulation}".Trim()] : [],
        };
    }

    /// <summary>Rough: S9 is about a reading of 130 (-73 dBm), full scale S9+60 dB.</summary>
    public static int MeterToDbm(int raw) => KenwoodDriver.MeterToDbm(raw, 130, 255);

    public static string ModeName(char code) => code switch
    {
        '1' => "LSB", '2' => "USB", '3' => "CW", '4' => "FM", '5' => "AM", '6' => "RTTY-L", '7' => "CW-R", '8' => "DATA-L",
        '9' => "RTTY-U", 'A' => "DATA-FM", 'B' => "NFM", 'C' => "DATA-U", 'D' => "AM-N", 'E' => "C4FM", 'F' => "DATA-NFM",
        _ => $"Mode {code}",
    };

    public async Task<int?> GetVolumeAsync(CancellationToken ct) =>
        await _cat.LevelAsync("AG0", ct).ConfigureAwait(false) is { } v ? Levels.ToApp(v, 255, Levels.AppMaxVolume) : null;

    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) =>
        _cat.SetLevelAsync("AG0", Levels.FromApp(appLevel, 255, Levels.AppMaxVolume), ct);

    public async Task<int?> GetSquelchAsync(CancellationToken ct) =>
        await _cat.LevelAsync("SQ0", ct).ConfigureAwait(false) is { } v ? Levels.ToApp(v, SquelchMax(_model), Levels.AppMaxSquelch) : null;

    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) =>
        _cat.SetLevelAsync("SQ0", Levels.FromApp(appLevel, SquelchMax(_model), Levels.AppMaxSquelch), ct);

    /// <summary>The knob keys step the VFO like the microphone's up/down buttons (UP/DN, no reply).</summary>
    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct)
    {
        var cmd = key switch { ">" => "UP", "<" => "DN", _ => null };
        if (cmd is null) return false;
        await _cat.SendAsync(cmd, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>FA (9 digits, Hz) and MD0 (4 FM, 5 AM), then FA is read back to check.</summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        await _cat.SendAsync($"FA{hz:D9}", ct).ConfigureAwait(false);
        var mode = modulation?.ToUpperInvariant() switch { "AM" => "5", "FM" or "NFM" or "WFM" => "4", _ => null };
        if (mode is not null) await _cat.SendAsync("MD0" + mode, ct).ConfigureAwait(false);
        var fa = await _cat.QueryAsync("FA", ct).ConfigureAwait(false);
        return fa is { Length: > 2 } && long.TryParse(fa[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var now) && now == hz;
    }

    public async ValueTask DisposeAsync()
    {
        await _cat.RestoreAsync(_savedAi).ConfigureAwait(false);
        await _port.DisposeAsync().ConfigureAwait(false);
    }
}
