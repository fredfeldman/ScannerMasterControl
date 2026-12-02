using System.Text;
using System.Threading.Channels;
using Uniden.Transport;

namespace Uniden.Simulator;

/// <summary>
/// An in-process "connection" to a <see cref="SimulatedScanner"/>: what the app writes is answered as if a
/// scanner were on the other end, including the timed status pushes that PSI turns on.
/// </summary>
public sealed class SimulatorTransport : ITransport
{
    private readonly SimulatedScanner _scanner;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly StringBuilder _pending = new();
    private readonly object _lock = new();
    private byte[] _current = [];
    private int _offset;
    private CancellationTokenSource? _push;
    private bool _open;

    public SimulatorTransport(SimulatedScanner scanner) => _scanner = scanner;

    public string Description => $"sim://{_scanner.Model}";

    public Task OpenAsync(CancellationToken ct)
    {
        _open = true;
        return Task.CompletedTask;
    }

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (!_open) throw new IOException("The simulator connection is closed.");
        lock (_lock)
        {
            _pending.Append(Encoding.ASCII.GetString(data.Span));
            int cr;
            while ((cr = IndexOfLineEnd(_pending)) >= 0)
            {
                var line = _pending.ToString(0, cr).Trim();
                _pending.Remove(0, cr + 1);
                if (line.Length == 0) continue;
                foreach (var reply in _scanner.Handle(line)) Enqueue(reply);
                if (line.StartsWith("PSI", StringComparison.OrdinalIgnoreCase)) StartPushes(line);
            }
        }
        return Task.CompletedTask;
    }

    private static int IndexOfLineEnd(StringBuilder sb)
    {
        for (var i = 0; i < sb.Length; i++) if (sb[i] is '\r' or '\n') return i;
        return -1;
    }

    private void StartPushes(string psiLine)
    {
        _push?.Cancel();
        _push = null;
        var parts = psiLine.Split(',');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var ms) || ms <= 0) return;
        var cts = new CancellationTokenSource();
        _push = cts;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(50, ms)));
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token)) Enqueue(_scanner.Push());
            }
            catch (OperationCanceledException) { }
        });
    }

    private void Enqueue(string reply) => _incoming.Writer.TryWrite(Encoding.UTF8.GetBytes(reply));

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_offset >= _current.Length)
        {
            try
            {
                _current = await _incoming.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return 0;
            }
            _offset = 0;
        }
        var n = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, n).CopyTo(buffer);
        _offset += n;
        return n;
    }

    public ValueTask DisposeAsync()
    {
        _open = false;
        _push?.Cancel();
        _incoming.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
