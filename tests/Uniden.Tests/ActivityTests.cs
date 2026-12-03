using Microsoft.Data.Sqlite;
using ScannerMaster.Sdr;
using Uniden.Simulator;

namespace Uniden.Tests;

public class ActivityTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 13, 30, 0);
    private static DateTime At(double seconds) => T0.AddSeconds(seconds);

    [Fact]
    public void Sightings_close_together_are_one_period()
    {
        var r = new ActivityRecorder();
        foreach (var s in new[] { 0, 1, 2 }) r.Visit(true, At(s));
        r.Visit(false, At(3));
        r.Visit(true, At(4.5));    // 2.5 s after the last sighting: the same call
        r.Visit(false, At(5));
        r.Visit(false, At(9));
        r.Visit(true, At(10));     // 5.5 s later: a new one
        r.Visit(true, At(10.25));
        Assert.Equal([new OnPeriod(At(0), At(4.5)), new OnPeriod(At(10), At(10.25))], r.ToArray());
    }

    [Fact]
    public void Keeps_only_the_newest_periods()
    {
        var r = new ActivityRecorder();
        for (var i = 0; i < ActivityRecorder.MaxPeriods + 5; i++)
        {
            r.Visit(true, At(i * 10));
            r.Visit(false, At(i * 10 + 1));
        }
        var periods = r.ToArray();
        Assert.Equal(ActivityRecorder.MaxPeriods, periods.Length);
        Assert.Equal(At(50), periods[0].Start);
    }

    [Fact]
    public void Timeline_shares_out_time_on_the_air()
    {
        OnPeriod[] periods = [new(At(0), At(30)), new(At(75), At(75))];
        var cells = ActivityProfile.Timeline(periods, At(0), At(100), 4, TimeSpan.FromSeconds(5));
        Assert.Equal([1.0, 0.2, 0, 0.2], cells.Select(c => Math.Round(c, 3)));
        Assert.Empty(ActivityProfile.Timeline(periods, At(0), At(100), 0, TimeSpan.Zero));
        Assert.All(ActivityProfile.Timeline(periods, At(10), At(0), 3, TimeSpan.Zero), c => Assert.Equal(0, c));
    }

    [Fact]
    public void Busy_by_hour_counts_only_the_hours_watched()
    {
        // Watched 13:30-15:30. On 13:40-13:50 and 15:00-15:06, and one sighting at 14:20 drawn as a 30 s pass.
        OnPeriod[] periods = [new(At(600), At(1200)), new(At(1800 + 1200), At(1800 + 1200)), new(At(5400), At(5760))];
        var (busy, calls) = ActivityProfile.ByHour(periods, At(0), At(7200), TimeSpan.FromSeconds(30));
        Assert.Equal(600 / 1800.0, busy[13], 6);
        Assert.Equal(30 / 3600.0, busy[14], 6);
        Assert.Equal(360 / 1800.0, busy[15], 6);
        Assert.True(double.IsNaN(busy[12]));
        Assert.True(double.IsNaN(busy[16]));
        Assert.Equal((1, 1, 1, 0), (calls[13], calls[14], calls[15], calls[16]));
    }

    [Fact]
    public void Busy_by_hour_wraps_past_midnight()
    {
        var from = new DateTime(2026, 12, 3, 23, 0, 0);
        OnPeriod[] periods = [new(from.AddMinutes(50), from.AddMinutes(70))];
        var (busy, calls) = ActivityProfile.ByHour(periods, from, from.AddHours(2), TimeSpan.Zero);
        Assert.Equal(10 / 60.0, busy[23], 6);
        Assert.Equal(10 / 60.0, busy[0], 6);
        Assert.Equal(1, calls[23]);
        Assert.Equal(0, calls[0]);
    }

    [Fact]
    public void The_finder_records_when_each_signal_was_on()
    {
        var t = TimeSpan.Zero;
        var source = new SimulatedSpectrumSource(new SimulatedScanner("SDS200", () => t));
        var sweep = new SweepSettings(849_000_000, 854_000_000, 6_250);
        var finder = new SignalFinder(sweep);
        var origin = new DateTime(2026, 12, 3, 12, 0, 0);
        for (; t < TimeSpan.FromSeconds(160); t += TimeSpan.FromMilliseconds(250))
            foreach (var row in source.Sweep(sweep, origin + t)) finder.Process(row);
        Assert.Equal(origin, finder.FirstRowTime);
        Assert.Equal(origin + TimeSpan.FromMilliseconds(159_750), finder.LastRowTime);

        var found = finder.Snapshot();
        // The control channel never stops: one period covering the whole run.
        var control = Assert.Single(found, c => c.ChannelHz == 851_012_500);
        var only = Assert.Single(control.Periods);
        Assert.True(only.Length > TimeSpan.FromSeconds(150));
        Assert.Equal(250, control.Revisit.TotalMilliseconds, 1);
        // Voice channels come and go: a period per call, all inside the run.
        var voice = found.Where(c => c.ChannelHz is 851_062_500 or 851_112_500 or 851_162_500).ToList();
        Assert.NotEmpty(voice);
        Assert.All(voice, v =>
        {
            Assert.Equal(v.Hits, v.Periods.Count);
            Assert.All(v.Periods, p => Assert.InRange(p.Start, origin, origin.AddSeconds(160)));
        });
    }

    [Fact]
    public void Periods_and_the_time_watched_are_kept_in_the_store()
    {
        var dir = Directory.CreateTempSubdirectory("smc-activity-");
        try
        {
            var path = Path.Combine(dir.FullName, "signals.db");
            OnPeriod[] periods = [new(At(0), At(12.345)), new(At(600), At(600))];
            var info = new CandidateInfo(154_430_000, 154_430_000, 10_000, -60, 30, At(0), At(600), 2, 50, 400, TimeSpan.FromSeconds(13), false,
                "VHF high", "", "NFM", "x", "", CandidateStatus.New) { Periods = periods, Revisit = TimeSpan.FromSeconds(1.5) };
            using (var store = new SignalStore(path))
            {
                var id = store.BeginSweep(DateTime.Now, "CSV", new SweepSettings(150_000_000, 160_000_000, 5_000), "United States");
                store.SaveSignals(id, [new SavedSignal(info, "", "", "", false, null)], null, (At(-60), At(900)));
                store.SaveSignals(id, [new SavedSignal(info, "", "", "", false, null)]);   // no times: keeps the ones saved
            }
            using (var store = new SignalStore(path))
            {
                var sweep = Assert.Single(store.ListSweeps());
                Assert.Equal((At(-60), At(900)), (sweep.FirstRow, sweep.LastRow));
                var loaded = Assert.Single(store.LoadSignals(sweep.Id)).Info;
                Assert.Equal(periods, loaded.Periods);
                Assert.Equal(TimeSpan.FromSeconds(1.5), loaded.Revisit);
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void A_signals_db_from_1_13_is_upgraded_in_place()
    {
        var dir = Directory.CreateTempSubdirectory("smc-activity-");
        try
        {
            var path = Path.Combine(dir.FullName, "signals.db");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE sweeps (id INTEGER PRIMARY KEY AUTOINCREMENT, started TEXT NOT NULL, ended TEXT, source TEXT NOT NULL, start_hz INTEGER NOT NULL,
                        stop_hz INTEGER NOT NULL, bin_hz REAL NOT NULL, band_plan TEXT NOT NULL, signals INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE signals (sweep_id INTEGER NOT NULL REFERENCES sweeps(id) ON DELETE CASCADE, channel_hz INTEGER NOT NULL, measured_hz INTEGER NOT NULL,
                        bandwidth_hz REAL NOT NULL, peak_db REAL NOT NULL, snr_db REAL NOT NULL, first_seen TEXT NOT NULL, last_seen TEXT NOT NULL, hits INTEGER NOT NULL,
                        on_visits INTEGER NOT NULL, visits INTEGER NOT NULL, on_time_s REAL NOT NULL, band TEXT NOT NULL, service TEXT NOT NULL, modulation TEXT NOT NULL,
                        suggested TEXT NOT NULL, hint TEXT NOT NULL, status TEXT NOT NULL, name TEXT NOT NULL, tone TEXT NOT NULL, heard TEXT NOT NULL,
                        digital INTEGER NOT NULL, clip_path TEXT, PRIMARY KEY (sweep_id, channel_hz));
                    INSERT INTO sweeps (started, ended, source, start_hz, stop_hz, bin_hz, band_plan, signals)
                        VALUES ('2026-12-03T10:00:00.0000000', '2026-12-03T11:00:00.0000000', 'HackRF', 150000000, 160000000, 5000, 'United States', 1);
                    INSERT INTO signals VALUES (1, 154430000, 154430100, 10000, -60, 30, '2026-12-03T10:01:00.0000000', '2026-12-03T10:59:00.0000000', 4, 40, 400,
                        60, 'VHF high', '', 'NFM', 'VHF high 154.4300', '', 'New', 'Fire', 'CTCSS 156.7', '', 0, NULL);
                    """;
                cmd.ExecuteNonQuery();
            }
            using var store = new SignalStore(path);
            var sweep = Assert.Single(store.ListSweeps());
            Assert.Null(sweep.FirstRow);
            var old = Assert.Single(store.LoadSignals(sweep.Id));
            Assert.Equal(("Fire", "CTCSS 156.7"), (old.Name, old.Tone));
            Assert.Empty(old.Info.Periods);
            Assert.Equal(TimeSpan.Zero, old.Info.Revisit);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
