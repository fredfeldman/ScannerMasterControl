using System.Net;
using System.Net.Sockets;

namespace Uniden.Transport;

/// <summary>
/// SDS200 network remote-command channel. Each command is sent as one datagram;
/// replies (especially large XML) may span several datagrams, so framing is by content.
/// </summary>
public sealed class UdpTransport : ITransport
{
    /// <summary>Community-reported SDS200 remote command port. [verify on hardware]</summary>
    public const int DefaultPort = 50536;

    private readonly string _host;
    private readonly int _port;
    private UdpClient? _udp;

    public UdpTransport(string host, int port = DefaultPort)
    {
        _host = host;
        _port = port;
    }

    public string Description => $"udp://{_host}:{_port}";

    public async Task OpenAsync(CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(_host, ct).ConfigureAwait(false);
        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                      ?? addresses.First();
        _udp = new UdpClient(address.AddressFamily);
        _udp.Client.ReceiveBufferSize = 1 << 20;
        _udp.Connect(new IPEndPoint(address, _port));
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var udp = _udp ?? throw new InvalidOperationException("Not open.");
        await udp.SendAsync(data, ct).ConfigureAwait(false);
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var udp = _udp;
        if (udp is null) return 0;
        while (true)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var n = Math.Min(result.Buffer.Length, buffer.Length);
                result.Buffer.AsSpan(0, n).CopyTo(buffer.Span);
                return n;
            }
            catch (OperationCanceledException) { return 0; }
            catch (ObjectDisposedException) { return 0; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // ICMP port unreachable from a previous send: nobody listening yet. Keep waiting.
                continue;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _udp?.Dispose();
        _udp = null;
        return ValueTask.CompletedTask;
    }
}
