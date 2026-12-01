using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Uniden.Transport;

public sealed record DiscoveredScanner(IPAddress Address, string ModelReply)
{
    public string Model => ModelReply.StartsWith("MDL,", StringComparison.Ordinal) ? ModelReply[4..].Trim() : ModelReply;
}

/// <summary>
/// Finds SDS200s on the local IPv4 subnets by sending "MDL" to every host on the UDP command port
/// and collecting "MDL,..." replies. (SDS200 MAC addresses start 00-E0-11, Uniden's OUI.) Only subnets of /22 or smaller are swept (at most 1022 hosts each).
/// </summary>
public static class NetworkDiscovery
{
    public static async Task<IReadOnlyList<DiscoveredScanner>> FindAsync(
        TimeSpan listenFor, int port = UdpTransport.DefaultPort, CancellationToken ct = default)
    {
        var found = new Dictionary<IPAddress, DiscoveredScanner>();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
        udp.EnableBroadcast = true;
        var probe = Encoding.ASCII.GetBytes("MDL\r");

        using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listener = Task.Run(async () =>
        {
            while (!listenCts.IsCancellationRequested)
            {
                try
                {
                    var r = await udp.ReceiveAsync(listenCts.Token);
                    var text = Encoding.ASCII.GetString(r.Buffer).Trim('\r', '\n', '\0', ' ');
                    if (text.StartsWith("MDL,", StringComparison.Ordinal))
                        lock (found) found[r.RemoteEndPoint.Address] = new DiscoveredScanner(r.RemoteEndPoint.Address, text);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { /* ICMP unreachable from some host: ignore */ }
            }
        }, CancellationToken.None);

        // Two passes: Windows drops most datagrams to hosts whose ARP entry is still unresolved, so the
        // first pass mainly primes ARP and the second reaches hosts that were missed.
        var targets = Targets().ToList();
        for (var pass = 0; pass < 2; pass++)
        {
            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                try { await udp.SendAsync(probe, new IPEndPoint(target, port), ct); }
                catch (SocketException) { }
            }
            if (pass == 0) await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        try { await Task.Delay(listenFor, ct); }
        finally
        {
            listenCts.Cancel();
            await listener;
        }
        lock (found) return found.Values.OrderBy(f => f.Address.ToString()).ToList();
    }

    /// <summary>Every host address on each up, non-loopback IPv4 interface's subnet, plus its broadcast address.</summary>
    public static IEnumerable<IPAddress> Targets()
    {
        var seen = new HashSet<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.PrefixLength < 22 || ua.PrefixLength > 30) continue;
                var ip = ToUInt(ua.Address);
                var mask = uint.MaxValue << (32 - ua.PrefixLength);
                var network = ip & mask;
                var broadcast = network | ~mask;
                for (var h = network + 1; h < broadcast; h++)
                    if (h != ip && seen.Add(FromUInt(h))) yield return FromUInt(h);
                if (seen.Add(FromUInt(broadcast))) yield return FromUInt(broadcast);
            }
        }
    }

    private static uint ToUInt(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}
