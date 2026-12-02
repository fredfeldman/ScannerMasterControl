using System.Net;
using System.Net.Sockets;
using System.Text;
using Uniden.Simulator;

namespace ScannerMaster.Probe;

/// <summary>
/// Serves a <see cref="SimulatedScanner"/> (SDS100 or SDS200) on UDP localhost, like an SDS200 on the network,
/// for trying the probe or the app without hardware. The scene is invented; the reply shapes follow real captures.
/// </summary>
internal static class Simulator
{
    public static async Task<int> RunAsync(Options o, CancellationToken ct)
    {
        var port = o.GetInt("udp-port", Uniden.Transport.UdpTransport.DefaultPort);
        SimulatedScanner sim;
        try { sim = new SimulatedScanner(o.Get("model") ?? SimulatedScanner.Sds200); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); return 2; }
        if (sim.Info.Family != "uniden-sds")
        {
            var sds = SimModels.All.Where(m => m.Family == "uniden-sds").Select(m => m.Model);
            Console.Error.WriteLine($"{sim.Model} doesn't speak the SDS protocol, so it can only be simulated inside the app (Overview › Add simulator). Over the network: {string.Join(", ", sds)}.");
            return 2;
        }

        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        Console.WriteLine($"Simulated {sim.Model} listening on udp://127.0.0.1:{port}. Ctrl+C to stop.");

        CancellationTokenSource? pushCts = null;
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
                foreach (var reply in sim.Handle(cmd)) await Send(udp, rx.RemoteEndPoint, reply);
                if (!cmd.StartsWith("PSI", StringComparison.OrdinalIgnoreCase)) continue;

                pushCts?.Cancel();
                pushCts = null;
                var parts = cmd.Split(',');
                if (parts.Length < 2 || !int.TryParse(parts[1], out var ms) || ms <= 0) continue;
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
                            await Send(udp, remote, sim.Push());
                        }
                    }
                    catch (OperationCanceledException) { }
                }, token);
            }
        }
        pushCts?.Cancel();
        return 0;
    }

    /// <summary>XML replies go out in two datagrams, to exercise the app's reassembly.</summary>
    private static async Task Send(UdpClient udp, IPEndPoint to, string reply)
    {
        var all = Encoding.UTF8.GetBytes(reply);
        if (!reply.Contains("<XML>", StringComparison.Ordinal) || all.Length < 2)
        {
            await udp.SendAsync(all, to);
            return;
        }
        var half = all.Length / 2;
        await udp.SendAsync(all.AsMemory(0, half), to);
        await udp.SendAsync(all.AsMemory(half), to);
    }
}
