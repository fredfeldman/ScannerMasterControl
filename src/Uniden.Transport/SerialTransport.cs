using System.IO.Ports;

namespace Uniden.Transport;

/// <summary>
/// USB CDC virtual COM port. The scanner must be in "Serial Port" USB mode
/// (not Mass Storage) for remote commands to work.
/// </summary>
public sealed class SerialTransport : ITransport
{
    public const int DefaultBaudRate = 115200;

    private readonly SerialPort _port;

    public SerialTransport(string portName, int baudRate = DefaultBaudRate)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
        {
            // CDC devices commonly ignore baud but some only talk once DTR is asserted.
            DtrEnable = true,
            RtsEnable = true,
            Handshake = Handshake.None,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 2000,
        };
    }

    public string Description => $"{_port.PortName} @ {_port.BaudRate}";

    public Task OpenAsync(CancellationToken ct)
    {
        try
        {
            _port.Open();
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(
                $"{_port.PortName} is in use by another program (ProScan, Sentinel, a terminal?) or access was denied.", ex);
        }
        _port.DiscardInBuffer();
        return Task.CompletedTask;
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _port.BaseStream.WriteAsync(data, ct).ConfigureAwait(false);
        await _port.BaseStream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (!_port.IsOpen) return 0;
        try
        {
            // SerialPort's stream ignores cancellation on Windows; closing the port ends the read.
            using var reg = ct.Register(() => { try { _port.Close(); } catch { /* ignore */ } });
            return await _port.BaseStream.ReadAsync(buffer, ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested || !_port.IsOpen)
        {
            return 0;
        }
    }

    public ValueTask DisposeAsync()
    {
        try { if (_port.IsOpen) _port.Close(); } catch { /* ignore */ }
        _port.Dispose();
        return ValueTask.CompletedTask;
    }
}
