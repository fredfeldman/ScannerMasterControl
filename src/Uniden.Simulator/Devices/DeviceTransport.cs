using System.Text;
using System.Threading.Channels;
using Uniden.Transport;

namespace Uniden.Simulator.Devices;

/// <summary>
/// Base for an in-process simulated scanner that speaks its own wire protocol: bytes written to it are
/// handed to <see cref="OnReceived"/>, and whatever it <see cref="Send"/>s comes back from ReadAsync,
/// as from a serial port.
/// </summary>
public abstract class DeviceTransport : ITransport
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _lock = new();
    private byte[] _current = [];
    private int _offset;
    private bool _open;

    protected DeviceTransport(SimulatedScanner scanner) => Scanner = scanner;

    public SimulatedScanner Scanner { get; }

    public virtual string Description => $"sim://{Scanner.Model}";

    public Task OpenAsync(CancellationToken ct)
    {
        _open = true;
        return Task.CompletedTask;
    }

    public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (!_open) throw new IOException("The simulator connection is closed.");
        lock (_lock) OnReceived(data.Span);
        return Task.CompletedTask;
    }

    /// <summary>Called (one at a time) with each chunk the app writes.</summary>
    protected abstract void OnReceived(ReadOnlySpan<byte> data);

    protected void Send(byte[] data) => _incoming.Writer.TryWrite(data);

    protected void Send(string text) => Send(Encoding.ASCII.GetBytes(text));

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_offset >= _current.Length)
        {
            try { _current = await _incoming.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (ChannelClosedException) { return 0; }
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
        _incoming.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    /// <summary>Signal level that drifts during a call, 0 when idle.</summary>
    protected int SignalPercent(SimActivity a) =>
        a.Receiving ? 55 + (int)((a.CallStart.TotalSeconds * 37) % 40) : 0;

    /// <summary>Converts the shared SDS-scale level to a device's own range.</summary>
    protected static int Scale(int value, int fromMax, int toMax) => (int)Math.Round(Math.Clamp(value, 0, fromMax) * (double)toMax / fromMax);
}

/// <summary>Builds the in-process connection for any simulated model that isn't an SDS.</summary>
public static class SimulatedDevices
{
    /// <summary>The raw (native-protocol) connection for <paramref name="scanner"/>; null for SDS-protocol models.</summary>
    public static ITransport? Create(SimulatedScanner scanner) => scanner.Info.Family switch
    {
        "uniden-legacy" => new UnidenLegacyDevice(scanner),
        "icom-civ" => new IcomDevice(scanner),
        "aor" => new AorDevice(scanner),
        "whistler" => new WhistlerDevice(scanner),
        "kenwood" => new KenwoodDevice(scanner),
        "yaesu" => new YaesuCatDevice(scanner),
        "yaesu-5byte" => new YaesuBinaryDevice(scanner),
        "uniden-hp1" => new HomePatrolDevice(scanner),
        "gre-psr" => new WhistlerDevice(scanner),
        "alinco" => new AlincoDevice(scanner),
        "rigctl" => new RigctlDevice(scanner),
        _ => null,
    };
}
