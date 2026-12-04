using ScannerMaster.Sdr;
using Xunit;

namespace Uniden.Tests;

public class SweepScheduleTests
{
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0);

    private static SweepSchedule Every(int runMinutes, int everyMinutes, string? from = null, string? to = null)
    {
        Assert.True(SweepSchedule.TryParseTime(from, out var f));
        Assert.True(SweepSchedule.TryParseTime(to, out var t));
        return new SweepSchedule(TimeSpan.FromMinutes(runMinutes), TimeSpan.FromMinutes(everyMinutes), f, t);
    }

    [Fact]
    public void Runs_start_every_interval_from_the_last_start()
    {
        var s = Every(15, 60);
        Assert.Null(s.Problem());
        Assert.Equal(Noon, s.NextStart(null, Noon));
        Assert.Equal(Noon.AddMinutes(15), s.StopAt(Noon));
        Assert.Equal(Noon.AddHours(1), s.NextStart(Noon, Noon.AddMinutes(15)));
        // A run that overran (or a late wake-up) starts the next one straight away.
        Assert.Equal(Noon.AddMinutes(70), s.NextStart(Noon, Noon.AddMinutes(70)));
    }

    [Fact]
    public void A_daily_window_moves_runs_to_its_next_opening()
    {
        var s = Every(10, 30, "22:00", "06:00");
        Assert.True(s.HasWindow);
        Assert.False(s.InWindow(Noon));
        Assert.True(s.InWindow(Noon.Date.AddHours(23)));
        Assert.True(s.InWindow(Noon.Date.AddHours(5).AddMinutes(59)));
        Assert.False(s.InWindow(Noon.Date.AddHours(6)));
        Assert.Equal(Noon.Date.AddHours(22), s.NextStart(null, Noon));
        // The last run of the night: the next one waits for tomorrow evening.
        var last = Noon.Date.AddDays(1).AddHours(5).AddMinutes(45);
        Assert.Equal(Noon.Date.AddDays(1).AddHours(22), s.NextStart(last, last.AddMinutes(10)));

        var day = Every(5, 60, "8:00", "1700");
        Assert.Equal(Noon, day.NextStart(null, Noon));
        Assert.Equal(Noon.Date.AddDays(1).AddHours(8), day.NextStart(Noon.Date.AddHours(16).AddMinutes(30), Noon.Date.AddHours(16).AddMinutes(35)));
        Assert.Equal(Noon.Date.AddHours(8), day.NextStart(null, Noon.Date.AddHours(3)));
    }

    [Fact]
    public void Bad_schedules_are_explained()
    {
        Assert.NotNull(Every(0, 10).Problem());
        Assert.NotNull(Every(20, 10).Problem());
        Assert.NotNull(Every(10, 2000).Problem());
        Assert.NotNull(new SweepSchedule(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), new TimeOnly(22, 0)).Problem());
        Assert.Null(Every(5, 5).Problem());
        Assert.False(SweepSchedule.TryParseTime("25:00", out _));
        Assert.False(SweepSchedule.TryParseTime("noon", out _));
        Assert.True(SweepSchedule.TryParseTime(" ", out var none) && none is null);
    }
}
