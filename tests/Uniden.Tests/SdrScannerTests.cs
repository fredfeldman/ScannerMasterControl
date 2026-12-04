using System.Runtime.CompilerServices;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.Classify;
using ScannerMaster.Sdr.Listen;
using Uniden.Simulator;
using Xunit;

namespace Uniden.Tests;

public class SdrScannerTests
{
    private static readonly DateTime T0 = new(2026, 12, 4, 20, 0, 0);

    /// <summary>
    /// A made-up band: FM transmissions on given channels at given times (seconds from the start), heard by an SDR
    /// that can be retuned at once. Blocks of 50 ms come as fast as they are asked for, and the source ends after
    /// <c>seconds</c>, so tests run faster than real time; <see cref="Now"/> is the time in the recording.
    /// </summary>
    private sealed class ScriptedAir(double seconds, params (long Hz, double From, double To)[] calls) : IIqSource
    {
        private const double Rate = 1_000_000;
        private long _samples;

        public string Name => "Scripted";
        public double SampleRate => Rate;
        public DateTime Now => T0.AddSeconds(Interlocked.Read(ref _samples) / Rate);

        public Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct) => throw new NotSupportedException();

        public async IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, [EnumeratorCancellation] CancellationToken ct)
        {
            var seed = 1;
            while (_samples < seconds * Rate)
            {
                ct.ThrowIfCancellationRequested();
                var t = _samples / Rate;
                var center = tuning.CenterHz;
                var on = calls.Where(c => t >= c.From && t < c.To && Math.Abs(c.Hz - center) < 0.5 * Rate)
                    .Select(c => (c.Hz, new SyntheticSignal(SyntheticKind.FmVoice, SnrDb: 22, CtcssHz: 100)));
                var block = SyntheticIq.MakeMany(on, center, Rate, 0.05, seed++);
                _samples += block.Length;
                yield return block;
                await Task.Yield();
            }
        }
    }

    private static ScanChannel Fm(double mhz) => new((long)Math.Round(mhz * 1e6), ListenMode.Fm, $"{mhz:0.0000}");

    private static (List<ScanHit> Hits, List<(ScanChannel Channel, bool Open)> Audio) Run(SdrScanner scanner, ScriptedAir air)
    {
        var hits = new List<ScanHit>();
        var audio = new List<(ScanChannel, bool)>();
        scanner.Heard += hits.Add;
        scanner.Audio += (c, _, open) => audio.Add((c, open));
        scanner.RunAsync(air, new SweepSettings(0, 1, 1), CancellationToken.None).GetAwaiter().GetResult();
        return (hits, audio);
    }

    [Fact]
    public void ChannelsShareAStretchWhenTheSdrCanHearThemTogether()
    {
        var channels = new[] { Fm(851.0125), Fm(851.2625), Fm(852.5125), Fm(853.0), Fm(860.0) };
        var windows = SdrScanner.Plan(channels, 2_000_000);
        Assert.Equal(3, windows.Count);
        Assert.Equal(new[] { 851_012_500L, 851_262_500, 852_512_500 }, windows[0].Channels.Select(c => c.Hz));
        Assert.All(windows, w => Assert.All(w.Channels, c =>
        {
            Assert.InRange(Math.Abs(c.Hz - w.CenterHz), SdrScanner.DcGuardHz, 0.4 * 2_000_000);
        }));
        Assert.Equal(channels.Length, windows.Sum(w => w.Channels.Count));

        // A channel that would sit on the radio's DC spike goes in a stretch of its own.
        var dc = SdrScanner.Plan([Fm(851.0), Fm(851.794)], 2_000_000);
        Assert.Equal(2, dc.Count);
        Assert.All(dc, w => Assert.All(w.Channels, c => Assert.True(Math.Abs(c.Hz - w.CenterHz) >= SdrScanner.DcGuardHz)));

        // Broadcast FM is wide, but still fits beside others at 1 MS/s.
        var wide = SdrScanner.Plan([new ScanChannel(95_500_000, ListenMode.WideFm, "FM"), Fm(95.9)], 1_000_000);
        Assert.Single(wide);
    }

    [Fact]
    public void StopsOnTheChannelInUseAndCarriesOnAfterIt()
    {
        var air = new ScriptedAir(7, (155_000_000, 1.0, 3.0));
        var scanner = new SdrScanner([Fm(151.0), Fm(155.0), Fm(159.0)], 1_000_000, () => air.Now) { SquelchDb = 8 };
        Assert.Equal(3, scanner.Windows.Count);
        var (hits, audio) = Run(scanner, air);

        var hit = Assert.Single(hits);
        Assert.Equal(155_000_000, hit.Channel.Hz);
        Assert.InRange((hit.Start - T0).TotalSeconds, 1.0, 1.5);
        Assert.InRange((hit.End - T0).TotalSeconds, 4.8, 5.4);       // the call ends at 3 s, then 2 s of hang
        Assert.InRange(hit.PeakSnrDb, 15, 25);
        Assert.All(audio, a => Assert.Equal(155_000_000, a.Channel.Hz));
        Assert.Contains(audio, a => a.Open);
        Assert.True(scanner.Passes > 3, $"{scanner.Passes} passes");
    }

    [Fact]
    public void LockedOutChannelsAreSkipped()
    {
        var air = new ScriptedAir(4, (155_000_000, 0.5, 3.0));
        var scanner = new SdrScanner([Fm(151.0), Fm(155.0), Fm(159.0)], 1_000_000, () => air.Now);
        scanner.LockOut(155_000_000);
        Assert.Empty(Run(scanner, air).Hits);
    }

    [Fact]
    public void ThePriorityChannelTakesOver()
    {
        // Both in one stretch: the busy channel plays until the priority channel comes on.
        var air = new ScriptedAir(6, (151_000_000, 0.3, 6.0), (151_200_000, 2.0, 3.5));
        var scanner = new SdrScanner([Fm(151.0), Fm(151.2), Fm(158.0)], 1_000_000, () => air.Now) { PriorityHz = 151_200_000 };
        var hits = Run(scanner, air).Hits;
        Assert.True(hits.Count >= 2, string.Join("; ", hits));
        Assert.Equal(151_000_000, hits[0].Channel.Hz);
        Assert.InRange((hits[0].End - T0).TotalSeconds, 2.0, 2.3);
        Assert.Equal(151_200_000, hits[1].Channel.Hz);
        Assert.InRange((hits[1].Start - T0).TotalSeconds, 2.0, 2.3);
    }

    [Fact]
    public void HoldStaysOnTheChannel()
    {
        var air = new ScriptedAir(6, (155_000_000, 0.5, 1.5));
        var scanner = new SdrScanner([Fm(151.0), Fm(155.0)], 1_000_000, () => air.Now);
        scanner.Heard += _ => { };
        var stayed = false;
        scanner.Audio += (c, _, _) =>
        {
            scanner.Hold = true;
            if ((air.Now - T0).TotalSeconds > 5) stayed = c.Hz == 155_000_000;
        };
        scanner.RunAsync(air, new SweepSettings(0, 1, 1), CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(stayed, "still on 155 MHz at the end");
    }

    [Fact]
    public async Task SimulatedSdrRetunesAndHearsEverythingNearby()
    {
        var scanner = new SimulatedScanner("SDS200", () => TimeSpan.Zero);
        var sweep = new SweepSettings(88_000_000, 108_000_000, 25_000);
        var sdr = new SimulatedIqSource(scanner, sweep);
        var near = sdr.SignalsNear(95_700_000, 450_000);
        Assert.Contains(near, x => x.Hz == 95_500_000 && x.Signal.Kind == SyntheticKind.WideFm);

        var tuning = new IqTuning(89_000_000);
        var centres = new List<long>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var block in sdr.StreamAsync(tuning, sweep, cts.Token))
        {
            centres.Add(block.CenterHz);
            if (centres.Count == 3) tuning.CenterHz = 95_000_000;
            if (centres.Count == 6) break;
        }
        Assert.Equal(new long[] { 89_000_000, 89_000_000, 89_000_000, 95_000_000, 95_000_000, 95_000_000 }, centres);
    }
}
