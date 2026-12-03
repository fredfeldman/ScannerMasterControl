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

    /// <param name="twoStopBits">8N2, as some older radios' CAT ports want; extra stop bits are harmless to 8N1 devices.</param>
    /// <param name="dtr">Assert DTR. Transceivers can be set to key the transmitter on DTR, so their drivers leave it off.</param>
    public SerialTransport(string portName, int baudRate = DefaultBaudRate, bool twoStopBits = false, bool dtr = true)
    {
        _port = new SerialPort(portName, baudRate, Parity.None, 8, twoStopBits ? StopBits.Two : StopBits.One)
        {
            // CDC devices commonly ignore baud but some only talk once DTR is asserted.
            DtrEnable = dtr,
            RtsEnable = true,
            Handshake = Handshake.None,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 2000,
        };
    }

    public string Description => $"{_port.PortName} @ {_port.BaudRate}";

    /// <summary>How long Open may block. A wedged USB serial driver can block it indefinitely.</summary>
    public static TimeSpan OpenTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public async Task OpenAsync(CancellationToken ct)
    {
        // SerialPort.Open has no timeout, and against a stuck device it never returns. Open on a
        // worker thread and give up after OpenTimeout; if that open finishes later, close it so
        // the port isn't left locked by an abandoned attempt.
        var open = Task.Run(() =>
        {
            _port.Open();
            _port.DiscardInBuffer();
        }, CancellationToken.None);
        _open = open;

        var finished = await Task.WhenAny(open, Task.Delay(OpenTimeout, ct)).ConfigureAwait(false);
        if (finished != open)
        {
            _abandoned = true;
            // Close/Dispose block while Open is stuck in the driver, so clean up only once it returns.
            _ = open.ContinueWith(_ => CloseQuietly(), TaskScheduler.Default);
            ct.ThrowIfCancellationRequested();
            throw new IOException(
                $"{_port.PortName} did not open within {OpenTimeout.TotalSeconds:F0} s. The scanner's USB connection may be stuck: " +
                "unplug and reconnect the USB cable, or restart the scanner.");
        }

        try
        {
            await open.ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(
                $"{_port.PortName} is in use by another program (ProScan, Sentinel, a terminal?) or access was denied.", ex);
        }
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        // BaseStream.WriteAsync ignores WriteTimeout, and a scanner whose USB side has stopped
        // accepting data blocks it forever. The synchronous Write honours WriteTimeout (2 s).
        var bytes = data.ToArray();
        try
        {
            await Task.Run(() => _port.Write(bytes, 0, bytes.Length), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is IOException && !ct.IsCancellationRequested))
        {
            // Windows reports a stuck USB serial write as "The semaphore timeout period has expired".
            throw new IOException(
                $"{_port.PortName}: the scanner is not accepting data. Unplug and reconnect the USB cable, or restart the scanner.", ex);
        }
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

    private Task? _open;
    private bool _abandoned;

    public ValueTask DisposeAsync()
    {
        // If an open attempt is still stuck in the driver, touching the port would block us too;
        // its continuation closes and disposes the port when (if) the driver lets go.
        if (_abandoned || _open is { IsCompleted: false }) return ValueTask.CompletedTask;
        CloseQuietly();
        return ValueTask.CompletedTask;
    }

    private void CloseQuietly()
    {
        try { if (_port.IsOpen) _port.Close(); } catch { /* ignore */ }
        try { _port.Dispose(); } catch { /* ignore */ }
    }
}
