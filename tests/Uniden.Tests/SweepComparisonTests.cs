using ScannerMaster.Sdr;

namespace Uniden.Tests;

public class SweepComparisonTests
{
    private static readonly (long, long, double) Vhf = (150_000_000, 160_000_000, 5_000);

    private static ComparedSignal Sig(long hz, double duty = 0.1, float snr = 30, int visits = 100, string tone = "") =>
        new(new CandidateInfo(hz, hz, 10_000, -60, snr, DateTime.Today, DateTime.Today, 1, (int)Math.Round(duty * visits), visits, TimeSpan.Zero, false,
            "VHF high", "", "NFM", "", "", CandidateStatus.New), tone);

    [Fact]
    public void Marks_new_gone_and_the_same()
    {
        var result = SweepComparison.Compare(
            [Sig(154_430_000), Sig(155_340_000)], Vhf,
            [Sig(154_430_000), Sig(154_280_000)], Vhf);
        Assert.Equal([(154_280_000L, ChangeKind.New), (154_430_000L, ChangeKind.Same), (155_340_000L, ChangeKind.Gone)],
            result.Changes.Select(c => (c.ChannelHz, c.Kind)));
        Assert.Equal("1 new, 1 gone, 0 changed, 1 the same", result.Summary);
        Assert.Equal(("New", "Gone", ""), (result.Changes[0].Label, result.Changes[2].Label, result.Changes[1].Label));
    }

    [Fact]
    public void Matches_a_signal_that_moved_by_less_than_a_bin()
    {
        // Same transmitter, snapped a raster step apart by a coarser sweep.
        var result = SweepComparison.Compare([Sig(154_430_000)], (150_000_000, 160_000_000, 12_500), [Sig(154_437_500)], Vhf);
        Assert.Equal(ChangeKind.Same, Assert.Single(result.Changes).Kind);
        // Each signal is used once: two close signals don't both match one.
        var two = SweepComparison.Compare([Sig(154_430_000)], Vhf, [Sig(154_430_000), Sig(154_432_500)], Vhf);
        Assert.Equal([ChangeKind.Same, ChangeKind.New], two.Changes.Select(c => c.Kind));
    }

    [Fact]
    public void Says_what_changed()
    {
        Assert.Equal("Busier: 10% → 45%; 8 dB stronger",
            SweepComparison.Differences(Sig(1, duty: 0.10, snr: 22), Sig(1, duty: 0.45, snr: 30)).Replace(" %", "%"));
        Assert.Equal("Quieter: 60% → 20%",
            SweepComparison.Differences(Sig(1, duty: 0.6), Sig(1, duty: 0.2)).Replace(" %", "%"));
        Assert.Equal("7 dB weaker", SweepComparison.Differences(Sig(1, snr: 30), Sig(1, snr: 23)));
        Assert.Equal("Tone CTCSS 100.0 → DCS 023", SweepComparison.Differences(Sig(1, tone: "CTCSS 100.0"), Sig(1, tone: "DCS 023")));
        // Small changes, a tone only on one side, or too few visits to judge: no change.
        Assert.Equal("", SweepComparison.Differences(Sig(1, duty: 0.10, snr: 30), Sig(1, duty: 0.20, snr: 34)));
        Assert.Equal("", SweepComparison.Differences(Sig(1, tone: ""), Sig(1, tone: "CTCSS 100.0")));
        Assert.Equal("", SweepComparison.Differences(Sig(1, duty: 0.1, visits: 5), Sig(1, duty: 0.9, visits: 5)));
        Assert.Equal("", SweepComparison.Differences(Sig(1, duty: 0.70), Sig(1, duty: 0.95)));   // busy both times
    }

    [Fact]
    public void Compares_only_the_range_both_swept()
    {
        var result = SweepComparison.Compare(
            [Sig(152_000_000), Sig(158_000_000)], (150_000_000, 156_000_000, 5_000),
            [Sig(154_000_000), Sig(159_000_000)], (153_000_000, 160_000_000, 5_000));
        // 152 was outside this sweep, so it isn't gone; 159 was outside the earlier one, so it isn't new.
        Assert.Equal([(154_000_000L, ChangeKind.New), (159_000_000L, ChangeKind.NotCovered)], result.Changes.Select(c => (c.ChannelHz, c.Kind)));
        Assert.Equal("Outside the other sweep", result.Changes[1].Label);
        Assert.DoesNotContain(result.Changes, c => c.ChannelHz == 158_000_000);
    }
}
