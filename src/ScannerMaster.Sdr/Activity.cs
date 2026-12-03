namespace ScannerMaster.Sdr;

/// <summary>A stretch of time a signal was on the air (a single sighting has Start == End).</summary>
public readonly record struct OnPeriod(DateTime Start, DateTime End)
{
    public TimeSpan Length => End - Start;
}

/// <summary>
/// Builds a signal's on-air periods from the finder's visits: sightings less than <see cref="MergeGap"/>
/// apart are one period, so a call heard on every pass is one period, not hundreds. The oldest
/// periods are dropped beyond <see cref="MaxPeriods"/> (a signal that flickers at the threshold all night).
/// </summary>
public sealed class ActivityRecorder
{
    public static readonly TimeSpan MergeGap = TimeSpan.FromSeconds(3);
    public const int MaxPeriods = 10_000;

    private readonly List<OnPeriod> _periods = [];
    private bool _open;

    public int Count => _periods.Count;

    public void Visit(bool on, DateTime time)
    {
        if (!on)
        {
            _open = false;
            return;
        }
        if (_periods.Count > 0 && (_open || time - _periods[^1].End <= MergeGap) && time >= _periods[^1].Start)
        {
            var last = _periods[^1];
            if (time > last.End) _periods[^1] = last with { End = time };
        }
        else
        {
            _periods.Add(new OnPeriod(time, time));
            if (_periods.Count > MaxPeriods) _periods.RemoveRange(0, _periods.Count - MaxPeriods);
        }
        _open = true;
    }

    public OnPeriod[] ToArray() => [.. _periods];
}

/// <summary>When a signal is busy, worked out from its on-air periods over the time the sweep was watching.</summary>
public static class ActivityProfile
{
    /// <summary>
    /// A period's length as drawn and counted: a single sighting stands for one pass of the sweep
    /// (<paramref name="minimum"/>), since the signal was on for at least about that long.
    /// </summary>
    public static (DateTime Start, DateTime End) Span(OnPeriod p, TimeSpan minimum) =>
        p.Length >= minimum ? (p.Start, p.End) : (p.Start, p.Start + minimum);

    /// <summary>
    /// Share of time on the air in each of <paramref name="cells"/> equal slices of <paramref name="from"/>..<paramref name="to"/>.
    /// </summary>
    public static double[] Timeline(IReadOnlyList<OnPeriod> periods, DateTime from, DateTime to, int cells, TimeSpan minimum)
    {
        var result = new double[Math.Max(0, cells)];
        if (cells <= 0 || to <= from) return result;
        var cell = (to - from).Ticks / (double)cells;
        foreach (var p in periods)
        {
            var (a, b) = Span(p, minimum);
            var s = Math.Max(a.Ticks, from.Ticks) - from.Ticks;
            var e = Math.Min(b.Ticks, to.Ticks) - from.Ticks;
            if (e < s) continue;
            if (e == s) e = s + 1;
            for (var i = (int)(s / cell); i < cells && i * cell < e; i++)
            {
                var lo = Math.Max(s, i * cell);
                var hi = Math.Min(e, (i + 1) * cell);
                if (hi > lo) result[i] += (hi - lo) / cell;
            }
        }
        for (var i = 0; i < cells; i++) result[i] = Math.Min(1, result[i]);
        return result;
    }

    /// <summary>
    /// For each hour of the day (0-23, local time): the share of the watched time the signal was on, and
    /// how many times it came on. Hours the sweep never watched are NaN.
    /// </summary>
    public static (double[] Busy, int[] Calls) ByHour(IReadOnlyList<OnPeriod> periods, DateTime from, DateTime to, TimeSpan minimum)
    {
        var watched = new double[24];
        var on = new double[24];
        var calls = new int[24];
        AddByHour(from, to, watched);
        foreach (var p in periods)
        {
            var (a, b) = Span(p, minimum);
            if (b < from || a > to) continue;
            AddByHour(a < from ? from : a, b > to ? to : b, on);
            calls[a.Hour]++;
        }
        var busy = new double[24];
        for (var h = 0; h < 24; h++) busy[h] = watched[h] <= 0 ? double.NaN : Math.Min(1, on[h] / watched[h]);
        return (busy, calls);
    }

    /// <summary>Adds the seconds of <paramref name="from"/>..<paramref name="to"/> falling in each hour of the day.</summary>
    private static void AddByHour(DateTime from, DateTime to, double[] seconds)
    {
        var t = from;
        while (t < to)
        {
            var next = new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, t.Kind).AddHours(1);
            var end = next < to ? next : to;
            seconds[t.Hour] += (end - t).TotalSeconds;
            t = end;
        }
    }
}
