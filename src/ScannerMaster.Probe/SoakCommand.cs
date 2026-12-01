using System.Text;
using Uniden.Session;

namespace ScannerMaster.Probe;

/// <summary>
/// Long-running ScannerSession test against real hardware: keeps the PSI stream up, logs each call
/// (receive start/end), and reports reconnects. Unplug and replug USB, or power-cycle the scanner,
/// while it runs to exercise recovery.
/// </summary>
internal static class SoakCommand
{
    public static async Task<int> RunAsync(Options o, CancellationToken ct)
    {
        var interval = o.GetInt("interval", 500);
        var duration = o.GetInt("duration", 0);
        var statsEvery = TimeSpan.FromSeconds(o.GetInt("stats", 30));
        // Validate the connection options up front so usage errors surface before the session starts.
        await o.CreateTransport().DisposeAsync();

        await using var session = new ScannerSession(o.CreateTransport, new ScannerSessionOptions { QueryTimeout = o.Timeout });
        using var log = new CaptureLog(o.OutputRoot, "soak", o.Get("port") ?? o.Get("host") ?? "?");
        log.Attach(session);

        var calls = new StringBuilder("start,end,seconds,system,department,channel,tgid,uid,service,freq_hz,max_rssi\n");
        var callCount = 0;
        var tracker = new CallTracker();
        tracker.CallStarted += c =>
            Console.WriteLine($"{c.Start.ToLocalTime():HH:mm:ss} RX  {c.System} / {c.Department} / {c.Channel}" +
                              $"{(c.TalkgroupId is null ? "" : $"  TG {c.TalkgroupId}")}" +
                              $"{(c.UnitId is null ? "" : $"  UID {c.UnitId}")}" +
                              $"{(c.MaxRssi is null ? "" : $"  {c.MaxRssi} dBm")}");
        tracker.CallEnded += c =>
        {
            callCount++;
            calls.AppendLine(string.Join(',',
                c.Start.ToLocalTime().ToString("O"), c.End?.ToLocalTime().ToString("O"), c.Duration?.TotalSeconds.ToString("F1"),
                Csv(c.System), Csv(c.Department), Csv(c.Channel), c.TalkgroupId, c.UnitId, Csv(c.ServiceType), c.FrequencyHz, c.MaxRssi));
        };
        var gate = new object();
        session.StatusReceived += info => { lock (gate) tracker.Observe(info); };

        session.StateChanged += s =>
            Console.WriteLine($"{DateTime.Now:HH:mm:ss} state: {s}" +
                              (s == ConnectionState.Connected ? $" ({session.Identity}, {session.Endpoint})" : "") +
                              (s != ConnectionState.Connected && session.LastError is { } e ? $" - {e.Message}" : ""));

        await session.SetPushIntervalAsync(interval, ct);
        session.Start();
        Console.WriteLine($"Soak test: PSI every {interval} ms{(duration > 0 ? $" for {duration}s" : "")}. Ctrl+C to stop. Capture: {log.Directory}");
        Console.WriteLine("Try unplugging/replugging USB or power-cycling the scanner to test recovery.");

        var started = DateTime.UtcNow;
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (duration > 0) runCts.CancelAfter(TimeSpan.FromSeconds(duration));
        try
        {
            using var timer = new PeriodicTimer(statsEvery);
            while (await timer.WaitForNextTickAsync(runCts.Token))
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} stats: {Stats(session, callCount, started)}");
        }
        catch (OperationCanceledException) { }

        await session.StopAsync();
        lock (gate) tracker.Flush(DateTimeOffset.UtcNow);
        log.WriteFile("calls.csv", calls.ToString());
        var summary = Stats(session, callCount, started);
        log.Note($"summary: {summary}");
        Console.WriteLine($"Done. {summary}");
        Console.WriteLine($"Calls: {Path.Combine(log.Directory, "calls.csv")}");
        return session.ParseErrors == 0 ? 0 : 1;
    }

    private static string Stats(ScannerSession s, int calls, DateTime started) =>
        $"uptime {(DateTime.UtcNow - started):hh\\:mm\\:ss}, pushes {s.PushesReceived}, parse errors {s.ParseErrors}, " +
        $"reconnects {s.Reconnects}, calls {calls}, state {s.State}";

    private static string Csv(string? s) => s is null ? "" : $"\"{s.Replace("\"", "\"\"")}\"";
}
