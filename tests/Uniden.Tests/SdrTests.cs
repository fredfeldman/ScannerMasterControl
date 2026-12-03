using ScannerMaster.Sdr;
using Uniden.Simulator;

namespace Uniden.Tests;

public class SdrTests
{
    private const string HackrfLine = "2026-12-03, 10:15:01.123456, 154000000, 159000000, 1000000.00, 20, -60.10, -55.20, -70.00, -71.30, -69.90";
    private const string RtlPowerLine = "2026-12-03, 10:15:01, 144000000, 145000000, 250000.00, 4096, -40.2, -41.0, -12.5, -39.9";

    [Fact]
    public void Parses_hackrf_sweep_and_rtl_power_rows()
    {
        Assert.True(SweepCsv.TryParse(HackrfLine, out var h));
        Assert.Equal(154_000_000, h.StartHz);
        Assert.Equal(1_000_000, h.BinHz);
        Assert.Equal(5, h.Db.Length);
        Assert.Equal(-55.2f, h.Db[1]);
        Assert.Equal(123, h.Time.Millisecond);

        Assert.True(SweepCsv.TryParse(RtlPowerLine, out var r));
        Assert.Equal(145_000_000, r.EndHz);
        Assert.Equal(144_625_000, r.CenterOf(2));

        Assert.False(SweepCsv.TryParse("", out _));
        Assert.False(SweepCsv.TryParse("Sweeping from 154 MHz to 159 MHz", out _));
        Assert.False(SweepCsv.TryParse("date, time, hz_low, hz_high, hz_bin_width, num_samples, dB", out _));

        Assert.True(SweepCsv.TryParse(SweepCsv.Format(h), out var again));
        Assert.Equal((h.StartHz, h.EndHz), (again.StartHz, again.EndHz));
        Assert.Equal(h.Db, again.Db);
    }

    [Fact]
    public void Band_plan_snaps_and_names_channels()
    {
        var plan = BandPlan.UnitedStates;
        Assert.Equal(462_562_500, plan.Snap(462_563_100));
        Assert.Equal("FRS/GMRS 1", plan.ChannelName(462_562_500));
        Assert.Equal("Marine 16", plan.SuggestName(plan.Snap(156_801_200)));
        Assert.Equal("AAR 07", plan.ChannelName(160_215_000));
        Assert.Equal("NOAA WX1", plan.ChannelName(162_550_000));
        Assert.Equal(155_340_000, plan.Snap(155_339_100));       // VHF high, 2.5 kHz raster
        Assert.Equal(851_012_500, plan.Snap(851_013_000));       // 800 MHz, 6.25 kHz raster
        Assert.Equal(121_500_000, plan.Snap(121_501_000));       // aviation 8.33 kHz, quoted to 5 kHz
        Assert.Equal("VHF high 155.3400", plan.SuggestName(155_340_000));
        Assert.Equal("Aircraft", plan.SegmentFor(119_100_000)!.Name);
    }

    /// <summary>Runs a simulated SDS200's timetable through the finder: one sweep every 250 ms for <paramref name="seconds"/>.</summary>
    private static (SignalFinder Finder, SweepSettings Sweep) Run(long startHz, long stopHz, double binHz, int seconds, Action<SignalFinder>? setup = null)
    {
        var t = TimeSpan.Zero;
        var sim = new SimulatedScanner("SDS200", () => t);
        var source = new SimulatedSpectrumSource(sim);
        var sweep = new SweepSettings(startHz, stopHz, binHz);
        var finder = new SignalFinder(sweep);
        setup?.Invoke(finder);
        var origin = new DateTime(2026, 12, 3, 12, 0, 0);
        for (; t < TimeSpan.FromSeconds(seconds); t += TimeSpan.FromMilliseconds(250))
            foreach (var row in source.Sweep(sweep, origin + t)) finder.Process(row);
        return (finder, sweep);
    }

    [Fact]
    public void Finds_every_simulated_vhf_channel_on_its_raster()
    {
        var (finder, sweep) = Run(140_000_000, 160_000_000, 5_000, 120);
        var found = finder.Snapshot();
        foreach (var hz in new long[] { 144_390_000, 154_280_000, 154_430_000, 155_340_000 })
        {
            var c = Assert.Single(found, c => c.ChannelHz == hz);
            Assert.True(c.Hits >= 1);
            Assert.True(c.SnrDb > 15, $"{hz}: SNR {c.SnrDb}");
            Assert.InRange(c.BandwidthHz, 5_000, 25_000);
            Assert.Equal(CandidateStatus.New, c.Status);
        }
        // The birdie is there too; nothing else is.
        Assert.Contains(found, c => Math.Abs(c.ChannelHz - SimulatedSpectrumSource.BirdieHz(sweep)) <= 2_500);
        Assert.Equal(5, found.Count);
    }

    [Fact]
    public void Control_channel_is_continuous_and_voice_channels_come_and_go()
    {
        var (finder, _) = Run(849_000_000, 854_000_000, 6_250, 160);
        var found = finder.Snapshot();
        var control = Assert.Single(found, c => c.ChannelHz == 851_012_500);
        Assert.True(control.Duty > 0.95);
        Assert.StartsWith("Continuous", control.Hint);
        var voice = found.Where(c => c.ChannelHz is 851_062_500 or 851_112_500 or 851_162_500).ToList();
        Assert.NotEmpty(voice);
        Assert.All(voice, v => Assert.True(v.Duty < 0.5));
        Assert.Contains(voice, v => v.Hint.StartsWith("Comes and goes", StringComparison.Ordinal));
    }

    [Fact]
    public void Known_and_ignored_frequencies_are_marked()
    {
        var birdie = SimulatedSpectrumSource.BirdieHz(new SweepSettings(150_000_000, 158_000_000, 5_000));
        var (finder, _) = Run(150_000_000, 158_000_000, 5_000, 70, f =>
        {
            f.IsKnown = hz => hz == 154_430_000;
            f.IsIgnored = hz => Math.Abs(hz - birdie) <= 2_500;
        });
        var found = finder.Snapshot();
        Assert.Equal(CandidateStatus.Known, Assert.Single(found, c => c.ChannelHz == 154_430_000).Status);
        Assert.Equal(CandidateStatus.Ignored, Assert.Single(found, c => Math.Abs(c.ChannelHz - birdie) <= 2_500).Status);
        Assert.Equal(CandidateStatus.New, Assert.Single(found, c => c.ChannelHz == 155_340_000).Status);
    }

    [Fact]
    public void Coarse_bins_still_find_the_channels()
    {
        var (finder, _) = Run(140_000_000, 160_000_000, 25_000, 120);
        var found = finder.Snapshot();
        foreach (var hz in new long[] { 154_280_000, 154_430_000, 155_340_000 })
            Assert.Contains(found, c => Math.Abs(c.ChannelHz - hz) <= 12_500);
    }

    [Fact]
    public void Broadcast_fm_is_wideband()
    {
        var (finder, _) = Run(88_000_000, 108_000_000, 25_000, 5);
        var found = finder.Snapshot();
        Assert.Equal(SimulatedSpectrumSource.BroadcastHz, found.Where(c => c.Hint.StartsWith("Wideband", StringComparison.Ordinal)).Select(c => c.ChannelHz));
        Assert.All(found.Where(c => c.Hint.StartsWith("Wideband", StringComparison.Ordinal)), c => Assert.Equal("WFM", c.Modulation));
    }

    [Fact]
    public void Grid_keeps_latest_average_max_and_floor()
    {
        var grid = new SpectrumGrid(154_000_000, 159_000_000, 1_000_000);
        Assert.True(SweepCsv.TryParse(HackrfLine, out var row));
        grid.Update(row);
        Assert.Equal(5, grid.Length);
        Assert.Equal(-55.2f, grid.Latest[1]);
        Assert.Equal(-55.2f, grid.MaxHold[1]);
        Assert.Equal(-70f, grid.FloorAt(156_500_000), 0.01f);   // one 1 MHz slice per bin here
    }

    [Fact]
    public void Tool_arguments()
    {
        var s = new SweepSettings(150_500_000, 160_000_000, 5_000, LnaDb: 20, VgaDb: 31, Amp: false);
        Assert.Equal("-f 150:160 -w 5000 -l 16 -g 30 -a 0", SweepToolSource.Arguments(SweepTool.HackrfSweep, s));
        Assert.Equal("-f 150500000:160000000:5000 -i 1 -g 20 -", SweepToolSource.Arguments(SweepTool.RtlPower, s));
        Assert.Equal("-f 150500000:160000000 -B 5000 -t 1 -c -F rtl_power -g 20", SweepToolSource.Arguments(SweepTool.SoapyPower, s));
        Assert.Contains("-w 2445", SweepToolSource.Arguments(SweepTool.HackrfSweep, s with { BinHz = 1000 }));
    }

    [Fact]
    public async Task Reads_rows_from_a_program_and_explains_a_failure()
    {
        var dir = Directory.CreateTempSubdirectory("smc-sweep-");
        try
        {
            var file = Path.Combine(dir.FullName, "sweep.csv");
            await File.WriteAllLinesAsync(file, ["Sweeping…", HackrfLine, RtlPowerLine, "garbage"]);
            var rows = new List<SpectrumRow>();
            await foreach (var r in SweepToolSource.RunAsync("cmd.exe", $"/c type \"{file}\"", CancellationToken.None)) rows.Add(r);
            Assert.Equal(2, rows.Count);

            var replay = new List<SpectrumRow>();
            await foreach (var r in new CsvFileSource(file, realTime: false).ReadAsync(new SweepSettings(0, 1, 1), CancellationToken.None)) replay.Add(r);
            Assert.Equal(2, replay.Count);

            var error = await Assert.ThrowsAsync<IOException>(async () =>
            {
                await foreach (var _ in SweepToolSource.RunAsync("cmd.exe", "/c echo No HackRF boards found. 1>&2 & exit 1", CancellationToken.None)) { }
            });
            Assert.Contains("No HackRF boards found", error.Message);

            var missing = new SweepToolSource(SweepTool.HackrfSweep, dir.FullName);
            if (missing.FindExe() is null)
                Assert.Throws<FileNotFoundException>(() => missing.ReadAsync(new SweepSettings(1, 2, 1), CancellationToken.None));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}
