using System.Globalization;

namespace ScannerMaster.Sdr;

/// <summary>
/// Repeated, unattended sweeps: each run lasts <see cref="RunFor"/> and a run starts every <see cref="Every"/>
/// (start to start), optionally only between <see cref="From"/> and <see cref="To"/> each day. A window may wrap
/// past midnight (22:00-06:00). Times are local.
/// </summary>
public sealed record SweepSchedule(TimeSpan RunFor, TimeSpan Every, TimeOnly? From = null, TimeOnly? To = null)
{
    public static readonly TimeSpan MinRun = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxEvery = TimeSpan.FromDays(1);

    public bool HasWindow => From is { } f && To is { } t && f != t;

    /// <summary>Why the schedule can't be used, or null.</summary>
    public string? Problem() =>
        RunFor < MinRun ? "Run each sweep for at least a minute."
        : Every < RunFor ? "Start runs no more often than each run lasts."
        : Every > MaxEvery ? "Start a run at least once a day."
        : (From is null) != (To is null) ? "Give both times of day, or neither."
        : null;

    /// <summary>True when <paramref name="t"/> is inside the daily window (always, without one).</summary>
    public bool InWindow(DateTime t)
    {
        if (!HasWindow) return true;
        var now = TimeOnly.FromDateTime(t);
        var (from, to) = (From!.Value, To!.Value);
        return from < to ? now >= from && now < to : now >= from || now < to;
    }

    /// <summary>
    /// When the next run should start: right away for the first run, else one <see cref="Every"/> after the last
    /// run started (or now, if that has passed), moved on to the window's next opening when it falls outside it.
    /// </summary>
    public DateTime NextStart(DateTime? lastStart, DateTime now)
    {
        var due = lastStart is { } last && last + Every > now ? last + Every : now;
        if (InWindow(due)) return due;
        var opening = due.Date + From!.Value.ToTimeSpan();
        return opening > due ? opening : opening.AddDays(1);
    }

    /// <summary>When a run that started at <paramref name="started"/> should stop.</summary>
    public DateTime StopAt(DateTime started) => started + RunFor;

    /// <summary>Reads a time of day as "14:30", "9:05" or "0930"; null for empty text; false if not understood.</summary>
    public static bool TryParseTime(string? text, out TimeOnly? time)
    {
        time = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (TimeOnly.TryParseExact(text.Trim(), ["H:mm", "HH:mm", "HHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
        {
            time = t;
            return true;
        }
        return false;
    }
}
