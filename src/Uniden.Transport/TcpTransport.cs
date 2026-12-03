using System.Net.Sockets;

namespace Uniden.Transport;

/// <summary>A TCP connection, e.g. to hamlib's rigctld or an SDR program's rigctl server.</summary>
public sealed class TcpTransport : ITransport
{
    private readonly string _host;
    private readonly int _port;
    private TcpClient? _client;
    private NetworkStream? _stream;

    public TcpTransport(string host, int port)
    {
        _host = host;
        _port = port;
    }

    public static TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public string Description => $"tcp://{_host}:{_port}";

    /// <summary>"host", "host:port" or "[v6]:port"; the default port when none is given.</summary>
    public static (string Host, int Port) Parse(string text, int defaultPort)
    {
        text = text.Trim();
        if (text.StartsWith('[') && text.IndexOf(']') is var close and > 0)
        {
            var host = text[1..close];
            return text.Length > close + 2 && text[close + 1] == ':' && int.TryParse(text[(close + 2)..], out var p6) ? (host, p6) : (host, defaultPort);
        }
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon && int.TryParse(text[(colon + 1)..], out var p) && p is > 0 and < 65536)
            return (text[..colon], p);
        return (text, defaultPort);
    }

    public async Task OpenAsync(CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ConnectTimeout);
        try
        {
            await client.ConnectAsync(_host, _port, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new IOException($"{Description}: no answer within {ConnectTimeout.TotalSeconds:F0} s. Is the server running, and is the port open in the firewall?");
        }
        catch (SocketException ex)
        {
            client.Dispose();
            throw new IOException($"{Description}: {ex.Message} Is the server (rigctld, gqrx, SDR++) running and listening on that port?", ex);
        }
        _client = client;
        _stream = client.GetStream();
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var stream = _stream ?? throw new InvalidOperationException("Not open.");
        try
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            throw new IOException($"{Description}: the connection was closed.", ex);
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var stream = _stream;
        if (stream is null) return 0;
        try
        {
            return await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
        {
            return 0;
        }
    }

    public ValueTask DisposeAsync()
    {
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _client?.Dispose(); } catch { /* ignore */ }
        _stream = null;
        _client = null;
        return ValueTask.CompletedTask;
    }
}
