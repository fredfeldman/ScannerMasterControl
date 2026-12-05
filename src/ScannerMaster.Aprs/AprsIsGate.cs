using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace ScannerMaster.Aprs;

/// <summary>What the iGate is doing, for the status line.</summary>
public enum IGateState { Off, Connecting, Connected, Waiting }

/// <summary>
/// A receive-only APRS-IS iGate: packets heard on the air are passed to the APRS-IS servers (so they show on
/// aprs.fi and the like), following the APRS-IS iGate rules: no third-party packets, no queries, nothing whose path
/// says TCPIP, TCPXX, NOGATE or RFONLY, no duplicates within 30 seconds, and ",qAR,{callsign}" added to the path.
/// It never transmits on the air. Needs the operator's licensed amateur callsign; the APRS-IS passcode is worked
/// out from it. Optionally beacons the iGate's own position every 30 minutes so it shows on the map.
/// </summary>
public sealed class AprsIsGate : IAsyncDisposable
{
    public const string DefaultServer = "rotate.aprs2.net";
    public const int DefaultPort = 14580;
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BeaconEvery = TimeSpan.FromMinutes(30);
    private static readonly string[] NoGate = ["TCPIP", "TCPXX", "NOGATE", "RFONLY"];

    private readonly string _call;
    private readonly string _server;
    private readonly int _port;
    private readonly string _version;
    private readonly string? _beacon;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, DateTimeOffset> _recent = [];
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private StreamWriter? _out;
    private int _gated;

    /// <param name="callsign">The operator's callsign, with an SSID if wanted (e.g. N0CALL-10).</param>
    /// <param name="beaconLatitude">The iGate's position for its own beacon, or null for no beacon.</param>
    public AprsIsGate(string callsign, string server = DefaultServer, int port = DefaultPort, string version = "1.0",
        double? beaconLatitude = null, double? beaconLongitude = null, Func<DateTimeOffset>? clock = null)
    {
        _call = callsign.Trim().ToUpperInvariant();
        if (!IsCallsign(_call)) throw new ArgumentException("Enter your amateur radio callsign, e.g. N0CALL or N0CALL-10.", nameof(callsign));
        _server = server;
        _port = port;
        _version = version;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        if (beaconLatitude is { } lat && beaconLongitude is { } lon) _beacon = Beacon(_call, lat, lon);
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    public event Action<IGateState, string>? StateChanged;

    public IGateState State { get; private set; } = IGateState.Connecting;

    /// <summary>Packets passed to APRS-IS since this started.</summary>
    public int Gated => Volatile.Read(ref _gated);

    /// <summary>Whether a callsign looks like one: 3–6 letters and digits with a digit, and an optional SSID 0–15.</summary>
    public static bool IsCallsign(string call)
    {
        var parts = call.Split('-');
        if (parts.Length > 2 || parts[0].Length is < 3 or > 6 || !parts[0].All(char.IsAsciiLetterOrDigit) || !parts[0].Any(char.IsAsciiDigit)) return false;
        return parts.Length == 1 || (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ssid) && ssid <= 15);
    }

    /// <summary>The APRS-IS passcode for a callsign (the SSID doesn't matter): a published 15-bit hash.</summary>
    public static int Passcode(string callsign)
    {
        var call = callsign.Split('-')[0].ToUpperInvariant();
        var hash = 0x73E2;
        for (var i = 0; i < call.Length; i += 2)
        {
            hash ^= call[i] << 8;
            if (i + 1 < call.Length) hash ^= call[i + 1];
        }
        return hash & 0x7FFF;
    }

    /// <summary>The line to send to APRS-IS for a frame heard on the air, or null when it mustn't be gated.</summary>
    public static string? FormatForIs(Ax25Frame frame, string igateCall)
    {
        if (!frame.IsAprs || frame.Info.Length == 0) return null;
        var info = frame.InfoText;
        if (info[0] is '}' or '?') return null;   // third-party traffic and queries stay on the air
        if (frame.Digipeaters.Any(d => NoGate.Contains(d.Call, StringComparer.OrdinalIgnoreCase))) return null;
        if (NoGate.Contains(frame.Destination.Call, StringComparer.OrdinalIgnoreCase)) return null;
        var end = info.IndexOfAny(['\r', '\n']);
        if (end == 0) return null;
        if (end > 0) info = info[..end];
        var path = frame.Path;
        return $"{frame.Source}>{frame.Destination}{(path.Length > 0 ? "," + path : "")},qAR,{igateCall}:{info}";
    }

    /// <summary>Passes a frame heard on the air to APRS-IS; returns whether it was sent.</summary>
    public async Task<bool> GateAsync(Ax25Frame frame)
    {
        if (FormatForIs(frame, _call) is not { } line) return false;
        var key = $"{frame.Source}|{frame.InfoText}";
        var now = _clock();
        lock (_recent)
        {
            foreach (var old in _recent.Where(r => now - r.Value > DuplicateWindow).Select(r => r.Key).ToList()) _recent.Remove(old);
            if (_recent.ContainsKey(key)) return false;
            _recent[key] = now;
        }
        if (!await SendAsync(line)) return false;
        Interlocked.Increment(ref _gated);
        return true;
    }

    private static string Beacon(string call, double lat, double lon)
    {
        static string Dm(double v, int degDigits)
        {
            var a = Math.Abs(v);
            var d = (int)a;
            var m = (a - d) * 60;
            if (Math.Round(m, 2) >= 60) { d++; m = 0; }
            return d.ToString(new string('0', degDigits), CultureInfo.InvariantCulture) + m.ToString("00.00", CultureInfo.InvariantCulture);
        }
        var la = Dm(lat, 2) + (lat >= 0 ? 'N' : 'S');
        var lo = Dm(lon, 3) + (lon >= 0 ? 'E' : 'W');
        // "R&" = receive-only iGate symbol; APZSMC = an experimental software ID.
        return $"{call}>APZSMC,TCPIP*:!{la}R{lo}&Receive-only iGate (Scanner Master Control)";
    }

    private async Task<bool> SendAsync(string line)
    {
        await _write.WaitAsync();
        try
        {
            if (_out is null) return false;
            await _out.WriteAsync(line + "\r\n");
            await _out.FlushAsync();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            return false;
        }
        finally
        {
            _write.Release();
        }
    }

    private void Set(IGateState state, string message)
    {
        State = state;
        StateChanged?.Invoke(state, message);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Set(IGateState.Connecting, $"Connecting to {_server}…");
                using var tcp = new TcpClient();
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(20));
                    await tcp.ConnectAsync(_server, _port, connect.Token);
                }
                var stream = tcp.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1);
                var writer = new StreamWriter(stream, Encoding.Latin1) { NewLine = "\r\n" };
                // "filter m/1" keeps the server's own traffic to us down to almost nothing.
                await writer.WriteAsync($"user {_call} pass {Passcode(_call)} vers ScannerMasterControl {_version} filter m/1\r\n");
                await writer.FlushAsync(ct);

                var verified = false;
                var nextBeacon = DateTimeOffset.MinValue;
                var read = reader.ReadLineAsync(ct).AsTask();
                while (!ct.IsCancellationRequested)
                {
                    var tick = Task.Delay(TimeSpan.FromSeconds(30), ct);
                    if (await Task.WhenAny(read, tick) == read)
                    {
                        var line = await read ?? throw new IOException("the server closed the connection");
                        if (line.StartsWith("# logresp", StringComparison.OrdinalIgnoreCase))
                        {
                            verified = line.Contains(" verified", StringComparison.OrdinalIgnoreCase) && !line.Contains("unverified", StringComparison.OrdinalIgnoreCase);
                            if (!verified) throw new IOException("the server didn't accept the callsign and passcode");
                            await _write.WaitAsync(ct);
                            _out = writer;
                            _write.Release();
                            wait = TimeSpan.FromSeconds(5);
                            Set(IGateState.Connected, $"Connected to {_server} as {_call}");
                        }
                        read = reader.ReadLineAsync(ct).AsTask();
                    }
                    if (verified && _beacon is not null && _clock() >= nextBeacon)
                    {
                        nextBeacon = _clock() + BeaconEvery;
                        await SendAsync(_beacon);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await _write.WaitAsync(CancellationToken.None);
                _out = null;
                _write.Release();
                Set(IGateState.Waiting, $"Not connected ({ex.Message}); trying again in {wait.TotalSeconds:0} s");
            }
            finally
            {
                await _write.WaitAsync(CancellationToken.None);
                _out = null;
                _write.Release();
            }
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { break; }
            wait = TimeSpan.FromSeconds(Math.Min(300, wait.TotalSeconds * 2));
        }
        Set(IGateState.Off, "iGate off");
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try { await _loop; } catch { /* stopping */ }
        _cts.Dispose();
    }
}
