using ScannerMaster.Sdr;
using ScannerMaster.Sdr.RtlSdr;
using Xunit;

namespace Uniden.Tests;

public sealed class RtlSdrSweepTests
{
    [Theory]
    [InlineData(5_000, 1_800_000u, 360)]
    [InlineData(12_500, 1_800_000u, 144)]
    [InlineData(1_000, 1_800_000u, 1800)]
    [InlineData(250_000, 2_000_000u, 8)]
    public void Picks_a_rate_that_is_a_whole_number_of_bins(double bin, uint rate, int size) =>
        Assert.Equal((rate, size), RtlSdrSweepSource.Plan(bin));

    [Fact]
    public void Rejects_bins_it_cant_make() =>
        Assert.Throws<IOException>(() => RtlSdrSweepSource.Plan(400_000));

    private static (float[] I, float[] Q) Tone(int n, double rate, double offsetHz, double amplitude = 0.5)
    {
        var i = new float[n];
        var q = new float[n];
        var rng = new Random(1);
        for (var k = 0; k < n; k++)
        {
            var phase = 2 * Math.PI * offsetHz * k / rate;
            i[k] = (float)(amplitude * Math.Cos(phase) + 0.3 + (rng.NextDouble() - 0.5) * 0.002);   // + a DC offset
            q[k] = (float)(amplitude * Math.Sin(phase) - 0.2 + (rng.NextDouble() - 0.5) * 0.002);
        }
        return (i, q);
    }

    [Fact]
    public void Steps_cover_the_range_once_and_a_tone_lands_on_its_frequency()
    {
        var s = new SweepSettings(150_000_000, 155_000_000, 5_000);
        var (rate, size) = RtlSdrSweepSource.Plan(s.BinHz);
        var math = new RtlSweepMath(s, rate, size);

        var rows = new List<SpectrumRow>();
        foreach (var center in math.Centers)
        {
            var (i, q) = Tone(size * math.Averages, rate, 0);   // nothing but DC
            rows.Add(math.Row(center, i, q, DateTime.Now)!);
        }
        Assert.Equal(s.StartHz, rows[0].StartHz);
        Assert.Equal(s.StopHz, rows[^1].EndHz);
        for (var r = 1; r < rows.Count; r++) Assert.Equal(rows[r - 1].EndHz, rows[r].StartHz);
        Assert.Equal(1000, rows.Sum(r => r.Db.Length));
        // The DC offset is filled in: no bin stands out.
        Assert.All(rows, r => Assert.True(r.Db.Max() - r.Db.Min() < 20, $"{r.Db.Max()} vs {r.Db.Min()}"));

        // A carrier 152.3 MHz lands in the bin holding 152.3 MHz.
        var target = 152_300_000L;
        var step = math.Centers.First(c => Math.Abs(c - target) < rate * RtlSdrSweepSource.Keep / 2);
        var (ti, tq) = Tone(size * math.Averages, rate, target - step + 2_500);   // the bin's middle
        var row = math.Row(step, ti, tq, DateTime.Now)!;
        var peak = Array.IndexOf(row.Db, row.Db.Max());
        Assert.Equal(target + 2_500, row.CenterOf(peak), 1.0);
        Assert.True(row.Db[peak] > row.Db.Where((_, k) => Math.Abs(k - peak) > 3).Max() + 30);
    }
}
