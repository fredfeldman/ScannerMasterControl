using System.Text;
using System.Xml.Linq;
using Uniden.Transport;

namespace ScannerMaster.Probe;

internal static class ProbeCommands
{
    /// <summary>Read-only queries sent by "info". None of these change scanner state when sent without arguments.</summary>
    private static readonly string[] InfoQueries =
    [
        "MDL", "VER", "GSI", "GLT,FL", "STS", "GLG", "PWR", "VOL", "SQL", "DTM", "LCR", "BAV",
    ];

    /// <summary>
    /// Never sent by "scan", even with no arguments: they power off, reset, wipe, change modes,
    /// or press keys. Unknown commands could still act; back up the SD card before scanning.
    /// </summary>
    private static readonly HashSet<string> ScanDenylist = new(StringComparer.OrdinalIgnoreCase)
    {
        "POF", "CLR", "PRG", "EPG", "RST", "RES", "INI", "FMT", "FWU", "FWM", "UPD", "DEL", "ERS", "TST",
        "KEY", "AVD", "HLD", "JPM", "JNT", "QSH", "NXT", "PRV", "SCN", "URC", "MNU", "MSV", "MSB", "MSI",
        "AST", "APR", "PSI", "PWF",
    };

    // ---------------------------------------------------------------- ports

    public static int Ports()
    {
        Console.WriteLine("Serial ports:");
        var ports = SerialPortDiscovery.List();
        foreach (var p in ports)
            Console.WriteLine($"  {p.PortName,-7} {p.Description}  [{p.DeviceId}]{(p.IsUniden ? "   <-- Uniden" : "")}");
        if (ports.Count == 0) Console.WriteLine("  none found.");
        Console.WriteLine();
        Console.WriteLine("No scanner listed? On the scanner's USB prompt choose \"Serial Port\", not \"Mass Storage\".");
        return 0;
    }

    // ---------------------------------------------------------------- info

    public static async Task<int> InfoAsync(Options o, CancellationToken ct)
    {
        await using var link = new UnidenLink(o.CreateTransport());
        using var log = new CaptureLog(o.OutputRoot, "info", link.Description);
        log.Attach(link);
        await link.OpenAsync(ct);
        Console.WriteLine($"Connected to {link.Description}. Capturing to {log.Directory}");

        var summary = new StringBuilder();
        summary.AppendLine($"# smc-probe info: {link.Description}");
        summary.AppendLine();
        summary.AppendLine($"Captured {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        summary.AppendLine();
        summary.AppendLine("| Command | Result | Reply |");
        summary.AppendLine("|---|---|---|");

        var responded = 0;
        foreach (var q in InfoQueries)
        {
            var reply = await link.QueryAsync(q, q.StartsWith("GLT") ? o.Timeout * 4 : o.Timeout, ct);
            var cls = Classify(reply);
            if (cls is "responds" or "NG") responded++;
            Console.WriteLine($"  {q,-8} {cls,-9} {Shorten(reply?.ToString() ?? "-", 90)}");
            summary.AppendLine($"| `{q}` | {cls} | `{Shorten(CaptureLog.Escape(reply?.ToString() ?? "-"), 120).Replace("|", "\\|")}` |");
        }

        log.WriteFile("summary.md", summary.ToString());
        Console.WriteLine();
        if (responded == 0)
        {
            Console.WriteLine("No replies. Check the USB mode (Serial Port), the COM port / IP, and that no other program holds the port.");
            return 2;
        }
        Console.WriteLine($"Done. {responded}/{InfoQueries.Length} commands answered. Files in {log.Directory}");
        return 0;
    }

    // ---------------------------------------------------------------- send

    public static async Task<int> SendAsync(Options o, CancellationToken ct)
    {
        if (o.Positional.Count == 0) throw new UsageException("send needs at least one command, e.g.  send MDL \"GLT,SYS,0\"");
        await using var link = new UnidenLink(o.CreateTransport());
        using var log = new CaptureLog(o.OutputRoot, "send", link.Description);
        log.Attach(link);
        await link.OpenAsync(ct);

        foreach (var cmd in o.Positional)
        {
            var reply = await link.QueryAsync(cmd, o.Timeout, ct);
            Console.WriteLine($">> {cmd}");
            if (reply is null) Console.WriteLine("<< (no reply)");
            else if (reply.IsXml) Console.WriteLine($"<< {reply.Header}\n{reply.Text}");
            else Console.WriteLine($"<< {reply.Text}");
        }

        // --listen N: keep printing anything else the scanner sends (e.g. further GLT pages).
        var listen = o.GetInt("listen", 0);
        if (listen > 0)
        {
            using var lcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lcts.CancelAfter(TimeSpan.FromSeconds(listen));
            try
            {
                await foreach (var f in link.Unsolicited.ReadAllAsync(lcts.Token))
                    Console.WriteLine($"<< (unsolicited) {f}{(f.IsXml && f.Text.Contains("<Footer") ? "  " + f.Text[f.Text.IndexOf("<Footer", StringComparison.Ordinal)..].Split('\n')[0] : "")}");
            }
            catch (OperationCanceledException) { }
        }
        Console.WriteLine($"Capture: {log.Directory}");
        return 0;
    }

    // ---------------------------------------------------------------- monitor

    public static async Task<int> MonitorAsync(Options o, CancellationToken ct)
    {
        var interval = o.GetInt("interval", 500);
        var duration = o.GetInt("duration", 0);

        await using var link = new UnidenLink(o.CreateTransport());
        using var log = new CaptureLog(o.OutputRoot, "monitor", link.Description);
        log.Attach(link);
        await link.OpenAsync(ct);
        Console.WriteLine($"Connected to {link.Description}. Capturing to {log.Directory}");

        var ack = await link.QueryAsync($"PSI,{interval}", o.Timeout, ct);
        Console.WriteLine($"PSI,{interval} -> {ack?.ToString() ?? "(no reply)"}");
        Console.WriteLine(duration > 0 ? $"Monitoring for {duration}s. Ctrl+C to stop early." : "Monitoring. Ctrl+C to stop.");

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (duration > 0) runCts.CancelAfter(TimeSpan.FromSeconds(duration));

        int frames = 0, incomplete = 0;
        string? lastSummary = null;
        try
        {
            await foreach (var f in link.Unsolicited.ReadAllAsync(runCts.Token))
            {
                frames++;
                if (f.IsXml && !f.Complete) incomplete++;
                var s = f.IsXml ? SummarizeXml(f.Text) : f.Text;
                // Only print changes so a steady display doesn't scroll forever.
                if (s != lastSummary)
                {
                    Console.WriteLine($"{f.Time.ToLocalTime():HH:mm:ss.fff} {f.Command ?? "???"} {s}");
                    lastSummary = s;
                }
            }
        }
        catch (OperationCanceledException) { }

        if (!o.Has("no-psi-off"))
        {
            var off = await link.QueryAsync("PSI,0", o.Timeout, CancellationToken.None);
            Console.WriteLine($"PSI,0 -> {off?.ToString() ?? "(no reply)"}");
        }
        Console.WriteLine($"{frames} frames received ({incomplete} incomplete XML). Files in {log.Directory}");
        return 0;
    }

    // ---------------------------------------------------------------- repl

    public static async Task<int> ReplAsync(Options o, CancellationToken ct)
    {
        await using var link = new UnidenLink(o.CreateTransport());
        using var log = new CaptureLog(o.OutputRoot, "repl", link.Description);
        log.Attach(link);
        link.FrameReceived += f =>
            Console.WriteLine(f.IsXml ? $"<< {f.Header}\n{f.Text}" : $"<< {f.Text}");
        await link.OpenAsync(ct);
        Console.WriteLine($"Connected to {link.Description}. Type commands (e.g. MDL), 'exit' to quit. Capture: {log.Directory}");

        while (!ct.IsCancellationRequested)
        {
            var line = await Task.Run(Console.ReadLine, ct).WaitAsync(ct).ConfigureAwait(false);
            if (line is null) break;
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line is "exit" or "quit") break;
            await link.SendAsync(line, ct);
        }
        return 0;
    }

    // ---------------------------------------------------------------- scan

    public static async Task<int> ScanAsync(Options o, CancellationToken ct)
    {
        if (!o.Has("yes"))
        {
            Console.WriteLine("""
                scan sends every 3-letter command (AAA..ZZZ) with no arguments to find out what the firmware supports.

                Known destructive or state-changing commands are skipped (POF, CLR, KEY, MNU, ...), but undocumented
                commands are by definition unknown and some could change settings. Before running:
                  * back up the scanner's microSD card (Mass Storage mode, copy the whole card),
                  * expect it to take 15-30 minutes,
                  * leave the scanner alone while it runs.

                Re-run with --yes to start. Options: --start AAA --end ZZZ --delay 25 --list commands.txt --allow CMD,CMD
                """);
            return 1;
        }

        var allow = (o.Get("allow") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = BuildScanList(o).Where(c => allow.Contains(c) || !ScanDenylist.Contains(c)).ToList();
        var skipped = BuildScanList(o).Count() - candidates.Count;
        var delay = TimeSpan.FromMilliseconds(o.GetInt("delay", 25));
        var maxTimeouts = o.GetInt("max-timeouts", 10);

        await using var link = new UnidenLink(o.CreateTransport());
        using var log = new CaptureLog(o.OutputRoot, "scan", link.Description);
        log.Attach(link);
        await link.OpenAsync(ct);

        var hello = await link.QueryAsync("MDL", o.Timeout, ct);
        if (hello is null || Classify(hello) == "unknown")
        {
            Console.WriteLine("Scanner did not answer MDL; not scanning.");
            return 2;
        }
        Console.WriteLine($"Scanner: {hello.Text}. Probing {candidates.Count} commands ({skipped} denylisted skipped). Capture: {log.Directory}");

        var csvPath = Path.Combine(log.Directory, "scan.csv");
        await using var csv = new StreamWriter(csvPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        await csv.WriteLineAsync("command,result,ms,reply");

        var found = new List<(string Cmd, string Cls, string Reply)>();
        var consecutiveTimeouts = 0;
        string? lastSent = null;
        try
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var cmd = candidates[i];
                lastSent = cmd;
                var started = DateTime.UtcNow;
                var reply = await link.QueryAsync(cmd, o.Timeout, ct);
                var ms = (int)(DateTime.UtcNow - started).TotalMilliseconds;
                var cls = Classify(reply);
                var text = reply?.IsXml == true ? reply.Header + " [XML]" : reply?.Text ?? "";
                await csv.WriteLineAsync($"{cmd},{cls},{ms},\"{CaptureLog.Escape(text).Replace("\"", "\"\"")}\"");

                if (cls != "unknown") found.Add((cmd, cls, text));
                if (cls != "unknown") Console.WriteLine($"  {cmd}  {cls,-9} {Shorten(text, 80)}");
                if (i % 200 == 0) Console.Title = $"smc-probe scan {cmd} ({i}/{candidates.Count}, {found.Count} found)";

                consecutiveTimeouts = cls == "timeout" ? consecutiveTimeouts + 1 : 0;
                if (consecutiveTimeouts >= maxTimeouts)
                {
                    Console.WriteLine($"{maxTimeouts} timeouts in a row after {cmd}: scanner may have rebooted or powered off. Stopping.");
                    log.Note($"aborted after {cmd}: consecutive timeouts");
                    Console.WriteLine($"Resume later with --start {Next(cmd)}");
                    break;
                }
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            }
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"Stopped. Resume with --start {(lastSent is null ? "AAA" : Next(lastSent))}");
        }

        var md = new StringBuilder();
        md.AppendLine($"# Command scan: {hello.Text}");
        md.AppendLine();
        md.AppendLine("`responds` = returned data, `NG` = command exists but rejected empty/invalid args, `timeout` = no reply (may exist).");
        md.AppendLine();
        md.AppendLine("| Command | Result | Reply |");
        md.AppendLine("|---|---|---|");
        foreach (var (c, cls, r) in found)
            md.AppendLine($"| `{c}` | {cls} | `{Shorten(CaptureLog.Escape(r), 100).Replace("|", "\\|")}` |");
        log.WriteFile("scan-summary.md", md.ToString());
        Console.WriteLine($"{found.Count} commands did not return ERR. See scan-summary.md and scan.csv in {log.Directory}");
        return 0;
    }

    private static IEnumerable<string> BuildScanList(Options o)
    {
        var list = o.Get("list");
        if (list is not null)
        {
            return File.ReadAllLines(list)
                .Select(l => l.Trim().ToUpperInvariant())
                .Where(l => l.Length > 0 && !l.StartsWith('#'))
                .Distinct();
        }
        var start = (o.Get("start") ?? "AAA").ToUpperInvariant();
        var end = (o.Get("end") ?? "ZZZ").ToUpperInvariant();
        return AllThreeLetter().Where(c => string.CompareOrdinal(c, start) >= 0 && string.CompareOrdinal(c, end) <= 0);
    }

    private static IEnumerable<string> AllThreeLetter()
    {
        for (var a = 'A'; a <= 'Z'; a++)
        for (var b = 'A'; b <= 'Z'; b++)
        for (var c = 'A'; c <= 'Z'; c++)
            yield return new string([a, b, c]);
    }

    private static string Next(string cmd)
    {
        var chars = cmd.ToCharArray();
        for (var i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < 'Z') { chars[i]++; return new string(chars); }
            chars[i] = 'A';
        }
        return "ZZZ";
    }

    // ---------------------------------------------------------------- helpers

    internal static string Classify(UnidenFrame? reply)
    {
        if (reply is null) return "timeout";
        if (reply.Text == "ERR" || reply.Command == "ERR") return "unknown";
        if (reply.Text == "NG" || reply.Text.EndsWith(",NG", StringComparison.Ordinal)) return "NG";
        return "responds";
    }

    private static string Shorten(string s, int max)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    /// <summary>One-line description of an XML frame: root element plus the first few Name attributes.</summary>
    private static string SummarizeXml(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            var root = doc.Root!;
            var names = root.Descendants()
                .Select(e => (e.Name.LocalName, Name: (string?)e.Attribute("Name")))
                .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                .Take(5)
                .Select(x => $"{x.LocalName}={x.Name}");
            var mode = (string?)root.Attribute("Mode");
            return $"<{root.Name.LocalName}{(mode is null ? "" : $" Mode={mode}")}> {string.Join(" | ", names)}";
        }
        catch (Exception ex)
        {
            return $"[unparseable XML, {xml.Length} chars: {ex.Message.Split('.')[0]}]";
        }
    }
}
