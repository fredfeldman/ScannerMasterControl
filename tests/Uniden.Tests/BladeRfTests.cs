using ScannerMaster.Sdr;
using ScannerMaster.Sdr.BladeRf;

namespace Uniden.Tests;

public class BladeRfTests
{
    /// <summary>
    /// A made-up bladeRF on a sample timeline: retunes take effect at their timestamp (now, if that has
    /// passed), reads block until their samples exist, and samples are tones on air mixed down by whichever
    /// LO is in effect. Any read whose window starts less than the settle time after a retune, or spans one,
    /// is recorded as contaminated: the sweeper must never cause one.
    /// </summary>
    private sealed class FakeRadio(params long[] tonesHz) : ISteppingRadio
    {
        private const int QueueSize = 16;
        private readonly List<(ulong At, int Tuning)> _queue = [];
        private readonly List<(ulong At, int Tuning)> _applied = [(0, -1)];
        private long[] _lo = [];
        private ulong _consumed;

        public ulong Now;
        public ulong LatencyPerCall = 2_000;      // host/USB time per call, in samples
        public ulong BufferedSamples = 131_072;   // how far back unread samples are kept
        public Func<int, RadioRead>? ReadFault;   // by read number
        public int Reads;
        public int Contaminated;
        public readonly List<long> TunedOrder = [];

        public void PrepareTunings(IReadOnlyList<long> loHz) => _lo = [.. loHz];

        private void Advance(ulong samples)
        {
            Now += samples;
            foreach (var r in _queue.Where(r => r.At <= Now).OrderBy(r => r.At).ToList())
            {
                _queue.Remove(r);
                _applied.Add(r);
            }
        }

        public ulong Timestamp()
        {
            Advance(LatencyPerCall);
            return Now;
        }

        public bool ScheduleRetune(int tuning, ulong at)
        {
            Advance(LatencyPerCall);
            if (_queue.Count >= QueueSize) return false;
            // A retune for a time already past happens now.
            _queue.Add((Math.Max(at, Now), tuning));
            Advance(0);
            return true;
        }

        private (ulong At, int Tuning) InEffectAt(ulong t) =>
            _applied.Concat(_queue).Where(r => r.At <= t).OrderBy(r => r.At).Last();

        public RadioRead Read(ulong at, float[] re, float[] im, int count)
        {
            Advance(LatencyPerCall);
            var n = Reads++;
            if (at < _consumed || at + BufferedSamples < Now) return RadioRead.Late;
            if (Now < at + (ulong)count) Advance(at + (ulong)count - Now);   // block until the samples exist
            _consumed = at + (ulong)count;
            if (ReadFault?.Invoke(n) is { } fault and not RadioRead.Ok) return fault;

            var start = InEffectAt(at);
            var end = InEffectAt(at + (ulong)count - 1);
            if (start != end || at - start.At < SteppingSweeper.SettleSamples || start.Tuning < 0) Contaminated++;
            var lo = start.Tuning < 0 ? 0 : _lo[start.Tuning];
            TunedOrder.Add(lo);
            var random = new Random(n);
            for (var i = 0; i < count; i++)
            {
                double r = (random.NextDouble() - 0.5) * 0.02, q = (random.NextDouble() - 0.5) * 0.02;
                foreach (var tone in tonesHz)
                {
                    var phase = 2 * Math.PI * (tone - lo) * (double)(at + (ulong)i) / QuarterBandTransform.SampleRate;
                    r += 0.3 * Math.Cos(phase);
                    q += 0.3 * Math.Sin(phase);
                }
                re[i] = (float)r;
                im[i] = (float)q;
            }
            return RadioRead.Ok;
        }
    }

    private static List<SpectrumRow> Take(SteppingSweeper sweeper, int rows)
    {
        using var cts = new CancellationTokenSource();
        var list = new List<SpectrumRow>();
        foreach (var row in sweeper.Run(() => new DateTime(2026, 12, 3, 12, 0, 0), cts.Token))
        {
            list.Add(row);
            if (list.Count >= rows) break;
        }
        return list;
    }

    [Fact]
    public void Block_plan_matches_the_hackrf_and_tunes_7_5_MHz_above_each_block()
    {
        var blocks = QuarterBandTransform.BlockFrequencies(150_000_000, 160_000_000);
        Assert.Equal(new long[] { 150_000_000, 155_000_000 }, blocks);
        var sweeper = new SteppingSweeper(new FakeRadio(), new SweepSettings(136_000_000, 174_000_000, 5_000));
        Assert.Equal(new long[] { 143_500_000, 148_500_000, 163_500_000, 168_500_000 }, sweeper.LoHz);
    }

    [Fact]
    public void Stepping_sweep_covers_the_range_in_order_and_finds_the_signals()
    {
        var radio = new FakeRadio(154_430_000, 155_340_000, 162_300_000);
        var settings = new SweepSettings(150_000_000, 170_000_000, 5_000);
        var sweeper = new SteppingSweeper(radio, settings);
        sweeper.Prepare();
        var rows = Take(sweeper, 4 * 2 * 3);   // three sweeps of two blocks per 20 MHz, two rows each

        Assert.Equal(0, radio.Contaminated);
        Assert.Equal(new long[] { 150_000_000, 160_000_000, 155_000_000, 165_000_000 }, rows.Take(4).Select(r => r.StartHz));
        Assert.Equal(rows.Take(4).Select(r => r.StartHz), rows.Skip(4).Take(4).Select(r => r.StartHz));
        Assert.Equal(new long[] { 157_500_000, 162_500_000 }, radio.TunedOrder.Take(2));
        Assert.True(sweeper.Sweeps >= 2);

        var finder = new SignalFinder(settings);
        foreach (var row in rows) finder.Process(row);
        var found = finder.Snapshot().Select(c => c.ChannelHz).ToList();
        Assert.Contains(154_430_000, found);
        Assert.Contains(155_340_000, found);
        Assert.Contains(162_300_000, found);
        Assert.Equal(3, found.Count);
    }

    [Fact]
    public void A_slow_host_makes_the_lead_grow_and_never_mixes_tunings()
    {
        // Each call costs 6 ms of samples: the first batches arrive too late and are dropped.
        var radio = new FakeRadio(155_340_000) { LatencyPerCall = 120_000, BufferedSamples = 50_000 };
        var sweeper = new SteppingSweeper(radio, new SweepSettings(150_000_000, 160_000_000, 5_000));
        sweeper.Prepare();
        var rows = Take(sweeper, 20);
        Assert.Equal(20, rows.Count);
        Assert.True(sweeper.Dropped > 0, "some blocks should have been late");
        Assert.Equal(0, radio.Contaminated);
        var row = rows.First(r => r.StartHz == 155_000_000);
        Assert.InRange(row.CenterOf(Array.IndexOf(row.Db, row.Db.Max())), 155_335_000, 155_345_000);
    }

    [Fact]
    public void Overruns_drop_the_block_and_the_sweep_carries_on()
    {
        var radio = new FakeRadio(155_340_000) { ReadFault = n => n % 5 == 3 ? RadioRead.Overrun : RadioRead.Ok };
        var sweeper = new SteppingSweeper(radio, new SweepSettings(150_000_000, 160_000_000, 5_000));
        sweeper.Prepare();
        var rows = Take(sweeper, 40);
        Assert.Equal(40, rows.Count);
        Assert.True(sweeper.Dropped >= 3);
        Assert.Equal(0, radio.Contaminated);
        // Still strictly in sweep order: a dropped block is retried, not skipped.
        var starts = rows.Where((_, i) => i % 2 == 0).Select(r => r.StartHz).ToList();
        for (var i = 1; i < starts.Count; i++) Assert.NotEqual(starts[i - 1], starts[i]);
    }

    [Fact]
    public void An_unplugged_radio_ends_the_sweep_with_its_error()
    {
        var radio = new FakeRadio();
        radio.ReadFault = n => n == 6 ? throw new IOException("The bladeRF stopped sending. Was it unplugged?") : RadioRead.Ok;
        var sweeper = new SteppingSweeper(radio, new SweepSettings(150_000_000, 160_000_000, 5_000));
        sweeper.Prepare();
        var error = Assert.Throws<IOException>(() => Take(sweeper, 1000));
        Assert.Contains("unplugged", error.Message);
    }

    [Fact]
    public async Task A_missing_libbladerf_gives_install_advice()
    {
        var empty = Directory.CreateTempSubdirectory("smc-nobladerf-");
        try
        {
            try
            {
                var devices = BladeRfSweepSource.ListDevices(empty.FullName);
                Assert.All(devices, d => Assert.False(string.IsNullOrEmpty(d.Serial)));   // libbladeRF is installed here
                return;
            }
            catch (FileNotFoundException ex)
            {
                Assert.Contains("bladeRF.dll", ex.Message);
            }
            var error = await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            {
                await foreach (var _ in new BladeRfSweepSource(folder: empty.FullName).ReadAsync(new SweepSettings(150_000_000, 160_000_000, 5_000), CancellationToken.None)) { }
            });
            Assert.Contains("Install the bladeRF software", error.Message);
        }
        finally
        {
            empty.Delete();
        }
    }

    [Fact]
    public void Device_names_use_the_product_and_short_serial()
    {
        var d = new BladeRfDeviceInfo("f12ce3a9b0c84b1f9e2a3d4c5b6a7980", "bladeRF 2.0");
        Assert.Equal("bladeRF 2.0 f12ce3a9b0c8", d.ToString());
    }
}
