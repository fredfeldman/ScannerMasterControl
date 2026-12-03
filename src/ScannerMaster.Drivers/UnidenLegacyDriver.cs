using Uniden.Protocol;
using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Uniden scanners before the HomePatrol/SDS generation: BCD996XT/P2, BCD396XT, BCD325P2, BCD996T,
/// BC125AT, UBC125XLT, UBC126AT, BC75XLT and similar. Text commands ending in CR, replies "CMD,…".
/// Status comes from GLG (frequency or talkgroup, names, squelch) and STS (display lines, signal).
/// Volume and squelch need program mode on some models (BC125AT); that is tried when the direct
/// command is refused. These scanners have no favorites lists for the app to browse.
/// </summary>
public sealed class UnidenLegacyDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 115200;

    private const int MaxLevel = 15;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly PortReader _port;
    private bool _volNeedsProgramMode, _hasSts = true;

    public UnidenLegacyDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (Uniden)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(150);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    /// <summary>Sends one command and returns the reply's fields (after the command name). Null for ERR/NG.</summary>
    private async Task<string[]?> QueryAsync(string command, CancellationToken ct)
    {
        var name = command.Split(',')[0];
        _port.Discard();
        await _port.WriteLineAsync(command, "\r", ct).ConfigureAwait(false);
        while (true)
        {
            var line = await _port.ReadLineAsync(Timeout, ct).ConfigureAwait(false);
            if (line == "ERR") return null;
            if (!line.StartsWith(name + ",", StringComparison.Ordinal)) continue;   // stale or unrelated
            var fields = line.Split(',')[1..];
            return fields is ["NG"] or ["ERR"] ? null : fields;
        }
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var mdl = await QueryAsync("MDL", ct).ConfigureAwait(false) ?? throw new IOException($"{Description}: MDL was refused.");
        var ver = await QueryAsync("VER", ct).ConfigureAwait(false);
        var version = ver is [var v, ..] ? v.Replace("Version", "", StringComparison.OrdinalIgnoreCase).Trim() : "?";
        return (mdl[0].Trim(), version);
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        var glg = await QueryAsync("GLG", ct).ConfigureAwait(false) ?? [];
        string[]? sts = null;
        if (_hasSts)
        {
            sts = await QueryAsync("STS", ct).ConfigureAwait(false);
            if (sts is null) _hasSts = false;
        }
        return Parse(glg, sts);
    }

    /// <summary>
    /// GLG: FRQ/TGID, MOD, ATT, CTCSS/DCS, NAME1 (system), NAME2 (group), NAME3 (channel), SQL, MUT, SYS_TAG, CHAN_TAG, P25NAC.
    /// STS: DSP_FORM, then a text and a mode field per display line, then SQL, MUT, BAT, WAT, SIG_LVL, ….
    /// </summary>
    public static ReceiverStatus Parse(string[] glg, string[]? sts)
    {
        string F(int i) => i < glg.Length ? glg[i].Trim() : "";
        var lines = new List<string>();
        int? bars = null;
        if (sts is [var form, ..])
        {
            var count = form.Trim().Length;
            for (var i = 0; i < count && 1 + i * 2 < sts.Length; i++) lines.Add(sts[1 + i * 2]);
            var sig = 1 + count * 2 + 4;
            if (sig < sts.Length && int.TryParse(sts[sig], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) bars = Math.Clamp(s, 0, 5);
        }

        var (frequency, tgid) = FrequencyOrTalkgroup(F(0));
        var receiving = F(7) == "1";
        return new ReceiverStatus
        {
            System = Blank(F(4)),
            Department = Blank(F(5)),
            Channel = Blank(F(6)),
            FrequencyHz = frequency,
            Tgid = tgid,
            Modulation = Blank(F(1)),
            SubAudio = SubAudioOf(F(3), F(11)),
            Receiving = receiving,
            SignalBars = bars ?? (receiving ? 3 : 0),
            Lines = lines,
        };
    }

    /// <summary>GLG's first field is a frequency (8 digits, 100 Hz units: "01544300" = 154.43 MHz) or a talkgroup ID.</summary>
    public static (long? FrequencyHz, string? Tgid) FrequencyOrTalkgroup(string field)
    {
        if (field.Length == 0) return (null, null);
        if (field.Length >= 7 && field.All(char.IsAsciiDigit))
        {
            var hz = long.Parse(field, CultureInfo.InvariantCulture) * 100;
            if (hz is >= 25_000_000 and <= 1_300_000_000) return (hz, null);
        }
        return (null, field);
    }

    private static string? Blank(string s) => s.Length == 0 ? null : s;

    /// <summary>GLG's CTCSS/DCS field is Uniden's tone code (64-113 CTCSS, 128-231 DCS); P25NAC is hex or "NONE".</summary>
    public static SubAudio? SubAudioOf(string toneCode, string nac)
    {
        if (int.TryParse(toneCode, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && SubAudio.FromUnidenCode(code) is { } tone) return tone;
        return nac.Length > 0 && !nac.Equals("NONE", StringComparison.OrdinalIgnoreCase)
               && int.TryParse(nac, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n)
            ? SubAudio.Nac(n) : null;
    }

    /// <summary>
    /// QSH holds on a frequency (BCD996XT, BCD396XT, BCD325P2…). The modulation goes in the third field, as
    /// in those models' QSH,FRQ,RSV,MOD,…; if that's refused the bare form is tried. Models without quick
    /// search (BC125AT) answer ERR, so this returns false. [verify] on hardware.
    /// </summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        var frq = (hz / 100).ToString("D8", CultureInfo.InvariantCulture);
        if (modulation is { Length: > 0 } && await QueryAsync($"QSH,{frq},,{modulation}", ct).ConfigureAwait(false) is not null) return true;
        return await QueryAsync($"QSH,{frq}", ct).ConfigureAwait(false) is not null;
    }

    private async Task<string[]?> LevelQueryAsync(string command, CancellationToken ct)
    {
        if (!_volNeedsProgramMode)
        {
            var direct = await QueryAsync(command, ct).ConfigureAwait(false);
            if (direct is not null) return direct;
            _volNeedsProgramMode = true;
        }
        // Program mode stops scanning for a moment; always leave it again.
        if (await QueryAsync("PRG", ct).ConfigureAwait(false) is null) return null;
        try { return await QueryAsync(command, ct).ConfigureAwait(false); }
        finally { await QueryAsync("EPG", ct).ConfigureAwait(false); }
    }

    private async Task<int?> GetLevelAsync(string cmd, int appMax, CancellationToken ct) =>
        await LevelQueryAsync(cmd, ct).ConfigureAwait(false) is [var v, ..] && int.TryParse(v, out var n)
            ? Levels.ToApp(n, MaxLevel, appMax) : null;

    private async Task<bool> SetLevelAsync(string cmd, int app, int appMax, CancellationToken ct) =>
        await LevelQueryAsync($"{cmd},{Levels.FromApp(app, MaxLevel, appMax)}", ct).ConfigureAwait(false) is not null;

    public Task<int?> GetVolumeAsync(CancellationToken ct) => GetLevelAsync("VOL", Levels.AppMaxVolume, ct);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => SetLevelAsync("VOL", appLevel, Levels.AppMaxVolume, ct);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => GetLevelAsync("SQL", Levels.AppMaxSquelch, ct);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => SetLevelAsync("SQL", appLevel, Levels.AppMaxSquelch, ct);

    /// <summary>The key codes match the SDS ones for the keys these scanners share (H, S, L, F, M, E, ., digits, knob).</summary>
    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct) =>
        await QueryAsync($"KEY,{key},{(mode == "L" ? "L" : "P")}", ct).ConfigureAwait(false) is not null;

    public ValueTask DisposeAsync() => _port.DisposeAsync();
}
