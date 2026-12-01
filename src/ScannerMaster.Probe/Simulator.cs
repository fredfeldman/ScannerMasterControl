using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ScannerMaster.Probe;

/// <summary>
/// A fake SDS200 on UDP localhost, for developing and testing the probe without hardware.
/// The XML it returns is ILLUSTRATIVE ONLY: its shape is a guess, not a real capture.
/// Real captures from the probe should replace it as test data.
/// </summary>
internal static class Simulator
{
    private static readonly HashSet<string> NeedsArgs = ["KEY", "HLD", "AVD", "JNT", "QSH", "URC"];

    public static async Task<int> RunAsync(Options o, CancellationToken ct)
    {
        var port = o.GetInt("udp-port", Uniden.Transport.UdpTransport.DefaultPort);
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        Console.WriteLine($"Simulated SDS200 listening on udp://127.0.0.1:{port}. Ctrl+C to stop.");

        CancellationTokenSource? pushCts = null;
        var tick = 0;
        // Quick keys 1 and 2 assigned (1 on, 2 off), the rest not assigned.
        var quickKeys = Enumerable.Range(0, 100).Select(i => i switch { 1 => "1", 2 => "2", _ => "0" }).ToArray();

        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult rx;
            try { rx = await udp.ReceiveAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { continue; }

            var text = Encoding.UTF8.GetString(rx.Buffer);
            foreach (var cmd in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                Console.WriteLine($"  rx {cmd}");
                var parts = cmd.Split(',');
                var name = parts[0].ToUpperInvariant();
                switch (name)
                {
                    case "MDL": await Reply(udp, rx.RemoteEndPoint, "MDL,SDS200"); break;
                    case "VER": await Reply(udp, rx.RemoteEndPoint, "VER,Version 0.00.00 (SIMULATOR)"); break;
                    case "VOL": await Reply(udp, rx.RemoteEndPoint, parts.Length > 1 ? "VOL,OK" : "VOL,10"); break;
                    case "SQL": await Reply(udp, rx.RemoteEndPoint, parts.Length > 1 ? "SQL,OK" : "SQL,3"); break;
                    case "GSI": await SendXml(udp, rx.RemoteEndPoint, "GSI", GsiXml(tick++)); break;
                    case "GLT":
                        // Like the real scanner: every page streamed after one request, EOT="1" on the last.
                        foreach (var page in GltPages(parts))
                            await SendXml(udp, rx.RemoteEndPoint, "GLT", page);
                        break;
                    case "FQK":
                        if (parts.Length > 1)
                        {
                            for (var i = 0; i < Math.Min(100, parts.Length - 1); i++) quickKeys[i] = parts[i + 1];
                            await Reply(udp, rx.RemoteEndPoint, "FQK,OK");
                        }
                        else
                        {
                            await Reply(udp, rx.RemoteEndPoint, "FQK," + string.Join(',', quickKeys));
                        }
                        break;
                    case "PSI":
                        pushCts?.Cancel();
                        var ms = parts.Length > 1 && int.TryParse(parts[1], out var v) ? v : 0;
                        await Reply(udp, rx.RemoteEndPoint, "PSI,OK");
                        if (ms > 0)
                        {
                            pushCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            var remote = rx.RemoteEndPoint;
                            var token = pushCts.Token;
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    while (!token.IsCancellationRequested)
                                    {
                                        await Task.Delay(ms, token);
                                        // Real SDS200 pushes carry the PSI header.
                                        await SendXml(udp, remote, "PSI", GsiXml(Interlocked.Increment(ref tick)));
                                    }
                                }
                                catch (OperationCanceledException) { }
                            }, token);
                        }
                        break;
                    default:
                        await Reply(udp, rx.RemoteEndPoint,
                            NeedsArgs.Contains(name) && parts.Length == 1 ? $"{name},NG" : "ERR");
                        break;
                }
            }
        }
        pushCts?.Cancel();
        return 0;
    }

    private static async Task Reply(UdpClient udp, IPEndPoint to, string line) =>
        await udp.SendAsync(Encoding.UTF8.GetBytes(line + "\r"), to);

    /// <summary>Sends header + XML split across two datagrams, to exercise reassembly.</summary>
    private static async Task SendXml(UdpClient udp, IPEndPoint to, string cmd, string xml)
    {
        var all = Encoding.UTF8.GetBytes($"{cmd},<XML>,\r{xml}");
        var half = all.Length / 2;
        await udp.SendAsync(all.AsMemory(0, half), to);
        await udp.SendAsync(all.AsMemory(half), to);
    }

    private static readonly (string Channel, string Freq)[] Channels =
        [("Dispatch", "154.4300"), ("Fireground", "154.2800"), ("EMS", "155.3400")];

    /// <summary>A call on a different channel every 10 ticks: audio open for 6 ticks, then 4 idle.</summary>
    private static string GsiXml(int tick)
    {
        var receiving = tick % 10 < 6;
        var (ch, freq) = Channels[tick / 10 % Channels.Length];
        var channel = receiving
            ? $"""<ConvFrequency Name="{ch}" Index="{3 + tick / 10 % 3}" Avoid="Off" Freq=" {freq}00MHz" Mod="NFM" SvcType="Fire Dispatch" />"""
            : """<ConvFrequency Index="4294967295" Avoid="Off" />""";
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ScannerInfo Mode="Conventional Scan" V_Screen="conventional_scan">
            <MonitorList Name="Simulated List" Index="0" ListType="FL" />
            <System Name="Sim County" Index="1" Avoid="Off" SystemType="Conventional" Hold="Off" />
            <Department Name="Fire" Index="2" Avoid="Off" Hold="Off" />
            {channel}
            <Property VOL="10" SQL="3" Sig="{(receiving ? 4 : 0)}" Rssi="{(receiving ? -60 - tick % 30 : -999)}" Mute="{(receiving ? "Unmute" : "Mute")}" />
            <ViewDescription></ViewDescription>
            </ScannerInfo>
            """.Replace("\r\n", "\n").Replace("\n", "\r") + "\r";
    }

    private static IEnumerable<string> GltPages(string[] parts)
    {
        static string Page(int no, bool eot, params string[] items) =>
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r<GLT>\r" + string.Concat(items.Select(i => "  " + i + "\r")) +
            $"  <Footer No=\"{no}\" EOT=\"{(eot ? 1 : 0)}\"/>\r</GLT>\r";

        switch (parts.Length > 1 ? parts[1] : "")
        {
            case "FL":
                yield return Page(1, true,
                    """<FL Index="0" Name="Simulated List" Monitor="On" Q_Key="1" N_Tag="None" />""",
                    """<FL Index="2" Name="Simulated Spare" Monitor="Off" Q_Key="2" N_Tag="None" />""");
                break;
            case "SYS":
                yield return Page(1, true, """<SYS Index="1" CountyId="0" Name="Sim County" Avoid="Off" Type="Conventional" Q_Key="None" N_Tag="None" />""");
                break;
            case "DEPT":
                yield return Page(1, true, """<DEPT Index="2" CGroupId="0" Name="Fire" Avoid="Off" Q_Key="0" />""");
                break;
            case "CFREQ":
                yield return Page(1, false, Channels.Take(2).Select((c, i) =>
                    $"""<CFREQ Index="{3 + i}" Name="{c.Channel}" Avoid="Off" Freq=" {c.Freq}00MHz" Mod="NFM" SvcType="Fire Dispatch" N_Tag="None" />""").ToArray());
                yield return Page(2, true, Channels.Skip(2).Select((c, i) =>
                    $"""<CFREQ Index="{5 + i}" Name="{c.Channel}" Avoid="On" Freq=" {c.Freq}00MHz" Mod="NFM" SvcType="EMS Dispatch" N_Tag="None" />""").ToArray());
                break;
            default:
                yield return Page(1, true);
                break;
        }
    }
}
