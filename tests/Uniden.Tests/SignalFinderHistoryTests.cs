using ScannerMaster.Sdr;
using Uniden.Simulator;

namespace Uniden.Tests;

public class BandPlanFileTests
{
    [Fact]
    public void The_us_plan_survives_a_trip_through_json()
    {
        var us = BandPlan.UnitedStates;
        var copy = BandPlan.FromJson(us.ToJson());
        Assert.Equal("United States", copy.Name);
        Assert.Equal(us.Segments, copy.Segments);
        Assert.Equal(us.Presets, copy.Presets);
        Assert.Equal(us.Channels, copy.Channels);
        foreach (var hz in new long[] { 462_563_100, 156_801_200, 155_339_100, 851_013_000, 121_501_000, 160_215_000 })
        {
            Assert.Equal(us.Snap(hz), copy.Snap(hz));
            Assert.Equal(us.SuggestName(us.Snap(hz)), copy.SuggestName(copy.Snap(hz)));
        }
        Assert.Contains("\"lowMHz\": 156", us.ToJson());
        Assert.Contains("\"mhz\": 156.8", us.ToJson());
    }

    [Fact]
    public void Reads_a_hand_written_plan()
    {
        const string json = """
            // A small plan for testing. Comments and trailing commas are fine.
            {
              "name": "Test land",
              "segments": [
                { "name": "PMR446", "lowMHz": 446.0, "highMHz": 446.2, "rasterKHz": 12.5, "offsetMHz": 446.00625, "modulation": "nfm", "service": "PMR446" },
                { "name": "Air", "lowMHz": 118, "highMHz": 137, "rasterKHz": 8.333, "offsetMHz": 118, "modulation": "AM" },
              ],
              "presets": [ { "name": "PMR", "startMHz": 446, "stopMHz": 446.2 }, { "startMHz": 118, "stopMHz": 137 } ],
              "channels": [ { "mhz": 446.00625, "name": "PMR 1" }, { "mhz": 446.01875, "name": "PMR 2" } ],
            }
            """;
        var plan = BandPlan.FromJson(json);
        Assert.Equal("Test land", plan.Name);
        Assert.Equal("NFM", plan.SegmentFor(446_100_000)!.Modulation);
        Assert.Equal(446_018_750, plan.Snap(446_019_000));
        Assert.Equal("PMR 2", plan.ChannelName(446_018_750));
        Assert.Equal("PMR446 446.0438", plan.SuggestName(plan.Snap(446_043_000)));
        Assert.Equal(8_333, plan.SegmentFor(120_000_000)!.RasterHz);
        Assert.Equal("118-137 MHz", plan.Presets[1].Name);
        // No band: the frequency rounded to the kHz.
        Assert.Equal(155_340_000, plan.Snap(155_339_900));
    }

    [Theory]
    [InlineData("""{ "segments": [ { "name": "Backwards", "lowMHz": 150, "highMHz": 140, "rasterKHz": 5 } ] }""", "Segment 'Backwards'")]
    [InlineData("""{ "segments": [ { "name": "No raster", "lowMHz": 140, "highMHz": 150 } ] }""", "rasterKHz")]
    [InlineData("""{ "presets": [ { "name": "Bad", "startMHz": 0, "stopMHz": 10 } ] }""", "Preset 'Bad'")]
    [InlineData("""{ "channels": [ { "mhz": 150 } ] }""", "channel")]
    [InlineData("""{ "segments": 5 }""", "Not a band plan")]
    public void Says_what_is_wrong_with_a_bad_plan(string json, string expected)
    {
        var ex = Assert.Throws<FormatException>(() => BandPlan.FromJson(json));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void A_file_is_named_after_itself_if_it_has_no_name()
    {
        var dir = Directory.CreateTempSubdirectory("smc-plan-");
        try
        {
            var file = Path.Combine(dir.FullName, "Club repeaters.json");
            File.WriteAllText(file, """{ "segments": [ { "name": "2 m", "lowMHz": 144, "highMHz": 148, "rasterKHz": 5, "modulation": "FM" } ] }""");
            Assert.Equal("Club repeaters", BandPlan.Load(file).Name);
            File.WriteAllText(file, "{ not json");
            Assert.StartsWith("Club repeaters.json: ", Assert.Throws<FormatException>(() => BandPlan.Load(file)).Message);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void The_finder_uses_the_chosen_plan()
    {
        var plan = BandPlan.FromJson("""
            { "name": "Local", "segments": [ { "name": "Ops", "lowMHz": 154, "highMHz": 155, "rasterKHz": 10, "modulation": "FM", "service": "Operations" } ],
              "channels": [ { "mhz": 154.43, "name": "Fire dispatch" } ] }
            """);
        var t = TimeSpan.Zero;
        var source = new SimulatedSpectrumSource(new SimulatedScanner("SDS200", () => t));
        var sweep = new SweepSettings(153_000_000, 156_000_000, 5_000);
        var finder = new SignalFinder(sweep, plan: plan);
        var origin = new DateTime(2026, 12, 3, 12, 0, 0);
        for (; t < TimeSpan.FromSeconds(70); t += TimeSpan.FromMilliseconds(250))
            foreach (var row in source.Sweep(sweep, origin + t)) finder.Process(row);
        var fire = Assert.Single(finder.Snapshot(), c => c.ChannelHz == 154_430_000);
        Assert.Equal(("Ops", "Operations", "FM", "Fire dispatch"), (fire.Band, fire.Service, fire.Modulation, fire.SuggestedName));
    }
}

public class OverloadTests
{
    private static SpectrumRow Row(int i, Action<float[]>? shape = null)
    {
        // 1 MHz in 5 kHz bins, noise near -100 dB.
        var db = new float[200];
        var random = new Random(i);
        for (var k = 0; k < db.Length; k++) db[k] = -100 + (float)random.NextDouble() * 2;
        shape?.Invoke(db);
        return new SpectrumRow(new DateTime(2026, 12, 3).AddSeconds(i), 450_000_000, 5_000, db);
    }

    private static SignalFinder Finder() => new(new SweepSettings(450_000_000, 451_000_000, 5_000));

    [Fact]
    public void A_quiet_band_with_a_few_signals_is_fine()
    {
        var f = Finder();
        for (var i = 0; i < 60; i++) f.Process(Row(i, db => { db[40] = -55; db[120] = -60; }));
        Assert.Null(f.Overload);
    }

    [Fact]
    public void Levels_at_full_scale_warn_and_the_warning_clears_once_they_drop()
    {
        var f = Finder();
        for (var i = 0; i < 20; i++) f.Process(Row(i, db => db[100] = -3));
        Assert.Contains("top of the receiver's range", f.Overload?.Message);
        for (var i = 20; i < 60; i++) f.Process(Row(i, db => db[100] = -40));
        Assert.Null(f.Overload);
    }

    [Fact]
    public void Many_strong_peaks_packed_together_warn()
    {
        var f = Finder();
        // Ten narrow peaks 30 dB up in one MHz: mixing products, not ten real users.
        for (var i = 0; i < 30; i++) f.Process(Row(i, db => { for (var k = 5; k < 200; k += 20) db[k] = -65; }));
        Assert.Contains("packed close together", f.Overload?.Message);
        Assert.Contains("Lower the gain", f.Overload?.Message);
    }

    [Fact]
    public void The_simulated_sweep_does_not_look_overloaded()
    {
        var t = TimeSpan.Zero;
        var source = new SimulatedSpectrumSource(new SimulatedScanner("SDS200", () => t));
        var sweep = new SweepSettings(88_000_000, 174_000_000, 25_000);
        var finder = new SignalFinder(sweep);
        var origin = new DateTime(2026, 12, 3, 12, 0, 0);
        for (; t < TimeSpan.FromSeconds(30); t += TimeSpan.FromMilliseconds(250))
            foreach (var row in source.Sweep(sweep, origin + t)) finder.Process(row);
        Assert.Null(finder.Overload);
    }
}

public class SignalStoreTests
{
    private static CandidateInfo Info(long hz, string name = "Signal") => new(hz, hz + 300, 11_000, -61.5f, 32f,
        new DateTime(2026, 12, 3, 10, 0, 0), new DateTime(2026, 12, 3, 11, 30, 5), 7, 40, 120, TimeSpan.FromSeconds(95), true,
        "VHF high", "VHF high band", "NFM", name, "Comes and goes: voice traffic?", CandidateStatus.New);

    private static void WithStore(Action<SignalStore, string> test)
    {
        var dir = Directory.CreateTempSubdirectory("smc-signals-");
        try
        {
            var path = Path.Combine(dir.FullName, "signals.db");
            using (var store = new SignalStore(path)) test(store, path);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Keeps_sweeps_and_their_signals_with_what_the_user_added()
    {
        WithStore((store, path) =>
        {
            var sweep = new SweepSettings(136_000_000, 174_000_000, 5_000);
            var id = store.BeginSweep(new DateTime(2026, 12, 3, 10, 0, 0), "HackRF", sweep, "United States");
            store.SaveSignals(id, [
                new SavedSignal(Info(154_430_000, "VHF high 154.4300"), "Fire dispatch", "CTCSS 156.7", "Heard 3 s · CTCSS 156.7", false, @"C:\rec\a.wav"),
                new SavedSignal(Info(155_340_000), "", "", "", true, null, "P25 control channel · NAC 293"),
            ]);
            var listed = Assert.Single(store.ListSweeps());
            Assert.Equal((id, "HackRF", 136_000_000L, 174_000_000L, 5_000.0, "United States", 2), (listed.Id, listed.Source, listed.StartHz, listed.StopHz, listed.BinHz, listed.BandPlan, listed.Signals));
            Assert.Null(listed.Ended);
            Assert.Equal("2026-12-03 10:00 · 136-174 MHz · HackRF · 2 signals", listed.ToString());

            var loaded = store.LoadSignals(id);
            Assert.Equal(2, loaded.Count);
            var fire = loaded[0];
            Assert.Equal(("Fire dispatch", "CTCSS 156.7", "Heard 3 s · CTCSS 156.7", false, @"C:\rec\a.wav"), (fire.Name, fire.Tone, fire.Heard, fire.Digital, fire.ClipPath));
            Assert.Equal(Info(154_430_000, "VHF high 154.4300") with { IsOn = false, Periods = fire.Info.Periods }, fire.Info);
            Assert.True(loaded[1].Digital);
            Assert.Equal("", fire.Classified);
            Assert.Equal("P25 control channel · NAC 293", loaded[1].Classified);
            Assert.Null(loaded[1].ClipPath);

            // Saving again replaces the set and can mark the end; a later save without an end keeps it.
            store.SaveSignals(id, [loaded[1]], new DateTime(2026, 12, 3, 11, 30, 0));
            store.SaveSignals(id, [loaded[1]]);
            listed = Assert.Single(store.ListSweeps());
            Assert.Equal(1, listed.Signals);
            Assert.Equal(new DateTime(2026, 12, 3, 11, 30, 0), listed.Ended);
            Assert.Single(store.LoadSignals(id));
        });
    }

    [Fact]
    public void Reopens_the_file_and_deletes_a_sweep_with_its_signals()
    {
        var dir = Directory.CreateTempSubdirectory("smc-signals-");
        try
        {
            var path = Path.Combine(dir.FullName, "signals.db");
            long first, second;
            using (var store = new SignalStore(path))
            {
                first = store.BeginSweep(DateTime.Now, "Simulated", new SweepSettings(150_000_000, 160_000_000, 5_000), "United States");
                second = store.BeginSweep(DateTime.Now, "Simulated", new SweepSettings(450_000_000, 470_000_000, 6_250), "United States");
                store.SaveSignals(first, [new SavedSignal(Info(154_430_000), "A", "", "", false, null)]);
                store.SaveSignals(second, [new SavedSignal(Info(462_562_500), "B", "", "", false, null)]);
            }
            using (var store = new SignalStore(path))
            {
                Assert.Equal([second, first], store.ListSweeps().Select(s => s.Id));
                store.DeleteSweep(first);
                Assert.Equal(second, Assert.Single(store.ListSweeps()).Id);
                Assert.Empty(store.LoadSignals(first));
                Assert.Equal("B", Assert.Single(store.LoadSignals(second)).Name);
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void Keeps_only_the_newest_sweeps()
    {
        WithStore((store, _) =>
        {
            var sweep = new SweepSettings(150_000_000, 160_000_000, 5_000);
            var ids = Enumerable.Range(0, SignalStore.Keep + 3).Select(i => store.BeginSweep(DateTime.Now, "Simulated", sweep, "United States")).ToList();
            var kept = store.ListSweeps();
            Assert.Equal(SignalStore.Keep, kept.Count);
            Assert.Equal(ids[^1], kept[0].Id);
            Assert.DoesNotContain(kept, k => k.Id == ids[0]);
        });
    }
}

public class FrequencyWindowTests
{
    private static readonly FrequencyWindow All = new(136_000_000, 174_000_000);

    [Fact]
    public void Zooming_keeps_the_point_under_the_mouse_still()
    {
        var zoomed = All.ZoomAt(155_000_000, 0.25, All, 50_000);
        Assert.Equal(9_500_000, zoomed.SpanHz, 1);
        // 155 MHz was half way along; it still is.
        Assert.Equal(0.5, (155_000_000 - zoomed.StartHz) / zoomed.SpanHz, 6);
        Assert.Equal(All, zoomed.ZoomAt(155_000_000, 100, All, 50_000));
    }

    [Fact]
    public void Zoom_stays_inside_the_sweep_and_above_the_smallest_span()
    {
        var edge = All.ZoomAt(136_100_000, 0.1, All, 50_000);
        Assert.True(edge.StartHz >= All.StartHz);
        var tiny = All.ZoomAt(150_000_000, 1e-9, All, 50_000);
        Assert.Equal(50_000, tiny.SpanHz, 1);
        Assert.True(tiny.Contains(150_000_000));
        var off = new FrequencyWindow(170_000_000, 180_000_000).Within(All, 50_000);
        Assert.Equal(new FrequencyWindow(164_000_000, 174_000_000), off);
    }

    [Fact]
    public void A_dragged_range_works_either_way_round()
    {
        Assert.Equal(new FrequencyWindow(150_000_000, 152_000_000), FrequencyWindow.Between(152_000_000, 150_000_000, All, 50_000));
        var narrow = FrequencyWindow.Between(150_000_000, 150_010_000, All, 50_000);
        Assert.Equal(50_000, narrow.SpanHz, 1);
        Assert.Equal(150_005_000, narrow.CenterHz, 1);
    }
}
