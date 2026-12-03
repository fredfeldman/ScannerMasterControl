using ScannerMaster.Probe;

const string Usage = """
    smc-probe: Uniden SDS100 / SDS150 / SDS200 command discovery and capture tool

    Connection (pick one):
      --port COM5             USB serial (scanner USB mode must be "Serial Port")
      --host 192.168.1.50     SDS200 over the network (UDP)   [--udp-port 50536]

    Verbs:
      ports                   list COM ports, flag likely Uniden devices
      info                    send read-only queries (MDL, VER, GSI, GLT,FL, ...) and save replies
      send CMD [CMD ...]      send specific commands, e.g.  send MDL "GLT,SYS,0"
      monitor                 turn on PSI push and record the live status stream
                              [--interval 500] [--duration 60] [--no-psi-off]
      repl                    interactive console; type raw commands
      scan --yes              probe every 3-letter command to find what the firmware supports
                              [--start AAA] [--end ZZZ] [--delay 25] [--list file] [--allow CMD,CMD]
      soak                    long-running session test: live call log, auto-reconnect, stats
                              [--interval 500] [--duration 0] [--stats 30]
      audio --host IP         record the SDS200 RTSP audio stream to a WAV  [--duration 10] [--url rtsp://...]
      discover                find SDS200s on local subnets (UDP MDL sweep)  [--wait 3]
      simulate                run a simulated scanner on udp://127.0.0.1:50536 for testing
                              [--model SDS200|SDS100|SDS150|BCD436HP|BCD536HP] [--udp-port 50536]

    Common options:
      --timeout 1500          reply timeout in ms
      --out DIR               capture folder root (default .\captures)

    Every run writes traffic.log, rx.bin and xml\*.xml under captures\<timestamp>-<verb>\.
    """;

var options = new Options(args);
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    return options.Verb switch
    {
        "ports" => ProbeCommands.Ports(),
        "info" => await ProbeCommands.InfoAsync(options, cts.Token),
        "send" => await ProbeCommands.SendAsync(options, cts.Token),
        "monitor" => await ProbeCommands.MonitorAsync(options, cts.Token),
        "repl" => await ProbeCommands.ReplAsync(options, cts.Token),
        "scan" => await ProbeCommands.ScanAsync(options, cts.Token),
        "simulate" => await Simulator.RunAsync(options, cts.Token),
        "soak" => await SoakCommand.RunAsync(options, cts.Token),
        "discover" => await DiscoverAsync(options, cts.Token),
        "audio" => await AudioCommand.RunAsync(options, cts.Token),
        _ => PrintUsage(),
    };
}
catch (UsageException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Usage);
    return 64;
}
catch (OperationCanceledException)
{
    return 130;
}
catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Connection error: {ex.Message}");
    return 3;
}

static async Task<int> DiscoverAsync(Options o, CancellationToken ct)
{
    var port = o.GetInt("udp-port", Uniden.Transport.UdpTransport.DefaultPort);
    var targets = Uniden.Transport.NetworkDiscovery.Targets().Count();
    Console.WriteLine($"Sending MDL to {targets} addresses on local subnets, UDP port {port}…");
    var found = await Uniden.Transport.NetworkDiscovery.FindAsync(TimeSpan.FromSeconds(o.GetInt("wait", 3)), port, ct);
    foreach (var f in found) Console.WriteLine($"  {f.Address,-16} {f.Model}");
    Console.WriteLine(found.Count == 0 ? "No scanners answered." : $"{found.Count} scanner(s) found.");
    return found.Count == 0 ? 2 : 0;
}

int PrintUsage()
{
    Console.WriteLine(Usage);
    return 0;
}
