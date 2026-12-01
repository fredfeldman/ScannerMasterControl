using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Uniden.Transport;

namespace Uniden.Tests;

/// <summary>
/// In-memory scanner for session tests. Replies with real captured XML. Can be unplugged
/// (transport closes, opens fail until plugged back in) or frozen (stays open but stops
/// answering, like a dropped network path).
/// </summary>
internal sealed class FakeScanner
{
    private readonly object _lock = new();
    private FakeTransport? _attached;
    private CancellationTokenSource? _pushCts;

    public ConcurrentQueue<string> Received { get; } = new();
    public bool Plugged { get; private set; } = true;
    public bool Frozen { get; set; }
    public int Opens;
    public int Volume = 5;

    /// <summary>GLT pages delivered before the next GLT reply, simulating an earlier list still streaming.</summary>
    public List<string> StaleGltPages { get; } = [];

    public ITransport CreateTransport() => new FakeTransport(this);

    public int CountReceived(string command) => Received.Count(c => c == command);

    public void Unplug()
    {
        lock (_lock)
        {
            Plugged = false;
            StopPush();
            _attached?.Close();
            _attached = null;
        }
    }

    public void Plug()
    {
        lock (_lock) Plugged = true;
    }

    internal void Attach(FakeTransport t)
    {
        lock (_lock)
        {
            if (!Plugged) throw new IOException("Device not present (unplugged).");
            Interlocked.Increment(ref Opens);
            StopPush(); // re-enumeration resets the push stream
            _attached = t;
        }
    }

    internal void Detach(FakeTransport t)
    {
        lock (_lock)
        {
            if (_attached != t) return;
            StopPush();
            _attached = null;
        }
    }

    internal void Handle(FakeTransport from, string text)
    {
        foreach (var cmd in text.Split('\r', StringSplitOptions.RemoveEmptyEntries))
        {
            Received.Enqueue(cmd);
            if (Frozen) continue;
            var parts = cmd.Split(',');
            switch (parts[0])
            {
                case "MDL": from.Deliver("MDL,SDS200\r"); break;
                case "VER": from.Deliver("VER,Version 1.23.01\r"); break;
                case "VOL":
                    if (parts.Length > 1) { Volume = int.Parse(parts[1]); from.Deliver("VOL,OK\r"); }
                    else from.Deliver($"VOL,{Volume}\r");
                    break;
                case "GSI": from.Deliver("GSI,<XML>,\r" + TestData.GsiIdleTrunk.Replace("\n", "\r") + "\r"); break;
                case "GLT":
                    // Leftovers from an "earlier" request arrive first, as seen on real hardware.
                    foreach (var stale in StaleGltPages) from.Deliver("GLT,<XML>,\r" + stale.Replace("\n", "\r") + "\r");
                    StaleGltPages.Clear();
                    var pages = parts.Length > 1 && parts[1] == "DEPT" ? TestData.GltPages("glt-dept-93") : [TestData.GltFavorites];
                    foreach (var page in pages) from.Deliver("GLT,<XML>,\r" + page.Replace("\n", "\r") + "\r");
                    break;
                case "FQK": from.Deliver("FQK," + string.Join(',', Enumerable.Range(0, 100).Select(i => i switch { 3 => "1", 7 => "2", _ => "0" })) + "\r"); break;
                case "KEY": from.Deliver("KEY,NG\r"); break;
                case "PSI":
                    var ms = int.Parse(parts[1]);
                    lock (_lock)
                    {
                        StopPush();
                        from.Deliver("PSI,OK\r");
                        if (ms > 0) StartPush(from, ms);
                    }
                    break;
                default: from.Deliver("ERR\r"); break;
            }
        }
    }

    private void StartPush(FakeTransport to, int ms)
    {
        _pushCts = new CancellationTokenSource();
        var token = _pushCts.Token;
        var payload = "PSI,<XML>,\r" + TestData.PsiP25Call.Replace("\n", "\r") + "\r";
        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(ms, token);
                    if (!Frozen) to.Deliver(payload);
                }
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    private void StopPush()
    {
        _pushCts?.Cancel();
        _pushCts = null;
    }
}

internal sealed class FakeTransport(FakeScanner device) : ITransport
{
    private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
    private byte[]? _leftover;
    private int _leftoverPos;

    public string Description => "fake://sds200";

    public Task OpenAsync(CancellationToken ct)
    {
        device.Attach(this);
        return Task.CompletedTask;
    }

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_rx.Reader.Completion.IsCompleted) throw new IOException("Port closed.");
        device.Handle(this, Encoding.UTF8.GetString(data.Span));
        return Task.CompletedTask;
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_leftover is null)
        {
            try
            {
                if (!await _rx.Reader.WaitToReadAsync(ct) || !_rx.Reader.TryRead(out _leftover)) return 0;
            }
            catch (OperationCanceledException) { return 0; }
            _leftoverPos = 0;
        }
        var n = Math.Min(buffer.Length, _leftover.Length - _leftoverPos);
        _leftover.AsSpan(_leftoverPos, n).CopyTo(buffer.Span);
        _leftoverPos += n;
        if (_leftoverPos >= _leftover.Length) _leftover = null;
        return n;
    }

    internal void Deliver(string text) => _rx.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

    internal void Close() => _rx.Writer.TryComplete();

    public ValueTask DisposeAsync()
    {
        Close();
        device.Detach(this);
        return ValueTask.CompletedTask;
    }
}
