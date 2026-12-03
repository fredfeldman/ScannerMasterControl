using System.Buffers.Binary;
using NAudio.Wave;
using Uniden.Audio;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Simulator;

namespace Uniden.Tests;

public class StickyCallsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private static CallRecord Tg(string tg, double from, double to, string? unit = null, int? rssi = null, string system = "County P25") =>
        new(T0.AddSeconds(from), T0.AddSeconds(to), system, "Police", $"TG {tg}", tg, unit, "Law Dispatch", 851_062_500, rssi);

    private static CallRecord Conv(string channel, long hz, SubAudio? tone, double from, double? to, string system = "County") =>
        new(T0.AddSeconds(from), to is { } t ? T0.AddSeconds(t) : null, system, "Fire", channel, null, null, "Fire Dispatch", hz, -70, tone);

    /// <summary>Plays transmissions through the merger as the scanner tab does; returns the logged lines.</summary>
    private static List<CallRecord> Run(StickyCalls sticky, params CallRecord[] transmissions)
    {
        var logged = new List<CallRecord>();
        foreach (var tx in transmissions)
        {
            if (sticky.Start(tx with { End = null }).Closed is { } closed) logged.Add(closed);
            var (line, logNow) = sticky.End(tx);
            if (logNow) logged.Add(line);
        }
        if (sticky.Close() is { } last) logged.Add(last);
        return logged;
    }

    [Fact]
    public void Same_talkgroup_within_the_delay_updates_one_line()
    {
        var sticky = new StickyCalls(enabled: true, TimeSpan.FromSeconds(2));
        var lines = Run(sticky,
            Tg("1001", 0, 3, unit: "7001", rssi: -80),
            Tg("1001", 4.5, 6, unit: "7002", rssi: -65),   // the reply, 1.5 s later
            Tg("1001", 7, 9, unit: "7001", rssi: -90));     // and back again

        var line = Assert.Single(lines);
        Assert.Equal(T0, line.Start);
        Assert.Equal(T0.AddSeconds(9), line.End);
        Assert.Equal(TimeSpan.FromSeconds(9), line.Duration);
        Assert.Equal("7001, 7002", line.UnitId);
        Assert.Equal(-65, line.MaxRssi);
        Assert.Equal("1001", line.TalkgroupId);
    }

    [Fact]
    public void A_different_talkgroup_starts_a_new_line_and_closes_the_open_one()
    {
        var sticky = new StickyCalls(enabled: true, TimeSpan.FromSeconds(2));
        sticky.Start(Tg("1001", 0, 3) with { End = null });
        sticky.End(Tg("1001", 0, 3));
        Assert.True(sticky.IsHanging);

        var start = sticky.Start(Tg("1002", 3.5, 5) with { End = null });   // inside the delay, other talkgroup
        Assert.False(start.Continues);
        Assert.Equal("1001", start.Closed?.TalkgroupId);
        Assert.Equal(T0.AddSeconds(3), start.Closed?.End);

        Assert.Equal(["1001", "1002"], Run(new StickyCalls(true), Tg("1001", 0, 3), Tg("1002", 3.5, 5)).Select(l => l.TalkgroupId));
        // Same talkgroup number on another system is another talkgroup too.
        Assert.Equal(2, Run(new StickyCalls(true), Tg("1001", 0, 3), Tg("1001", 3.5, 5, system: "State P25")).Count);
        // A different conventional channel, even on the same frequency with no tones known.
        Assert.Equal(2, Run(new StickyCalls(true), Conv("Fire Disp", 154_430_000, null, 0, 2), Conv("Fire Tac", 154_430_000, null, 2.5, 4)).Count);
        Assert.Equal(2, Run(new StickyCalls(true), Conv("Fire Disp", 154_430_000, null, 0, 2), Conv("Fire Disp", 154_280_000, null, 2.5, 4)).Count);
    }

    [Fact]
    public void After_the_delay_the_same_talkgroup_starts_a_new_line()
    {
        var lines = Run(new StickyCalls(true, TimeSpan.FromSeconds(2)), Tg("1001", 0, 3), Tg("1001", 5.5, 7));
        Assert.Equal([T0, T0.AddSeconds(5.5)], lines.Select(l => l.Start));

        // Expire closes the open line once the delay has run out, without waiting for the next call.
        var sticky = new StickyCalls(true, TimeSpan.FromSeconds(2));
        sticky.Start(Tg("1001", 0, 3) with { End = null });
        sticky.End(Tg("1001", 0, 3));
        Assert.Null(sticky.Expire(T0.AddSeconds(4.9)));
        Assert.Equal(T0.AddSeconds(3), sticky.Expire(T0.AddSeconds(5))?.End);
        Assert.Null(sticky.Line);
    }

    [Fact]
    public void Expire_closes_the_line_when_the_scanner_shows_another_system()
    {
        var sticky = new StickyCalls(true, TimeSpan.FromSeconds(5));
        sticky.Start(Tg("1001", 0, 3) with { End = null });
        sticky.End(Tg("1001", 0, 3));
        var sameTg = ScannerInfo.Parse("""<ScannerInfo><System Name="County P25" Index="1"/><TGID Name="TG 1001" Index="5" TGID="TGID:1001"/><Property Mute="Mute"/></ScannerInfo>""", T0.AddSeconds(3.5));
        Assert.Null(sticky.Expire(sameTg.Received, sameTg));   // still in its delay on the talkgroup
        var scanning = ScannerInfo.Parse("""<ScannerInfo><System Name="County" Index="2"/><Property Mute="Mute"/></ScannerInfo>""", T0.AddSeconds(4));
        Assert.NotNull(sticky.Expire(scanning.Received, scanning));
    }

    [Fact]
    public void Tone_arriving_late_on_an_analog_channel_keeps_one_line()
    {
        var pl = SubAudio.Ctcss(156.7);
        var sticky = new StickyCalls(true, TimeSpan.FromSeconds(2));
        // First key-up: carrier first (no tone), then the tone is decoded.
        Assert.False(sticky.Start(Conv("Fire Dispatch", 154_430_000, null, 0, null)).Continues);
        sticky.Update(Conv("Fire Dispatch", 154_430_000, pl, 0, null));
        sticky.End(Conv("Fire Dispatch", 154_430_000, pl, 0, 2.2));
        // Second key-up: seen again without the tone at first, and under the favorites' untoned entry for the frequency.
        Assert.True(sticky.Start(Conv("154.4300", 154_430_000, null, 3, null)).Continues);
        sticky.End(Conv("154.4300", 154_430_000, null, 3, 5));
        // Third: carrier only, the scanner never decoded the tone.
        Assert.True(sticky.Start(Conv("Fire Dispatch", 154_430_000, null, 6, null)).Continues);
        sticky.End(Conv("Fire Dispatch", 154_430_000, null, 6, 7));

        var line = sticky.Close()!;
        Assert.Equal("Fire Dispatch", line.Channel);   // the toned entry's name wins
        Assert.Equal(pl, line.Tone);
        Assert.Equal(TimeSpan.FromSeconds(7), line.Duration);

        // Untoned first, toned second: the line takes the toned entry's name.
        var turned = Run(new StickyCalls(true), Conv("154.4300", 154_430_000, null, 0, 2), Conv("Fire Dispatch", 154_430_000, pl, 2.5, 4));
        Assert.Equal("Fire Dispatch", Assert.Single(turned).Channel);

        // Two different tones on one frequency are two users: two lines.
        Assert.Equal(2, Run(new StickyCalls(true), Conv("Fire Dispatch", 154_430_000, pl, 0, 2), Conv("Fire Dispatch", 154_430_000, SubAudio.Dcs(23), 2.5, 4)).Count);
    }

    [Fact]
    public void Switched_off_every_transmission_is_its_own_line()
    {
        var lines = Run(new StickyCalls(enabled: false), Tg("1001", 0, 3), Tg("1001", 3.5, 5), Tg("1001", 5.2, 6));
        Assert.Equal(3, lines.Count);
        Assert.All(lines, l => Assert.NotNull(l.End));
    }

    [Fact]
    public void Simulated_scanner_conversations_become_one_line_each_with_the_tone()
    {
        // Walk a simulated SDS200 through one whole rotation of its favorites, as the scanner tab would.
        var clock = TimeSpan.Zero;
        var sim = new SimulatedScanner("SDS200", () => clock) { KeyUpGaps = true };
        List<CallRecord> Follow(bool enabled)
        {
            clock = TimeSpan.Zero;
            var tracker = new CallTracker();
            var sticky = new StickyCalls(enabled);
            var lines = new List<CallRecord>();
            tracker.CallStarted += c => { if (sticky.Start(c).Closed is { } l) lines.Add(l); };
            tracker.CallUpdated += c => sticky.Update(c);
            tracker.CallEnded += c => { var (l, now) = sticky.End(c); if (now) lines.Add(l); };
            for (; clock < TimeSpan.FromSeconds(60); clock += TimeSpan.FromMilliseconds(250))
            {
                var xml = sim.Push();
                var info = ScannerInfo.Parse(xml[(xml.IndexOf('\r') + 1)..], T0 + clock);
                tracker.Observe(info);
                if (sticky.Expire(info.Received, info) is { } l) lines.Add(l);
            }
            tracker.Flush(T0 + clock);
            if (sticky.Close() is { } last) lines.Add(last);
            return lines;
        }

        var plain = Follow(enabled: false);
        var merged = Follow(enabled: true);

        var fire = merged.Where(l => l.Channel == "Fire Dispatch").ToList();
        Assert.NotEmpty(fire);
        Assert.All(fire, l => Assert.Equal(SubAudio.Ctcss(156.7), l.Tone));
        Assert.All(fire, l => Assert.InRange(l.Duration!.Value.TotalSeconds, 4.5, 5.5));   // both key-ups and the gap
        Assert.Equal(2 * fire.Count, plain.Count(l => l.Channel == "Fire Dispatch"));     // without it: a line per key-up
        // A trunked conversation: one line with both talking units.
        Assert.Contains(merged, l => l.TalkgroupId is not null && l.UnitId?.Contains(", ") == true);
        // APRS bursts and each channel still get their own lines, in order.
        Assert.Equal(merged.Count, merged.Zip(merged.Skip(1)).Count(p => p.First.Channel != p.Second.Channel) + 1);
    }
}

public sealed class StickyRecordingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smc-sticky-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Pause_and_resume_keep_one_file_without_the_gap()
    {
        var src = new ManualAudioSource();
        using var rec = new CallAudioRecorder(src, _dir, TimeSpan.FromMilliseconds(200));
        var path = rec.Begin(new CallRecord(DateTimeOffset.Now, null, "S", "D", "Ch", "1", null, null, null, null));
        src.Push(1000, 1);                    // first key-up
        Assert.Equal(path, rec.Pause());
        src.Push(100, 0);                     // gap shorter than the pre-roll: those 100 ms come back as pre-roll
        Assert.True(rec.Resume());
        src.Push(500, 2);                     // second key-up
        rec.Pause();
        src.Push(2000, 0);                    // a long gap: only the last 200 ms come back
        rec.Resume();
        src.Push(300, 3);
        Assert.Equal(path, rec.End());
        Assert.False(rec.Resume());

        using var wav = new WaveFileReader(path);
        Assert.Equal(1.0 + 0.1 + 0.5 + 0.2 + 0.3, wav.TotalTime.TotalSeconds, 2);
        var buf = new byte[(int)wav.Length];
        wav.ReadExactly(buf);
        short At(double s) => BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan((int)(s * 8000) * 2));
        Assert.Equal(1, At(0.5));
        Assert.Equal(0, At(1.05));
        Assert.Equal(2, At(1.3));
        Assert.Equal(3, At(2.05));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
