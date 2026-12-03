using System.Globalization;

namespace ScannerMaster.Sdr;

/// <summary>One slice of a sweep: power in dB for equal-width bins starting at <see cref="StartHz"/>.</summary>
public sealed record SpectrumRow(DateTime Time, long StartHz, double BinHz, float[] Db)
{
    public long EndHz => StartHz + (long)Math.Round(BinHz * Db.Length);

    /// <summary>Centre frequency of bin <paramref name="i"/>.</summary>
    public double CenterOf(int i) => StartHz + (i + 0.5) * BinHz;
}

/// <summary>
/// The CSV line format shared by hackrf_sweep, rtl_power and soapy_power (its default rtl_power format):
/// <c>date, time, hz_low, hz_high, hz_bin_width, num_samples, dB, dB, …</c>. hackrf_sweep gives the time
/// with microseconds; rtl_power to the second. Neither writes a header line.
/// </summary>
public static class SweepCsv
{
    /// <summary>Parses one line; false for anything that isn't a data row (blank, header, tool chatter).</summary>
    public static bool TryParse(string? line, out SpectrumRow row)
    {
        row = null!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        var f = line.Split(',');
        if (f.Length < 7) return false;
        var stamp = $"{f[0].Trim()} {f[1].Trim()}";
        if (!DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)) return false;
        if (!double.TryParse(f[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var low)) return false;
        if (!double.TryParse(f[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var high)) return false;
        if (!double.TryParse(f[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var bin) || bin <= 0) return false;
        var db = new float[f.Length - 6];
        for (var i = 0; i < db.Length; i++)
        {
            if (!float.TryParse(f[i + 6], NumberStyles.Float, CultureInfo.InvariantCulture, out db[i])) return false;
            if (float.IsNaN(db[i]) || float.IsInfinity(db[i])) db[i] = -150;
        }
        // rtl_power's "Hz step" can be a rounded value; the span is the reliable figure.
        if (high > low) bin = (high - low) / db.Length;
        row = new SpectrumRow(time, (long)Math.Round(low), bin, db);
        return true;
    }

    /// <summary>Writes a row back in the same format (used for saving a sweep).</summary>
    public static string Format(SpectrumRow row)
    {
        var c = CultureInfo.InvariantCulture;
        var parts = new List<string>(row.Db.Length + 6)
        {
            row.Time.ToString("yyyy-MM-dd", c),
            row.Time.ToString("HH:mm:ss.ffffff", c),
            row.StartHz.ToString(c),
            row.EndHz.ToString(c),
            row.BinHz.ToString("0.##", c),
            "0",
        };
        parts.AddRange(row.Db.Select(d => d.ToString("0.##", c)));
        return string.Join(", ", parts);
    }
}
