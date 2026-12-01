using NAudio.Wave;
using Uniden.Audio;
using Uniden.Audio.Rtsp;

namespace ScannerMaster.Probe;

/// <summary>Records the SDS200 RTSP audio stream to a WAV file and reports what the server negotiated.</summary>
internal static class AudioCommand
{
    public static async Task<int> RunAsync(Options o, CancellationToken ct)
    {
        var host = o.Get("host") ?? throw new UsageException("audio needs --host <SDS200 IP>.");
        var uri = o.Get("url") is { } u ? new Uri(u) : RtspAudioSource.ScannerUri(host);
        var seconds = o.GetInt("duration", 10);
        Directory.CreateDirectory(o.OutputRoot);
        var path = Path.Combine(o.OutputRoot, $"{DateTime.Now:yyyyMMdd-HHmmss}-audio.wav");

        await using var src = new RtspAudioSource(uri);
        long bytes = 0;
        var peak = 0;
        WaveFileWriter? writer = null;
        var gate = new object();
        src.DataAvailable += pcm =>
        {
            lock (gate)
            {
                writer?.Write(pcm.Span);
                bytes += pcm.Length;
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                    peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(pcm.Span[i..(i + 2)])));
            }
        };
        Exception? stopError = null;
        var stopped = false;
        src.Stopped += e => { stopped = true; stopError = e; };

        Console.WriteLine($"Connecting to {uri}…");
        await src.StartAsync(ct);
        lock (gate) writer = new WaveFileWriter(path, src.Format);
        Console.WriteLine($"Playing: {src.Codec} via {src.TransportMode}. Recording {seconds}s to {path}");

        try { await Task.Delay(TimeSpan.FromSeconds(seconds), ct); }
        catch (OperationCanceledException) { }
        await src.StopAsync();
        lock (gate) { writer.Dispose(); writer = null; }

        var secs = bytes / (double)src.Format.AverageBytesPerSecond;
        Console.WriteLine($"Received {secs:F1}s of audio ({bytes} bytes), peak level {peak} ({20 * Math.Log10(Math.Max(1, peak) / 32768.0):F1} dBFS).");
        if (stopped) Console.WriteLine($"Stream stopped early: {stopError?.Message ?? "server closed"}");
        Console.WriteLine("Sent TEARDOWN.");
        return bytes > 0 ? 0 : 2;
    }
}
