using ScannerMaster.App;
using ScannerMaster.Aprs;
using ScannerMaster.Core;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Simulator;

namespace Uniden.Tests;

public class SimulatorTests
{
    private static readonly ScannerSessionOptions Fast = new()
    {
        QueryTimeout = TimeSpan.FromSeconds(2),
        QueryRetries = 0,
    };

    private static ScannerInfo Xml(string reply) => ScannerInfo.Parse(reply[(reply.IndexOf('\r') + 1)..]);

    [Theory]
    [InlineData("SDS100")]
    [InlineData("SDS200")]
    [InlineData("SDS150")]
    public void Answers_like_the_scanner(string model)
    {
        var sim = new SimulatedScanner(model, () => TimeSpan.FromSeconds(1));
        Assert.Equal($"MDL,{model}\r", Assert.Single(sim.Handle("MDL")));
        Assert.StartsWith("VER,Version ", Assert.Single(sim.Handle("VER")));
        Assert.Equal("VOL,OK\r", Assert.Single(sim.Handle("VOL,7")));
        Assert.Equal("VOL,7\r", Assert.Single(sim.Handle("VOL")));
        Assert.Equal("KEY,OK\r", Assert.Single(sim.Handle("KEY,F,P")));
        Assert.NotEqual("KEY,OK\r", Assert.Single(sim.Handle("KEY")));
        Assert.StartsWith("GSI,<XML>,\r", Assert.Single(sim.Handle("GSI")));
        var info = Xml(sim.Push());
        Assert.True(info.IsReceiving);
        Assert.NotNull(info.ChannelName);
    }

    [Theory]
    [InlineData("SDS100", "Sim Handheld")]
    [InlineData("SDS200", "Sim Base Station")]
    [InlineData("SDS150", "Sim Base Station")]
    [InlineData("BCD436HP", "Sim Handheld")]
    [InlineData("BCD536HP", "Sim Base Station")]
    public async Task App_session_connects_streams_status_and_reads_lists(string model, string listName)
    {
        var sim = new SimulatedScanner(model);
        await using var session = new ScannerSession(() => new SimulatorTransport(sim), Fast);
        await session.SetPushIntervalAsync(50);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new ScannerIdentity(model, sim.Version), session.Identity);

        var pushed = new TaskCompletionSource<ScannerInfo>();
        session.StatusReceived += i => pushed.TrySetResult(i);
        var status = await pushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(status.System?.Name);
        Assert.Equal(0, session.ParseErrors);

        var lists = await session.GetListAsync(GltListType.FavoritesLists);
        Assert.Contains(lists.Items, i => i.Name == "Sim Spare");
        var fl = Assert.Single(lists.Items, i => i.Name == listName);
        var read = await LiveListReader.ReadAsync(session, fl);
        Assert.Contains(read.Entries, e => e.Kind == EntryKind.Talkgroup && e.Tgid is not null);
        Assert.Contains(read.Entries, e => e.Name == "APRS 144.390" && e.FrequencyHz == 144_390_000);
    }

    [Fact]
    public void Every_model_has_a_scene_and_conventional_only_models_have_no_talkgroups()
    {
        foreach (var m in SimModels.All)
        {
            var sim = new SimulatedScanner(m.Model);
            Assert.Equal(m.Model, sim.Model);
            var channels = sim.Lists.Where(l => l.Monitor).SelectMany(l => l.Systems).SelectMany(x => x.Departments).SelectMany(d => d.Channels).ToList();
            Assert.Contains(channels, c => c.Aprs);
            Assert.Equal(m.Trunking, channels.Any(c => c.IsTalkgroup));
        }
    }

    [Fact]
    public void Trunked_calls_carry_talkgroup_and_unit()
    {
        var t = TimeSpan.Zero;
        var sim = new SimulatedScanner("SDS200", () => t);
        var seen = false;
        for (var s = 0; s < 120 && !seen; s++, t = TimeSpan.FromSeconds(s))
        {
            var a = sim.Now();
            if (!a.Receiving || a.Channel.Tgid is null) continue;
            var xml = sim.Push();
            var info = Xml(xml);
            Assert.Equal(a.Channel.Tgid.ToString(), info.TalkgroupId);
            Assert.Equal(a.UnitId, info.UnitIdValue);
            seen = true;
        }
        Assert.True(seen);
    }

    [Fact]
    public async Task Simulated_audio_carries_decodable_aprs()
    {
        // Park the clock just inside the APRS call so the audio source plays one packet.
        var t = TimeSpan.Zero;
        var clockSim = new SimulatedScanner("SDS200", () => t);
        while (!(clockSim.Now() is { Receiving: true, Channel.Aprs: true })) t += TimeSpan.FromMilliseconds(250);
        var sim = new SimulatedScanner("SDS200", () => t);

        var decoder = new AprsDecoder(16000);
        var got = new TaskCompletionSource<AprsDecoded>();
        decoder.Decoded += d => got.TrySetResult(d);
        await using var audio = new SimulatedAudioSource(sim);
        audio.DataAvailable += pcm => { lock (decoder) decoder.ProcessPcm16(pcm.Span, 1); };
        await audio.StartAsync(CancellationToken.None);
        var packet = await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.StartsWith("N0SIM", packet.Frame.Source.ToString());
    }
}
