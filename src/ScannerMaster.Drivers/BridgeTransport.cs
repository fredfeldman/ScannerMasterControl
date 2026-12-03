using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Makes a non-SDS scanner look like an SDS to the rest of the app. Takes the SDS commands the session
/// writes (MDL, VER, GSI, PSI, VOL, SQL, KEY, GLT…), carries them out with an <see cref="IReceiverDriver"/>
/// in that scanner's own protocol, and answers in SDS reply formats. PSI,n turns on timed status pushes,
/// made by polling the driver. Calls into the driver are serialised. If the driver fails, the
/// "connection" closes and the session reconnects as it would after a cable pull.
/// </summary>
public sealed class BridgeTransport : ITransport
{
    private readonly IReceiverDriver _driver;
    private readonly Channel<string> _commands = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StringBuilder _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _push;
    private Task? _worker;
    private byte[] _current = [];
    private int _offset;
    private (string Model, string Version)? _identity;
    private int _closed;

    public BridgeTransport(IReceiverDriver driver) => _driver = driver;

    public string Description => _driver.Description;

    public async Task OpenAsync(CancellationToken ct)
    {
        await _driver.OpenAsync(ct).ConfigureAwait(false);
        _worker = Task.Run(() => WorkAsync(_cts.Token));
    }

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (Volatile.Read(ref _closed) != 0) throw new IOException($"{Description}: the connection is closed.");
        lock (_pending)
        {
            _pending.Append(Encoding.ASCII.GetString(data.Span));
            for (int i; (i = IndexOfLineEnd(_pending)) >= 0;)
            {
                var line = _pending.ToString(0, i).Trim();
                _pending.Remove(0, i + 1);
                if (line.Length > 0) _commands.Writer.TryWrite(line);
            }
        }
        return Task.CompletedTask;
    }

    private static int IndexOfLineEnd(StringBuilder sb)
    {
        for (var i = 0; i < sb.Length; i++) if (sb[i] is '\r' or '\n') return i;
        return -1;
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var line in _commands.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                string reply;
                await _gate.WaitAsync(ct).ConfigureAwait(false);
                try { reply = await HandleAsync(line, ct).ConfigureAwait(false); }
                finally { _gate.Release(); }
                Enqueue(reply);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Close(); }
    }

    private async Task<string> HandleAsync(string line, CancellationToken ct)
    {
        var parts = line.Split(',');
        var name = parts[0].Trim().ToUpperInvariant();
        int? arg = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        switch (name)
        {
            case "MDL":
                return $"MDL,{(await IdentityAsync(ct).ConfigureAwait(false)).Model}\r";
            case "VER":
                return $"VER,Version {(await IdentityAsync(ct).ConfigureAwait(false)).Version}\r";
            case "GSI":
                return Xml("GSI", await StatusAsync(ct).ConfigureAwait(false));
            case "PSI":
                StartPushes(arg ?? 0);
                return "PSI,OK\r";
            case "VOL" when arg is { } vol:
                return await _driver.SetVolumeAsync(vol, ct).ConfigureAwait(false) ? "VOL,OK\r" : "VOL,NG\r";
            case "VOL":
                return await _driver.GetVolumeAsync(ct).ConfigureAwait(false) is { } v ? $"VOL,{v}\r" : "VOL,NG\r";
            case "SQL" when arg is { } sql:
                return await _driver.SetSquelchAsync(sql, ct).ConfigureAwait(false) ? "SQL,OK\r" : "SQL,NG\r";
            case "SQL":
                return await _driver.GetSquelchAsync(ct).ConfigureAwait(false) is { } q ? $"SQL,{q}\r" : "SQL,NG\r";
            case "KEY" when parts.Length > 1:
                var mode = parts.Length > 2 ? parts[2].Trim().ToUpperInvariant() : "P";
                return await _driver.KeyAsync(parts[1].Trim(), mode, ct).ConfigureAwait(false) ? "KEY,OK\r" : "KEY,NG\r";
            case "GLT":
                // No favorites lists to browse on these scanners: an empty, finished list.
                return Xml("GLT", "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r<GLT>\r  <Footer No=\"1\" EOT=\"1\"/>\r</GLT>\r");
            case "QSH" when parts.Length > 1 && Uniden.Protocol.UnidenCommands.ParseQuickSearchFrequency(parts[1]) is { } hz:
                // QSH,FRQ[,RSV,MOD]: the app adds the modulation for bridged scanners.
                var mod = parts.Length > 3 && parts[3].Trim().Length > 0 ? parts[3].Trim().ToUpperInvariant() : null;
                return await _driver.TuneAsync(hz, mod, ct).ConfigureAwait(false) ? "QSH,OK\r" : "QSH,NG\r";
            case "KEY" or "FQK" or "HLD" or "AVD" or "JNT" or "QSH" or "URC" or "STS" or "PWR":
                return $"{name},NG\r";
            default:
                return "ERR\r";
        }
    }

    private async Task<(string Model, string Version)> IdentityAsync(CancellationToken ct) =>
        _identity ??= await _driver.IdentifyAsync(ct).ConfigureAwait(false);

    private async Task<string> StatusAsync(CancellationToken ct)
    {
        var status = await _driver.PollAsync(ct).ConfigureAwait(false);
        return StatusXml.Build(status, (await IdentityAsync(ct).ConfigureAwait(false)).Model);
    }

    private void StartPushes(int intervalMs)
    {
        _push?.Cancel();
        _push = null;
        if (intervalMs <= 0) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _push = cts;
        var interval = TimeSpan.FromMilliseconds(Math.Max(intervalMs, _driver.MinPollInterval.TotalMilliseconds));
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                {
                    string xml;
                    await _gate.WaitAsync(cts.Token).ConfigureAwait(false);
                    try { xml = await StatusAsync(cts.Token).ConfigureAwait(false); }
                    finally { _gate.Release(); }
                    Enqueue(Xml("PSI", xml));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { Close(); }
        });
    }

    private static string Xml(string cmd, string xml) => $"{cmd},<XML>,\r{xml}";

    private void Enqueue(string reply) => _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(reply));

    /// <summary>The scanner stopped answering: end the stream so the session reconnects.</summary>
    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _incoming.Writer.TryComplete();
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_offset >= _current.Length)
        {
            try { _current = await _incoming.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (ChannelClosedException) { return 0; }
            _offset = 0;
        }
        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        _cts.Cancel();
        _commands.Writer.TryComplete();
        if (_worker is not null) { try { await _worker.ConfigureAwait(false); } catch { } }
        // Wait for a poll in progress before closing the port under it.
        if (await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)) _gate.Release();
        await _driver.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
