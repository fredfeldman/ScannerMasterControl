using Uniden.Protocol;
using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// The original Uniden HomePatrol-1, whose remote commands (spec 2.05; firmware 2.02 or later with the
/// Extreme upgrade) are tab-separated: <c>RMT⇥STATUS⇥sum⏎</c>, where sum is the decimal sum of every
/// character up to and including the last tab. Replies are split on tabs; ERR means an unknown command,
/// NG one that isn't available now.
/// <list type="bullet">
/// <item>RMT STATUS: [2] frequency or TGID, [3] modulation, [5] tone, [6] NAC, [7] service, [8] system,
/// [9] department, [10] channel, [11] squelch, [12] mute, [13] signal, [14] favorites list, [15] unit ID.</item>
/// <item>RMT VOL / RMT SQL 0-15; RMT MODEL; RMT VERSION.</item>
/// <item>Keys: H → CHOLD, &gt; / &lt; → CNEXT / CPREV, L → CAVOID, S → JPM SCN_MODE (back to scan).</item>
/// </list>
/// Source: HPe-rc (cuppa-joe/HPe-rc), which implements the published specification.
/// </summary>
public sealed class HomePatrolDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 115200;
    private const int MaxLevel = 15;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly PortReader _port;

    public HomePatrolDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (HomePatrol-1)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(200);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    /// <summary>"RMT⇥MODEL⇥" + the decimal sum of those characters.</summary>
    public static string Command(params string[] fields)
    {
        var body = string.Concat(fields.Select(f => f + "\t"));
        return body + body.Sum(c => (int)c).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Sends RMT &lt;args&gt;; returns the reply fields, or null for ERR/NG.</summary>
    private async Task<string[]?> QueryAsync(CancellationToken ct, params string[] args)
    {
        _port.Discard();
        await _port.WriteLineAsync(Command(["RMT", .. args]), "\r", ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException($"{_port.Description}: no reply to RMT {args[0]}.");
            var fields = (await _port.ReadLineAsync(left, ct).ConfigureAwait(false)).Split('\t');
            if (fields.Any(f => f is "ERR" or "NG")) return null;
            if (fields.Length >= 2 && fields[0] == "RMT" && fields[1] == args[0]) return fields;
        }
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var model = await QueryAsync(ct, "MODEL").ConfigureAwait(false)
                    ?? throw new IOException($"{_port.Description}: the scanner refused RMT MODEL. It needs firmware 2.02 or later with the Extreme upgrade.");
        string version;
        try { version = (await QueryAsync(ct, "VERSION").ConfigureAwait(false)) is { Length: > 2 } v ? v[2] : "?"; }
        catch (TimeoutException) { version = "?"; }
        return (model.Length > 2 && model[2].Length > 0 ? model[2] : "HomePatrol-1", version);
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct) =>
        Parse(await QueryAsync(ct, "STATUS").ConfigureAwait(false)
              ?? throw new IOException($"{_port.Description}: the scanner refused RMT STATUS."));

    public static ReceiverStatus Parse(string[] f)
    {
        string? F(int i) => i < f.Length && f[i].Trim().Length > 0 ? f[i].Trim() : null;
        var (hz, tgid) = FrequencyOrTalkgroup(F(2));
        var open = F(11) == "1";
        int? signal = int.TryParse(F(13), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 0, 5) : null;
        var unit = F(15);
        return new ReceiverStatus
        {
            Mode = "Scan",
            System = F(8),
            Department = F(9),
            Channel = F(10),
            FrequencyHz = hz,
            Tgid = tgid,
            UnitId = unit is null or "0" ? null : unit,
            Modulation = F(3),
            Service = F(7),
            Receiving = open,
            SignalBars = open ? signal ?? 3 : 0,
            // Tone and NAC formats in RMT STATUS are [verify]: "156.7"/"C156.7"/"D023" and "293" are expected.
            SubAudio = SubAudio.Parse(F(5)) ?? (F(6) is { } nac && nac.ToUpperInvariant() is not ("NONE" or "0" or "-")
                ? SubAudio.Parse("NAC " + nac) : null),
            Lines = new[] { F(8), F(9), F(10), F(2) }.Where(l => l is not null).Select(l => l!).ToArray(),
        };
    }

    /// <summary>"154.4300" (MHz), "01544300" (100 Hz units, as other Uniden models report), or a talkgroup ("TGID:1234", "1234").</summary>
    public static (long? Hz, string? Tgid) FrequencyOrTalkgroup(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        text = text.Trim();
        if (text.StartsWith("TGID:", StringComparison.OrdinalIgnoreCase)) return (null, text[5..].Trim());
        if (text.Contains('.') && decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz))
            return ((long)Math.Round(mhz * 1_000_000m), null);
        return UnidenLegacyDriver.FrequencyOrTalkgroup(text);
    }

    private async Task<int?> GetLevelAsync(string name, int appMax, CancellationToken ct) =>
        await QueryAsync(ct, name).ConfigureAwait(false) is { Length: > 2 } r && int.TryParse(r[2], NumberStyles.None, CultureInfo.InvariantCulture, out var v)
            ? Levels.ToApp(v, MaxLevel, appMax) : null;

    private async Task<bool> SetLevelAsync(string name, int app, int appMax, CancellationToken ct) =>
        await QueryAsync(ct, name, Levels.FromApp(app, MaxLevel, appMax).ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false) is not null;

    public Task<int?> GetVolumeAsync(CancellationToken ct) => GetLevelAsync("VOL", Levels.AppMaxVolume, ct);
    public Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) => SetLevelAsync("VOL", appLevel, Levels.AppMaxVolume, ct);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => GetLevelAsync("SQL", Levels.AppMaxSquelch, ct);
    public Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) => SetLevelAsync("SQL", appLevel, Levels.AppMaxSquelch, ct);

    public async Task<bool> KeyAsync(string key, string mode, CancellationToken ct)
    {
        string[]? args = key switch
        {
            "H" => ["CHOLD"], ">" => ["CNEXT"], "<" => ["CPREV"], "L" => ["CAVOID"], "S" => ["JPM", "SCN_MODE"],
            _ => null,
        };
        return args is not null && await QueryAsync(ct, args).ConfigureAwait(false) is not null;
    }

    public ValueTask DisposeAsync() => _port.DisposeAsync();
}
