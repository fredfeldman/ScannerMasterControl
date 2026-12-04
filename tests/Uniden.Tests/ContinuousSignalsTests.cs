using ScannerMaster.Sdr;
using Uniden.Simulator;
using Xunit;

namespace Uniden.Tests;

public class ContinuousSignalsTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 12, 0, 0);

    private static CandidateInfo Signal(long hz, double bandwidth = 10_000, double duty = 1, float spread = 1, string band = "800 MHz",
        string service = "800 MHz public safety/trunked", int visits = 100) =>
        new(hz, hz, bandwidth, -60, 30, T0, T0.AddMinutes(5), duty >= 0.9 ? 1 : 8, (int)Math.Round(visits * duty), visits,
            TimeSpan.FromMinutes(5 * duty), true, band, service, "NFM", "", "", CandidateStatus.New) { LevelSpreadDb = spread };

    [Fact]
    public void Continuous_signals_are_sorted_by_width_steadiness_and_band()
    {
        Assert.Equal(ContinuousKind.ControlChannel, ContinuousSignals.Classify(Signal(851_012_500), 6_250));
        Assert.Equal(ContinuousKind.None, ContinuousSignals.Classify(Signal(851_012_500, duty: 0.4), 6_250));
        Assert.Equal(ContinuousKind.None, ContinuousSignals.Classify(Signal(851_012_500, visits: 5), 6_250));
        // A level that swings is a data link or a fading carrier, not called a control channel.
        Assert.Equal(ContinuousKind.Data, ContinuousSignals.Classify(Signal(851_012_500, spread: 6), 6_250));
        // Older saved sweeps don't know the spread.
        Assert.Equal(ContinuousKind.ControlChannel, ContinuousSignals.Classify(Signal(851_012_500, spread: -1), 6_250));
        Assert.Equal(ContinuousKind.Carrier, ContinuousSignals.Classify(Signal(155_037_500, bandwidth: 5_000, band: "VHF high", service: "VHF high band"), 5_000));
        Assert.Equal(ContinuousKind.Broadcast, ContinuousSignals.Classify(Signal(162_550_000, 16_000, band: "NOAA weather", service: "Weather"), 5_000));
        Assert.Equal(ContinuousKind.Broadcast, ContinuousSignals.Classify(Signal(95_500_000, 180_000, band: "FM broadcast", service: "FM broadcast"), 25_000));
        Assert.Equal(ContinuousKind.Data, ContinuousSignals.Classify(Signal(144_390_000, 16_000, band: "2 m amateur", service: "Amateur 2 m"), 5_000));
        Assert.Equal(ContinuousKind.Data, ContinuousSignals.Classify(Signal(152_000_000, 50_000, band: "VHF high", service: "VHF high band"), 5_000));
    }

    [Fact]
    public void Control_channels_and_nearby_traffic_group_into_systems()
    {
        List<CandidateInfo> signals =
        [
            Signal(851_012_500),
            Signal(851_537_500),                     // alternate control channel of the same system
            Signal(851_062_500, duty: 0.2),
            Signal(853_000_000, duty: 0.1),
            Signal(860_000_000, duty: 0.1),          // too far from either control channel
            Signal(770_506_250, band: "700 MHz", service: "700 MHz public safety"),
            Signal(770_556_250, duty: 0.3, band: "700 MHz", service: "700 MHz public safety"),
            Signal(851_200_000, duty: 0.2) with { Status = CandidateStatus.Ignored },
        ];
        var systems = ContinuousSignals.FindSystems(signals, 6_250);
        Assert.Equal(2, systems.Count);
        Assert.Equal([770_506_250L], systems[0].ControlHz);
        Assert.Equal([770_556_250L], systems[0].VoiceHz);
        Assert.Equal([851_012_500L, 851_537_500L], systems[1].ControlHz);
        Assert.Equal([851_062_500L, 853_000_000L], systems[1].VoiceHz);
        Assert.Equal("System 2 (800 MHz): control 851.0125, 851.5375, 2 other channels", systems[1].Describe());
        Assert.True(systems[1].Contains(853_000_000));
        Assert.False(systems[1].Contains(860_000_000));
    }

    [Fact]
    public void The_simulated_site_shows_as_a_control_channel_and_the_birdie_as_a_carrier()
    {
        var t = TimeSpan.Zero;
        var source = new SimulatedSpectrumSource(new SimulatedScanner("SDS200", () => t));
        var sweep = new SweepSettings(849_000_000, 854_000_000, 5_000);
        var finder = new SignalFinder(sweep);
        for (; t < TimeSpan.FromSeconds(160); t += TimeSpan.FromMilliseconds(250))
            foreach (var row in source.Sweep(sweep, T0 + t)) finder.Process(row);
        var found = finder.Snapshot();
        var control = Assert.Single(found, c => ContinuousSignals.Classify(c, sweep.BinHz) == ContinuousKind.ControlChannel);
        Assert.Equal(851_012_500, control.ChannelHz);
        Assert.InRange(control.LevelSpreadDb, 0, ContinuousSignals.SteadyDb);
        Assert.StartsWith("Continuous and steady", control.Hint);
        var birdie = Assert.Single(found, c => Math.Abs(c.MeasuredHz - SimulatedSpectrumSource.BirdieHz(sweep)) <= 5_000);
        Assert.Equal(ContinuousKind.Carrier, ContinuousSignals.Classify(birdie, sweep.BinHz));
        // The talkgroup calls on the voice channels above it come and go, and join its system.
        var system = Assert.Single(ContinuousSignals.FindSystems(found, sweep.BinHz));
        Assert.Equal([851_012_500L], system.ControlHz);
        Assert.NotEmpty(system.VoiceHz);
        Assert.All(system.VoiceHz, hz => Assert.InRange(hz - 851_012_500, 40_000, 160_000));
    }
}
