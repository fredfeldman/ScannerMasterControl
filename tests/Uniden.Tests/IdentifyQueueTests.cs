using ScannerMaster.App.ViewModels;
using ScannerMaster.Sdr;

namespace Uniden.Tests;

public class IdentifyQueueTests
{
    private static CandidateRow Row(long hz, double duty = 0.1, bool on = false, CandidateStatus status = CandidateStatus.New, double bandwidth = 10_000) =>
        new(new CandidateInfo(hz, hz, bandwidth, -60, 30, DateTime.Today, DateTime.Today, 1, (int)(duty * 100), 100, TimeSpan.Zero, on,
            "VHF high", "", "NFM", $"Signal {hz}", "", status));

    [Fact]
    public void Signals_on_the_air_go_first_then_the_busiest()
    {
        var quiet = Row(154_000_000, duty: 0.05);
        var busy = Row(155_000_000, duty: 0.6);
        var onNow = Row(156_000_000, duty: 0.02, on: true);
        var queue = new IdentifyQueue();
        CandidateRow[] rows = [quiet, busy, onNow];
        Assert.Same(onNow, queue.Next(rows));
        queue.Attempted(onNow);
        onNow.Tone = "CTCSS 156.7";
        Assert.Same(busy, queue.Next(rows));
        queue.Attempted(busy);
        busy.Heard = "Heard 4 s · NFM";
        Assert.Same(quiet, queue.Next(rows));
        Assert.Equal(1, queue.Remaining(rows));
    }

    [Fact]
    public void Known_ignored_broadcast_and_identified_signals_are_skipped()
    {
        var known = Row(154_430_000, status: CandidateStatus.Known);
        var ignored = Row(155_000_000, status: CandidateStatus.Ignored);
        var broadcast = Row(98_100_000, bandwidth: 180_000);
        var digital = Row(851_012_500);
        digital.Digital = true;
        var queue = new IdentifyQueue();
        Assert.Null(queue.Next([known, ignored, broadcast, digital]));
        Assert.Equal(0, queue.Remaining([known, ignored, broadcast, digital]));
    }

    [Fact]
    public void Nothing_heard_is_tried_again_after_the_others_up_to_three_times()
    {
        var a = Row(154_000_000, duty: 0.5);
        var b = Row(155_000_000, duty: 0.1);
        CandidateRow[] rows = [a, b];
        var queue = new IdentifyQueue();
        var order = new List<CandidateRow>();
        while (queue.Next(rows) is { } next)
        {
            order.Add(next);
            queue.Attempted(next);
            next.Heard = "Nothing heard (will try again)";
        }
        Assert.Equal([a, b, a, b, a, b], order);
        Assert.Equal(IdentifyQueue.MaxAttempts, queue.AttemptsAt(a.ChannelHz));
        Assert.Equal(2, queue.Tried);
        Assert.Equal(0, queue.Remaining(rows));
    }

    [Fact]
    public void The_selected_signals_can_include_known_ones()
    {
        var known = Row(154_430_000, status: CandidateStatus.Known);
        var other = Row(155_000_000);
        var ignored = Row(156_000_000, status: CandidateStatus.Ignored);
        var queue = new IdentifyQueue([known.ChannelHz, ignored.ChannelHz]);
        Assert.Same(known, queue.Next([known, other, ignored]));
        queue.Attempted(known);
        known.Heard = "Heard 2 s";
        Assert.Null(queue.Next([known, other, ignored]));
    }

    [Theory]
    [InlineData("", "", false, false)]
    [InlineData("CTCSS 100.0", "", false, true)]
    [InlineData("", "Heard 12 s · NFM · -61 dBm", false, true)]
    [InlineData("", "Nothing heard · NFM", false, false)]
    [InlineData("", "Stopped", false, false)]
    [InlineData("", "", true, true)]
    public void What_counts_as_heard(string tone, string heard, bool digital, bool expected)
    {
        var r = Row(154_000_000);
        r.Tone = tone;
        r.Heard = heard;
        r.Digital = digital;
        Assert.Equal(expected, IdentifyQueue.WasHeard(r));
    }
}
