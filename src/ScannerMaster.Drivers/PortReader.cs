using System.Text;
using System.Threading.Channels;
using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>
/// Request/response helper over a raw byte connection. One background loop keeps reading the port
/// (serial reads on Windows can't be cancelled once started), and drivers take whole lines (text
/// protocols) or whole frames (binary protocols) from what it has received, with a timeout.
/// </summary>
public sealed class PortReader : IAsyncDisposable
{
    private readonly ITransport _transport;
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly List<byte> _buffer = [];
    private readonly CancellationTokenSource _cts = new();
    private Task? _pump;

    public PortReader(ITransport transport) => _transport = transport;

    public string Description => _transport.Description;

    public async Task OpenAsync(CancellationToken ct)
    {
        await _transport.OpenAsync(ct).ConfigureAwait(false);
        _pump = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        var chunk = new byte[4096];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var n = await _transport.ReadAsync(chunk, _cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                _chunks.Writer.TryWrite(chunk.AsSpan(0, n).ToArray());
            }
            _chunks.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            _chunks.Writer.TryComplete(ex is OperationCanceledException ? null : ex);
        }
    }

    public Task WriteAsync(byte[] data, CancellationToken ct) => _transport.WriteAsync(data, ct);

    public Task WriteLineAsync(string line, string terminator, CancellationToken ct) =>
        _transport.WriteAsync(Encoding.ASCII.GetBytes(line + terminator), ct);

    /// <summary>Drops anything already received (stale replies, echoes).</summary>
    public void Discard()
    {
        _buffer.Clear();
        while (_chunks.Reader.TryRead(out _)) { }
    }

    /// <summary>Reads up to the next CR or LF (trimmed); empty lines are skipped unless <paramref name="keepEmpty"/>. Throws <see cref="TimeoutException"/>.</summary>
    public async Task<string> ReadLineAsync(TimeSpan timeout, CancellationToken ct, bool keepEmpty = false)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var end = _buffer.FindIndex(b => b is (byte)'\r' or (byte)'\n');
            if (end >= 0)
            {
                var raw = Encoding.ASCII.GetString(_buffer.GetRange(0, end).ToArray());
                var wasCr = _buffer[end] == (byte)'\r';
                _buffer.RemoveRange(0, end + 1);
                // A CR LF pair ends one line, not two.
                if (wasCr && _buffer.Count > 0 && _buffer[0] == (byte)'\n') _buffer.RemoveAt(0);
                var line = raw.Trim();
                if (line.Length > 0 || (keepEmpty && raw.Length > 0)) return line;
                continue;
            }
            await FillAsync(deadline, timeout, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Reads exactly <paramref name="count"/> bytes.</summary>
    public async Task<byte[]> ReadExactAsync(int count, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_buffer.Count < count) await FillAsync(deadline, timeout, ct).ConfigureAwait(false);
        var bytes = _buffer.GetRange(0, count).ToArray();
        _buffer.RemoveRange(0, count);
        return bytes;
    }

    /// <summary>Reads bytes up to and including <paramref name="end"/>.</summary>
    public async Task<byte[]> ReadFrameAsync(byte end, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var i = _buffer.IndexOf(end);
            if (i >= 0)
            {
                var frame = _buffer.GetRange(0, i + 1).ToArray();
                _buffer.RemoveRange(0, i + 1);
                return frame;
            }
            await FillAsync(deadline, timeout, ct).ConfigureAwait(false);
        }
    }

    private async Task FillAsync(DateTime deadline, TimeSpan timeout, CancellationToken ct)
    {
        var left = deadline - DateTime.UtcNow;
        if (left <= TimeSpan.Zero) throw new TimeoutException($"{Description}: no reply within {timeout.TotalMilliseconds:0} ms.");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(left);
        byte[] chunk;
        try
        {
            chunk = await _chunks.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{Description}: no reply within {timeout.TotalMilliseconds:0} ms.");
        }
        catch (ChannelClosedException ex)
        {
            throw new IOException($"{Description}: the connection closed.", ex.InnerException);
        }
        _buffer.AddRange(chunk);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _transport.DisposeAsync().ConfigureAwait(false);
        if (_pump is not null) { try { await _pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { } }
        _cts.Dispose();
    }
}
