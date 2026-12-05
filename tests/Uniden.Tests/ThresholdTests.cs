using ScannerMaster.Sdr;
using Xunit;

namespace Uniden.Tests;

public class ThresholdTests
{
    /// <summary>Sweeps 150-152 MHz in 5 kHz bins: Gaussian noise of the given spread around -90 dB, plus two carriers.</summary>
    private static SignalFinder Sweep(float noiseSpreadDb, int rows = 20, float thresholdDb = 10)
    {
        var sweep = new SweepSettings(150_000_000, 152_000_000, 5_000);
        var finder = new SignalFinder(sweep, new FinderSettings(thresholdDb));
        var random = new Random(7);
        var t = new DateTime(2026, 12, 5, 12, 0, 0);
        for (var n = 0; n < rows; n++)
        {
            var db = new float[400];
            for (var i = 0; i < db.Length; i++)
            {
                var gauss = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
                db[i] = -90 + noiseSpreadDb * (float)gauss;
            }
            db[100] = -50;   // 40 dB up
            db[300] = -78;   // 12 dB up
            finder.Process(new SpectrumRow(t.AddSeconds(n), sweep.StartHz, sweep.BinHz, db));
        }
        return finder;
    }

    [Fact]
    public void Auto_suits_the_noise()
    {
        var smooth = Sweep(0.5f).SuggestThreshold();
        var jumpy = Sweep(3f).SuggestThreshold();
        Assert.Equal(6, smooth);                 // never below 6 dB
        Assert.InRange(jumpy!.Value, 10, 14);    // about four times the 3 dB spread
        Assert.Null(new SignalFinder(new SweepSettings(150_000_000, 152_000_000, 5_000)).SuggestThreshold());   // nothing swept yet
    }

    [Fact]
    public void The_threshold_decides_which_carriers_are_found()
    {
        var low = Sweep(0.5f, thresholdDb: 6).Snapshot();
        Assert.Contains(low, c => c.ChannelHz == 150_500_000 || Math.Abs(c.ChannelHz - 150_502_500) < 5_000);
        Assert.Equal(2, low.Count);
        Assert.All(low, c => Assert.True(c.SnrDb >= 6));
        var high = Sweep(0.5f, thresholdDb: 20).Snapshot();
        Assert.Single(high);
        Assert.True(high[0].SnrDb > 35);
    }
}
