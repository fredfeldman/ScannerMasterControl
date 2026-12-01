using System.Text;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Transport;

namespace Uniden.Tests;

public class CallTrackerTests
{
    private static IEnumerable<ScannerInfo> RealPushes()
    {
        var framer = new UnidenFramer();
        return framer.Push(Encoding.UTF8.GetString(TestData.PsiStream))
            .Where(UnidenLink.IsPush)
            .Select(f => ScannerInfo.Parse(f.Text, f.Time));
    }

    [Fact]
    public void Real_stream_yields_well_formed_calls()
    {
        var tracker = new CallTracker();
        var ended = new List<CallRecord>();
        var started = 0;
        tracker.CallStarted += _ => started++;
        tracker.CallEnded += ended.Add;

        foreach (var info in RealPushes()) tracker.Observe(info);
        tracker.Flush(DateTimeOffset.UtcNow);

        Assert.True(ended.Count >= 5, $"expected several calls in the capture, got {ended.Count}");
        Assert.Equal(started, ended.Count);
        Assert.All(ended, c =>
        {
            Assert.NotNull(c.Channel);
            Assert.NotNull(c.TalkgroupId);
            Assert.True(c.End >= c.Start);
        });
        Assert.Contains(ended, c => c.Channel == "AlnPD Disp 1" && c.TalkgroupId == "502");
        Assert.Contains(ended, c => c.Department == "Dallas Fire Rescue" && c.UnitId is not null);
    }

    private static ScannerInfo Snap(bool rx, string channel = "Ch", string? uid = null, int rssi = -100, int seconds = 0) =>
        ScannerInfo.Parse(
            $"""<ScannerInfo Mode="Trunk Scan"><System Name="S" Index="1"/><TGID Name="{channel}" Index="5" TGID="TGID:1"/>""" +
            (uid is null ? "<UnitID/>" : $"""<UnitID U_Id="UID:{uid}"/>""") +
            $"""<Property Mute="{(rx ? "Unmute" : "Mute")}" Rssi="{rssi}"/></ScannerInfo>""",
            DateTimeOffset.UnixEpoch.AddSeconds(seconds));

    [Fact]
    public void Unit_change_splits_call_and_late_uid_and_rssi_update_it()
    {
        var t = new CallTracker();
        var ended = new List<CallRecord>();
        var updates = 0;
        t.CallEnded += ended.Add;
        t.CallUpdated += _ => updates++;

        t.Observe(Snap(true, uid: null, rssi: -110, seconds: 0));
        t.Observe(Snap(true, uid: "7", rssi: -100, seconds: 1));    // UID arrives late: same call
        t.Observe(Snap(true, uid: "7", rssi: -105, seconds: 2));    // weaker: no update
        t.Observe(Snap(true, uid: "8", seconds: 3));                // different unit: new call
        t.Observe(Snap(false, seconds: 5));
        t.Observe(Snap(false, seconds: 6));                         // idle: nothing

        Assert.Equal(1, updates);
        Assert.Equal(2, ended.Count);
        Assert.Equal(("7", -100, TimeSpan.FromSeconds(3)), (ended[0].UnitId, ended[0].MaxRssi, ended[0].Duration!.Value));
        Assert.Equal(("8", TimeSpan.FromSeconds(2)), (ended[1].UnitId, ended[1].Duration!.Value));
        Assert.Null(t.Current);
    }

    [Fact]
    public void Channel_change_while_receiving_starts_a_new_call()
    {
        var t = new CallTracker();
        var ended = new List<CallRecord>();
        t.CallEnded += ended.Add;

        t.Observe(Snap(true, channel: "A"));
        t.Observe(Snap(true, channel: "B", seconds: 2));

        Assert.Single(ended);
        Assert.Equal("A", ended[0].Channel);
        Assert.Equal("B", t.Current?.Channel);
    }
}
