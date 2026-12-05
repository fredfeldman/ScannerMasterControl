using ScannerMaster.Sdr;
using Xunit;

namespace Uniden.Tests;

public class BandPlanRegionTests
{
    [Fact]
    public void Every_built_in_plan_is_listed_and_survives_a_trip_through_json()
    {
        Assert.Equal(["United States", "Canada", "United Kingdom", "Europe (CEPT)", "Australia"], BandPlan.BuiltIn.Select(p => p.Name));
        foreach (var plan in BandPlan.BuiltIn)
        {
            Assert.NotEmpty(plan.Presets);
            var again = BandPlan.FromJson(plan.ToJson());
            Assert.Equal(plan.Segments.Count, again.Segments.Count);
            Assert.Equal(plan.Channels.Count, again.Channels.Count);
            // Every named channel is its own snap target.
            foreach (var c in plan.Channels) Assert.Equal(c.Hz, plan.Snap(c.Hz));
        }
    }

    [Theory]
    [InlineData("United Kingdom", 446_006_250, "PMR446 1")]
    [InlineData("United Kingdom", 446_193_750, "PMR446 16")]
    [InlineData("United Kingdom", 27_781_250, "UK CB 19")]
    [InlineData("Europe (CEPT)", 433_500_000, "LPD 18")]
    [InlineData("Europe (CEPT)", 156_800_000, "Marine 16")]
    [InlineData("Europe (CEPT)", 161_600_000, "Marine 20 (coast)")]
    [InlineData("Australia", 476_425_000, "UHF CB 1")]
    [InlineData("Australia", 476_437_500, "UHF CB 41")]
    [InlineData("Australia", 477_400_000, "UHF CB 40")]
    [InlineData("Australia", 156_375_000, "Marine 67")]
    [InlineData("Canada", 162_400_000, "Weatheradio WX2")]
    [InlineData("Canada", 160_215_000, "AAR 07")]
    public void Regional_channels_are_named(string plan, long hz, string name) =>
        Assert.Equal(name, BandPlan.BuiltIn.Single(p => p.Name == plan).ChannelName(hz));

    [Fact]
    public void Every_plan_offers_military_air_and_6_m()
    {
        foreach (var plan in BandPlan.BuiltIn)
        {
            Assert.Contains(plan.Presets, p => p.StartHz == 225_000_000 && p.StopHz == 400_000_000);
            Assert.Contains(plan.Presets, p => p.StartHz == 50_000_000 && p.Name.StartsWith("6 m"));
            Assert.Equal("Military air", plan.SegmentFor(243_000_000)?.Name);
            Assert.Equal("6 m amateur", plan.SegmentFor(51_500_000)?.Name);
            Assert.Equal("6 m SSB/CW", plan.SegmentFor(50_125_000)?.Name);
            Assert.Equal(50_125_000, plan.Snap(50_125_400));
        }
        Assert.Equal(52_525_000, BandPlan.UnitedStates.Snap(52_526_000));   // 6 m FM calling
    }

    [Fact]
    public void European_rasters_snap_to_their_own_channels()
    {
        var uk = BandPlan.UnitedKingdom;
        Assert.Equal(97_700_000, uk.Snap(97_712_000));        // FM broadcast every 100 kHz
        Assert.Equal(118_010_000, uk.Snap(118_008_000));      // aviation 8.33 kHz (118.0083), quoted to 5 kHz
        Assert.Equal(453_412_500, uk.Snap(453_410_000));      // UHF land mobile, 12.5 kHz
        Assert.Equal("TETRA", uk.SegmentFor(390_000_000)?.Name);
        Assert.Equal(118_025_000, BandPlan.Australia.Snap(118_031_000));   // Australian air band, 25 kHz
    }
}
