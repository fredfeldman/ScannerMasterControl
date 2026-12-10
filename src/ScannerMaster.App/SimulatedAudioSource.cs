using System.Globalization;
using NAudio.Wave;
using ScannerMaster.Aprs;
using Uniden.Audio;
using Uniden.Simulator;

namespace ScannerMaster.App;

/// <summary>
/// Audio for a simulated scanner, in step with its calls: silence while the squelch is closed, a
/// voice-like sound during voice calls, and real 1200-baud APRS packets (made-up stations) on its APRS
/// channel, so recording, listening and the APRS decoder can all be tried without hardware.
/// </summary>
public sealed class SimulatedAudioSource : IAudioSource
{
    private const int Rate = 16000;
    private const int ChunkMs = 20;

    // Invented stations (N0CALL-style callsigns) around a made-up spot; nothing real.
    private static readonly (string Source, string Dest, string Path, string Info)[] AprsTraffic =
    [
        // Mic-E: 39°06.50'N 94°34.70'W, 35 knots, course 120°, "En Route" (the destination field carries the latitude).
        ("N0SIM-9", "SY0V5P", "WIDE1-1,WIDE2-1", "`z>boO0>/Simulated mobile"),
        ("N0SIM-13", "APSMC1", "WIDE2-1", "@{0}z3906.00N/09435.00W_180/005g012t061h55b10150Simulated weather"),
        ("N0SIM", "APSMC1", "WIDE2-1", "!3907.20N/09434.10W#PHG5360 Simulated digipeater"),
        ("N0SIM-7", "APSMC1", "WIDE1-1", ":N0SIM-9  :Hello from the simulator{{1"),   // {{ is the message number's "{" once formatted
        ("N0SIM-5", "APSMC1", "WIDE2-1", ";SIM-NET  *{0}z3905.50N/09436.20WoNet on 147.000"),
        // Compressed: 39.12°N 94.55°W, course 88°, 36 knots.
        ("N0SIM-9", "APSMC1", "WIDE1-1,WIDE2-1", "=/:bL_6W@n>7P[Simulated compressed beacon"),
    ];

    private readonly SimulatedScanner _scanner;
    private readonly Random _random = new(1);
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private TimeSpan _lastCallStart = TimeSpan.MinValue;
    private float[] _queued = [];
    private int _queuedPos;
    private int _aprsIndex;
    private double _phase, _envPhase;
    private float _lp;

    public SimulatedAudioSource(SimulatedScanner scanner) => _scanner = scanner;

    public string Description => $"simulated {_scanner.Model} audio";

    public WaveFormat Format { get; } = new(Rate, 16, 1);

    public bool IsRunning => _loop is { IsCompleted: false };

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;
    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken ct)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            var samples = Rate * ChunkMs / 1000;
            var pcm = new byte[samples * 2];
            var produced = 0L;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(ChunkMs));
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    // Keep pace with real time even when the timer runs late.
                    while (produced * 1000 / Rate < clock.ElapsedMilliseconds)
                    {
                        Fill(pcm, samples);
                        DataAvailable?.Invoke(pcm);
                        produced += samples;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Stopped?.Invoke(ex); }
        });
        return Task.CompletedTask;
    }

    private void Fill(byte[] pcm, int samples)
    {
        var a = _scanner.Now();
        if (a.Receiving && a.CallStart != _lastCallStart)
        {
            _lastCallStart = a.CallStart;
            _queued = a.Channel.Aprs ? NextAprsPacket() : [];
            _queuedPos = 0;
        }
        var gain = Math.Clamp(_scanner.Volume / 15f, 0, 1.5f);
        for (var i = 0; i < samples; i++)
        {
            float s;
            if (!a.Receiving) s = 0;
            else if (a.Channel.Aprs) s = _queuedPos < _queued.Length ? _queued[_queuedPos++] : Noise(0.01f);
            else s = Voice() * gain;
            var v = (short)Math.Clamp(s * 32767, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)v;
            pcm[i * 2 + 1] = (byte)(v >> 8);
        }
    }

    private float Noise(float level) => (float)(_random.NextDouble() * 2 - 1) * level;

    /// <summary>Low-passed noise shaped into syllables, plus a wandering tone: sounds like distant speech, not like data.</summary>
    private float Voice()
    {
        _lp += 0.25f * (Noise(1) - _lp);
        _envPhase += 2 * Math.PI * 4.0 / Rate;
        _phase += 2 * Math.PI * (180 + 40 * Math.Sin(_envPhase / 3)) / Rate;
        var env = (float)Math.Max(0, Math.Sin(_envPhase));
        return env * (0.25f * _lp + 0.08f * (float)Math.Sin(_phase));
    }

    /// <summary>How many sample packets the simulator takes turns sending.</summary>
    internal static int AprsPacketCount => AprsTraffic.Length;

    /// <summary>Sample packet <paramref name="index"/> (wrapping round), with its timestamp filled in.</summary>
    internal static (string Source, string Dest, string Path, string Info) AprsPacket(int index, DateTime utc)
    {
        var (src, dest, path, info) = AprsTraffic[index % AprsTraffic.Length];
        return (src, dest, path, string.Format(CultureInfo.InvariantCulture, info, utc.ToString("ddHHmm", CultureInfo.InvariantCulture)));
    }

    private float[] NextAprsPacket()
    {
        var (src, dest, path, info) = AprsPacket(_aprsIndex++, DateTime.UtcNow);
        var audio = AfskModulator.Modulate(Ax25Frame.BuildUi(src, dest, path, info), Rate, preambleFlags: 30);
        // A little receiver hiss on top, as on the air.
        for (var i = 0; i < audio.Length; i++) audio[i] = audio[i] * 0.8f + Noise(0.02f);
        return audio;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_loop is not null) await _loop;
        _loop = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _cts?.Dispose();
    }
}
