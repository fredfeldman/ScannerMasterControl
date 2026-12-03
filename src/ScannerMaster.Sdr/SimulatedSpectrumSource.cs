using System.Runtime.CompilerServices;
using Uniden.Simulator;

namespace ScannerMaster.Sdr;

/// <summary>
/// A made-up SDR sweep that follows a <see cref="SimulatedScanner"/>'s timetable, so the signal finder can
/// be tried and tested without hardware. On air: a noise floor around -100 dB; each trunked system's
/// control channel, on all the time; the call the simulator is "receiving" (talkgroup calls on a voice
/// channel near the control channel); a few FM broadcast stations; and one birdie (a steady carrier made
/// by the receiver itself, which the user would ignore).
/// </summary>
public sealed class SimulatedSpectrumSource(SimulatedScanner scanner, int seed = 1) : ISpectrumSource
{
    public const long RowWidthHz = 5_000_000;
    private readonly Random _random = new(seed);

    public string Name => $"Simulated ({scanner.Model} timetable)";

    /// <summary>How long one sweep of the whole range takes.</summary>
    public TimeSpan SweepPeriod { get; init; } = TimeSpan.FromMilliseconds(250);

    public static readonly long[] BroadcastHz = [89_100_000, 95_500_000, 101_100_000];

    /// <summary>The birdie: a steady carrier 37.5 kHz above the middle of the range, rounded to 100 kHz.</summary>
    public static long BirdieHz(SweepSettings s) => (s.StartHz + s.StopHz) / 2 / 100_000 * 100_000 + 37_500;

    /// <summary>The voice channel a talkgroup call uses: 50, 100 or 150 kHz above the system's control channel.</summary>
    public static long VoiceHz(SimSystem system, SimChannel channel) => system.SiteFrequencyHz + 50_000 * (1 + (channel.Tgid ?? 0) % 3);

    /// <summary>Where the call that's on now is heard, if any.</summary>
    public static (long Hz, double WidthHz)? ActiveSignal(SimActivity a)
    {
        if (!a.Receiving) return null;
        var hz = a.Channel.IsTalkgroup ? VoiceHz(a.System, a.Channel) : a.Channel.FrequencyHz;
        var width = a.Channel.Modulation switch { "AM" => 8_000, "FM" => 16_000, "WFM" => 180_000, _ => a.Channel.IsTalkgroup ? 9_000 : 11_000 };
        return (hz, width);
    }

    public async IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, [EnumeratorCancellation] CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            foreach (var row in Sweep(settings, DateTime.Now)) yield return row;
            try { await Task.Delay(SweepPeriod, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { yield break; }
        }
    }

    /// <summary>One sweep of the range at the simulator's current moment, in 5 MHz rows like hackrf_sweep.</summary>
    public IEnumerable<SpectrumRow> Sweep(SweepSettings s, DateTime time)
    {
        var signals = new List<(long Hz, double Width, float Level)>();
        foreach (var system in scanner.Lists.Where(l => l.Monitor).SelectMany(l => l.Systems).Where(x => x.IsTrunked).DistinctBy(x => x.SiteFrequencyHz))
            signals.Add((system.SiteFrequencyHz, 9_000, -62f));
        if (ActiveSignal(scanner.Now()) is { } active) signals.Add((active.Hz, active.WidthHz, -68f + _random.Next(0, 12)));
        signals.AddRange(BroadcastHz.Select(f => (f, 180_000.0, -45f)));
        signals.Add((BirdieHz(s), 2_000, -80f));

        var bins = Math.Max(1, (int)Math.Round(Math.Min(RowWidthHz, s.SpanHz) / s.BinHz));
        for (var start = s.StartHz; start < s.StopHz; start += (long)Math.Round(bins * s.BinHz))
        {
            var db = new float[bins];
            for (var i = 0; i < bins; i++)
            {
                var lo = start + i * s.BinHz;
                var hi = lo + s.BinHz;
                var v = -100f + (float)(_random.NextDouble() * 3);
                foreach (var (hz, width, level) in signals)
                {
                    var overlap = Math.Min(hi, hz + width / 2) - Math.Max(lo, hz - width / 2);
                    if (overlap <= 0) continue;
                    // Power spread over the bin: a bin wider than the signal, or only partly covered, averages it down.
                    var seen = level + (float)(10 * Math.Log10(overlap / s.BinHz)) + (float)(_random.NextDouble() * 1.5);
                    v = Math.Max(v, seen);
                }
                db[i] = v;
            }
            yield return new SpectrumRow(time, start, s.BinHz, db);
        }
    }
}
