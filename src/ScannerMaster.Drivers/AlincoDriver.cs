using System.Globalization;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Alinco receivers on the "AL~" text commands (CR LF; the radio echoes each command on its own line,
/// then answers on the next). AL~WHO names the model. What can be read depends on the model, and none
/// of the published command lists has a signal, busy or squelch read, so calls can't be detected:
/// <list type="bullet">
/// <item>DJ-X100: AL~FREQ (MHz, the first of two values). AL~VOL / AL~SQL (00-32) set volume and
/// squelch on firmware 1.00 only. AL~DJ-X100 starts the session.</item>
/// <item>DX-R8 and others (the DX-SR8 command set): AL~RR_RXF (Hz) and AL~RR_RFM (mode).</item>
/// </list>
/// Sources: hamlib dxsr8.c; bellx2/x100cmd and musen23872/djx100-commandline-tools for the DJ-X100.
/// The DJ-X11's commands aren't published.
/// </summary>
public sealed class AlincoDriver : IReceiverDriver
{
    public const int DefaultBaudRate = 9600;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly PortReader _port;
    private string _model = "Alinco";
    private bool _x100;

    public AlincoDriver(ITransport transport) => _port = new PortReader(transport);

    public string Description => $"{_port.Description} (Alinco)";

    public TimeSpan MinPollInterval => TimeSpan.FromMilliseconds(300);

    public Task OpenAsync(CancellationToken ct) => _port.OpenAsync(ct);

    /// <summary>Sends AL~cmd and returns the answer line after the echo; null for NG or an error.</summary>
    private async Task<string?> QueryAsync(string command, CancellationToken ct)
    {
        var text = "AL~" + command;
        _port.Discard();
        await _port.WriteLineAsync(text, "\r\n", ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + Timeout;
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException($"{_port.Description}: no reply to {text}.");
            var line = await _port.ReadLineAsync(left, ct).ConfigureAwait(false);
            if (line == text) continue;   // the echo
            return line is "NG" or "ERR" or "?" ? null : line;
        }
    }

    public async Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct)
    {
        var who = await QueryAsync("WHO", ct).ConfigureAwait(false)
                  ?? throw new IOException($"{_port.Description}: the radio refused AL~WHO.");
        _model = who.Trim();
        _x100 = _model.Contains("X100", StringComparison.OrdinalIgnoreCase);
        var version = "?";
        if (_x100)
        {
            await QueryAsync("DJ-X100", ct).ConfigureAwait(false);   // start the session
            try { version = (await QueryAsync("VER", ct).ConfigureAwait(false))?.Replace("ver", "", StringComparison.OrdinalIgnoreCase).Trim() ?? "?"; }
            catch (TimeoutException) { }
        }
        return (_model, version);
    }

    public async Task<ReceiverStatus> PollAsync(CancellationToken ct)
    {
        if (_x100) return Parse(await QueryAsync("FREQ", ct).ConfigureAwait(false), null, null);
        var hz = await QueryAsync("RR_RXF", ct).ConfigureAwait(false);
        var mode = hz is null ? null : await QueryAsync("RR_RFM", ct).ConfigureAwait(false);
        return hz is null ? Parse(await QueryAsync("FREQ", ct).ConfigureAwait(false), null, null) : Parse(null, hz, mode);
    }

    /// <param name="freqMhz">DJ-X100 AL~FREQ: "464.884374, 464.884375".</param>
    /// <param name="rxfHz">DX-SR8-style AL~RR_RXF: "14212000".</param>
    /// <param name="rfm">AL~RR_RFM mode code.</param>
    public static ReceiverStatus Parse(string? freqMhz, string? rxfHz, string? rfm)
    {
        long? hz = null;
        if (rxfHz is not null && long.TryParse(rxfHz.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var h)) hz = h;
        else if (freqMhz?.Split(',')[0].Trim() is { } first && decimal.TryParse(first, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz))
            hz = (long)Math.Round(mhz * 1_000_000m);
        var modulation = rfm?.Trim() switch
        {
            "00" => "USB", "01" => "LSB", "02" => "CW", "03" => "CW-L", "04" => "AM", "05" => "FM",
            _ => null,
        };
        return new ReceiverStatus
        {
            Mode = "VFO",
            FrequencyHz = hz,
            Modulation = modulation,
            Receiving = false,
            SignalBars = 0,
            Lines = hz is { } f ? [$"{StatusXml.FormatMhz(f)} MHz {modulation}".Trim()] : [],
        };
    }

    public Task<int?> GetVolumeAsync(CancellationToken ct) => Task.FromResult<int?>(null);
    public Task<int?> GetSquelchAsync(CancellationToken ct) => Task.FromResult<int?>(null);

    public async Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct) =>
        _x100 && await QueryAsync($"VOL{Levels.FromApp(appLevel, 32, Levels.AppMaxVolume):D2}", ct).ConfigureAwait(false) == "OK";

    public async Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct) =>
        _x100 && await QueryAsync($"SQL{Levels.FromApp(appLevel, 32, Levels.AppMaxSquelch):D2}", ct).ConfigureAwait(false) == "OK";

    public Task<bool> KeyAsync(string key, string mode, CancellationToken ct) => Task.FromResult(false);

    public ValueTask DisposeAsync() => _port.DisposeAsync();
}
