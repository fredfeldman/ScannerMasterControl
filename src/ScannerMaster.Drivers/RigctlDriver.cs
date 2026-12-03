using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// The rigctl network protocol (one command per line, values one per line, "RPRT n" for set results and
/// errors), as served by three kinds of server, told apart on connect:
/// <list type="bullet">
/// <item>hamlib rigctld (port 4532), and through it any radio hamlib supports: f, m, l STRENGTH (dB
/// relative to S9), \get_dcd (squelch open), l AF / l SQL (0.0-1.0). If rigctld runs with --vfo
/// (\chk_vfo answers 1), every command carries "currVFO".</item>
/// <item>gqrx (port 7356; "_" answers "Gqrx …"): f, m, l STRENGTH and l SQL in dBFS, l AF in dB. No DCD,
/// so the squelch counts as open while the signal is above the squelch level.</item>
/// <item>SDR++ rigctl server (port 4532; \chk_vfo answers "CHKVFO 0"): f and m only, so calls can't be
/// detected.</item>
/// </list>
/// Sources: hamlib rigctld man page and rigctl_parse.c, gqrx remote_control.cpp, SDR++ rigctl_server.
/// </summary>
public sealed class RigctlDriver : IReceiverDriver
{
    public const int DefaultPort = 4532;

    public enum Server { Hamlib, Gqrx, SdrPlusPlus }

    /// <summary>rigctld without DCD: squelch counts as open above this (dB relative to S9; about S2).</summary>
    public const int OpenAboveS9 = -42;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly PortReader _port;
    private Server _server;
    private string _vfo = "";
    private bool _noDcd, _noStrength;

    public RigctlDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (rigctl)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Server Detected => _server;

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    /// <summary>Sends one command and reads <paramref name="lines"/> value lines; null when the server answers RPRT (an error, or a set result).</summary>
    private async Task<string[]?> QueryAsync(string command, int lines, CancellationToken ct)
    {
        _port.Discard();
        await _port.WriteLineAsync(command, "\n", ct).ConfigureAwait(false);
        var first = await _port.ReadLineAsync(Timeout, ct).ConfigureAwait(false);
        if (first.StartsWith("RPRT", StringComparison.Ordinal)) return null;
        var result = new string[lines];
        result[0] = first;
        for (var i = 1; i < lines; i++) result[i] = await _port.ReadLineAsync(Timeout, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>A set command: true for "RPRT 0".</summary>
    private async Task<bool> SetAsync(string command, CancellationToken ct)
    {
        _port.Discard();
        await _port.WriteLineAsync(command, "\n", ct).ConfigureAwait(false);
        return (await _port.ReadLineAsync(Timeout, ct).ConfigureAwait(false)).Trim() == "RPRT 0";
    }

    private string WithVfo(string command)
    {
        if (_vfo.Length == 0) return command;
        var space = command.IndexOf(' ');
        return space < 0 ? $"{command} {_vfo}" : $"{command[..space]} {_vfo}{command[space..]}";
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var chk = (await QueryAsync(@"\chk_vfo", 1, ct).ConfigureAwait(false))?[0].Trim();
        if (chk is not null && chk.StartsWith("CHKVFO", StringComparison.Ordinal))
        {
            // SDR++ answers the old "CHKVFO n" form, as do older rigctld versions; only rigctld has levels.
            chk = chk[6..].Trim();
            if (await QueryAsync(chk == "1" ? "l currVFO STRENGTH" : "l STRENGTH", 1, ct).ConfigureAwait(false) is null)
            {
                _server = Server.SdrPlusPlus;
                return ("SDR++", "rigctl");
            }
        }
        string? info;
        try { info = (await QueryAsync("_", 1, ct).ConfigureAwait(false))?[0].Trim(); }
        catch (TimeoutException) { info = null; }   // rigctld's info line can be empty
        if (info is not null && info.StartsWith("Gqrx", StringComparison.OrdinalIgnoreCase))
        {
            _server = Server.Gqrx;
            var parts = info.Split(' ', 2);
            return ("Gqrx", parts.Length > 1 ? parts[1] : "rigctl");
        }
        _server = Server.Hamlib;
        if (chk == "1") _vfo = "currVFO";
        // Make sure a radio is there: rigctld answers f only when it can talk to the radio.
        if (await QueryAsync(WithVfo("f"), 1, ct).ConfigureAwait(false) is null)
            throw new IOException($"{_port.Description}: rigctld is running but can't read the radio's frequency.");
        return ("rigctld", string.IsNullOrWhiteSpace(info) ? "hamlib" : info);
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        var f = (await QueryAsync(WithVfo("f"), 1, ct).ConfigureAwait(false))?[0];
        var m = (await QueryAsync(WithVfo("m"), 2, ct).ConfigureAwait(false))?[0];
        string? strength = null, sql = null, dcd = null;
        if (_server != Server.SdrPlusPlus && !_noStrength)
        {
            strength = (await QueryAsync(WithVfo("l STRENGTH"), 1, ct).ConfigureAwait(false))?[0];
            _noStrength = strength is null;
        }
        if (_server == Server.Gqrx) sql = (await QueryAsync("l SQL", 1, ct).ConfigureAwait(false))?[0];
        if (_server == Server.Hamlib && !_noDcd)
        {
            dcd = (await QueryAsync(WithVfo(@"\get_dcd"), 1, ct).ConfigureAwait(false))?[0];
            _noDcd = dcd is null;
        }
        return Parse(_server, f, m, strength, sql, dcd);
    }

    private static double? Number(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    public static ReceiverStatus Parse(Server server, string? f, string? m, string? strength, string? sql, string? dcd)
    {
        var hz = Number(f) is { } fv ? (long)Math.Round(fv) : (long?)null;
        var mode = string.IsNullOrWhiteSpace(m) ? null : m.Trim();
        var level = Number(strength);
        bool open;
        int? bars = null, dbm = null;
        if (server == Server.Gqrx)
        {
            // dBFS: -100 or below is nothing, -20 is a very strong signal.
            open = level is { } s && Number(sql) is { } q && s > q && s > -199;
            if (level is { } d) bars = Math.Clamp((int)Math.Round((d + 100) / 16), 0, 5);
        }
        else
        {
            open = dcd is not null ? dcd.Trim() == "1" : level is { } s && s > OpenAboveS9;
            if (level is { } d)
            {
                bars = Math.Clamp((int)Math.Round((d + 54) / 18), 0, 5);   // S0 (-54) … S9+36
                dbm = (int)Math.Round(d) - 73;
            }
        }
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = mode,
            Receiving = open,
            SignalBars = open ? bars ?? 3 : 0,
            RssiDbm = open ? dbm : null,
            Lines = hz is { } h ? [$"{StatusXml.FormatMhz(h)} MHz {mode}".Trim()] : [],
        };
    }

    // gqrx's AF gain is in dB (-80 to +50; 0 is unity); the app's 0-29 maps to -40…+10 dB.
    private const double GqrxAfMin = -40, GqrxAfMax = 10;
    // gqrx's squelch is a dBFS threshold (-150 = always open); the app's 0-19 maps to -150…-30 dBFS.
    private const double GqrxSqlMin = -150, GqrxSqlMax = -30;

    private static int ToApp(double value, double min, double max, int appMax) =>
        (int)Math.Round(Math.Clamp((value - min) / (max - min), 0, 1) * appMax);

    private static string FromApp(int app, double min, double max, int appMax) =>
        (min + Math.Clamp(app, 0, appMax) * (max - min) / appMax).ToString("0.###", CultureInfo.InvariantCulture);

    private async Task<int?> GetLevelAsync(string name, double gqrxMin, double gqrxMax, int appMax, CancellationToken ct)
    {
        if (_server == Server.SdrPlusPlus) return null;
        var v = Number((await QueryAsync(WithVfo($"l {name}"), 1, ct).ConfigureAwait(false))?[0]);
        if (v is null) return null;
        return _server == Server.Gqrx ? ToApp(v.Value, gqrxMin, gqrxMax, appMax) : ToApp(v.Value, 0, 1, appMax);
    }

    private async Task<bool> SetLevelAsync(string name, int app, double gqrxMin, double gqrxMax, int appMax, CancellationToken ct)
    {
        if (_server == Server.SdrPlusPlus) return false;
        var value = _server == Server.Gqrx ? FromApp(app, gqrxMin, gqrxMax, appMax) : FromApp(app, 0, 1, appMax);
        return await SetAsync(WithVfo($"L {name} {value}"), ct).ConfigureAwait(false);
    }

    public Task<int?> GetVolumeAsync(CancellationToken ct) => GetLevelAsync("AF", GqrxAfMin, GqrxAfMax, Levels.AppMaxVolume, ct);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => SetLevelAsync("AF", appLevel, GqrxAfMin, GqrxAfMax, Levels.AppMaxVolume, ct);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => GetLevelAsync("SQL", GqrxSqlMin, GqrxSqlMax, Levels.AppMaxSquelch, ct);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => SetLevelAsync("SQL", appLevel, GqrxSqlMin, GqrxSqlMax, Levels.AppMaxSquelch, ct);

    public Task<bool> KeyAsync(string key, string mode, CancellationToken ct) => Task.FromResult(false);

    /// <summary>F sets the frequency and M the mode (FM for NFM; passband 0 keeps the default).</summary>
    public async Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct)
    {
        if (!await SetAsync(WithVfo($"F {hz}"), ct).ConfigureAwait(false)) return false;
        var mode = modulation?.ToUpperInvariant() switch { "AM" => "AM", "FM" or "NFM" => "FM", "WFM" => "WFM", _ => null };
        if (mode is not null) await SetAsync(WithVfo($"M {mode} 0"), ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await _port.WriteLineAsync("q", "\n", cts.Token).ConfigureAwait(false);
        }
        catch { /* already gone */ }
        await _port.DisposeAsync().ConfigureAwait(false);
    }
}
