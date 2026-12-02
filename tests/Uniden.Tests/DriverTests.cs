using ScannerMaster.Drivers;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Simulator;
using Uniden.Simulator.Devices;

namespace Uniden.Tests;

public class DriverTests
{
    private static readonly ScannerSessionOptions Fast = new() { QueryTimeout = TimeSpan.FromSeconds(3), QueryRetries = 0 };

    /// <summary>A clock parked inside the first call that matches, so polls see a steady state.</summary>
    private static SimulatedScanner At(string model, Func<SimActivity, bool> when)
    {
        var t = TimeSpan.Zero;
        var probe = new SimulatedScanner(model, () => t);
        while (!when(probe.Now())) t += TimeSpan.FromMilliseconds(250);
        var at = t + TimeSpan.FromMilliseconds(100);
        return new SimulatedScanner(model, () => at);
    }

    private static async Task<ScannerSession> ConnectAsync(SimulatedScanner sim)
    {
        var family = sim.Info.Family;
        var session = new ScannerSession(() => ScannerFamily.CreateBridge(family, SimulatedDevices.Create(sim)!)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        return session;
    }

    [Theory]
    [InlineData("BCD996P2")]
    [InlineData("BCD325P2")]
    [InlineData("BC125AT")]
    [InlineData("IC-R8600")]
    [InlineData("IC-R30")]
    [InlineData("AR-DV1")]
    [InlineData("TRX-1")]
    [InlineData("TRX-2")]
    public async Task Identifies_and_reports_a_conventional_call(string model)
    {
        var sim = At(model, a => a.Receiving && !a.Channel.IsTalkgroup && !a.Channel.Aprs);
        await using var session = await ConnectAsync(sim);
        Assert.Equal(model, session.Identity!.Model);
        if (model is "AR-DV1" or "TRX-1" or "TRX-2") Assert.Equal(sim.Now().Channel.Name, (await session.GetScannerInfoAsync()).ChannelName);

        var info = await session.GetScannerInfoAsync();
        var a = sim.Now();
        Assert.True(info.IsReceiving);
        Assert.Equal(a.Channel.FrequencyHz, info.FrequencyHz);
        Assert.NotNull(info.ChannelName);
        if (sim.Info.Family == "uniden-legacy")
        {
            Assert.Equal(a.Channel.Name, info.ChannelName);
            Assert.Equal(a.System.Name, info.System?.Name);
        }
    }

    [Theory]
    [InlineData("BCD996P2")]
    [InlineData("IC-R8600")]
    [InlineData("AR-DV1")]
    [InlineData("TRX-2")]
    public async Task Idle_is_not_receiving(string model)
    {
        var sim = At(model, a => !a.Receiving);
        await using var session = await ConnectAsync(sim);
        Assert.False((await session.GetScannerInfoAsync()).IsReceiving);
    }

    [Fact]
    public async Task Legacy_trunked_call_carries_the_talkgroup()
    {
        var sim = At("BCD996P2", a => a.Receiving && a.Channel.IsTalkgroup);
        await using var session = await ConnectAsync(sim);
        var info = await session.GetScannerInfoAsync();
        Assert.Equal(sim.Now().Channel.Tgid.ToString(), info.TalkgroupId);
        Assert.Equal(sim.Now().Channel.Name, info.ChannelName);
    }

    [Theory]
    [InlineData("BCD996P2")]
    [InlineData("BC125AT")]   // needs program mode for VOL/SQL
    [InlineData("IC-R8600")]
    [InlineData("AR-DV1")]
    public async Task Volume_and_squelch_round_trip(string model)
    {
        var sim = new SimulatedScanner(model);
        await using var session = await ConnectAsync(sim);
        await session.QueryPlainAsync(UnidenCommands.SetVolume(29));
        Assert.Equal(29, Replies.Volume(await session.QueryPlainAsync(UnidenCommands.GetVolume)));
        await session.QueryPlainAsync(UnidenCommands.SetVolume(0));
        Assert.Equal(0, Replies.Volume(await session.QueryPlainAsync(UnidenCommands.GetVolume)));
        Assert.Equal(0, sim.Volume);
        await session.QueryPlainAsync("SQL,19");
        Assert.Equal(19, sim.Squelch);
    }

    [Fact]
    public async Task Pushes_status_and_answers_list_requests()
    {
        var sim = new SimulatedScanner("BCD325P2");
        await using var session = new ScannerSession(() => ScannerFamily.CreateBridge("uniden-legacy", SimulatedDevices.Create(sim)!)!, Fast);
        await session.SetPushIntervalAsync(100);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var pushed = new TaskCompletionSource<ScannerInfo>();
        session.StatusReceived += i => pushed.TrySetResult(i);
        await pushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, session.ParseErrors);

        var lists = await session.GetListAsync(GltListType.FavoritesLists);
        Assert.Empty(lists.Items);
        await session.QueryPlainAsync("KEY,H,P");
    }

    [Fact]
    public async Task Whistler_talkgroup_call_keeps_one_name_and_has_no_volume()
    {
        var sim = At("TRX-2", a => a.Receiving && a.Channel.IsTalkgroup);
        await using var session = await ConnectAsync(sim);
        var names = new HashSet<string?>();
        var tgids = new HashSet<string?>();
        var tracker = new CallTracker();
        CallRecord? call = null;
        tracker.CallUpdated += c => call = c;
        tracker.CallStarted += c => call = c;
        for (var i = 0; i < 4; i++)
        {
            var info = await session.GetScannerInfoAsync();
            tracker.Observe(info);
            if (!string.IsNullOrEmpty(info.TalkgroupId)) tgids.Add(info.TalkgroupId);
            names.Add(info.ChannelName);
        }
        // The screen flips between name and number; the call keeps one name and gets its number.
        Assert.Equal([sim.Now().Channel.Name], names);
        Assert.Equal([sim.Now().Channel.Tgid.ToString()], tgids);
        Assert.Equal(sim.Now().Channel.Tgid.ToString(), call!.TalkgroupId);
        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync(UnidenCommands.GetVolume));
    }

    [Fact]
    public async Task Whistler_keys_are_sent()
    {
        var sim = new SimulatedScanner("TRX-1");
        var device = new WhistlerDevice(sim);
        await using var session = new ScannerSession(() => ScannerFamily.CreateBridge("whistler", device)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await session.QueryPlainAsync("KEY,>,P");
        await session.QueryPlainAsync("KEY,5,P");
        await session.GetScannerInfoAsync();   // K has no reply: make sure the bytes got there
        Assert.Equal(new byte[] { 40, 31 }, device.KeysPressed);
    }

    [Fact]
    public void Aor_dialects_and_meters()
    {
        Assert.Equal(AorDriver.Dialect.ArDv1, AorDriver.DetectDialect("VR1512A", "RX VFA RF0145.12500 ST000.01 MD000 LM1201"));
        Assert.Equal(AorDriver.Dialect.Ar5001D, AorDriver.DetectDialect("VER-C1.00 D1.00", "VA RF0145125000 ST000100a AU0 MD00"));
        Assert.Equal(AorDriver.Dialect.Ar8x00, AorDriver.DetectDialect("VR0101", "VF RF0145125000 ST010000 AU0 MD1 AT0"));
        Assert.Equal(145_125_000, AorDriver.Frequency("0145.12500"));
        Assert.Equal(145_125_000, AorDriver.Frequency("0145125000"));
        Assert.Equal("P25", AorDriver.ModeName(AorDriver.Dialect.ArDv1, "500"));
        Assert.Equal("AM", AorDriver.ModeName(AorDriver.Dialect.ArDv1, "001"));
        Assert.Equal("NFM", AorDriver.ModeName(AorDriver.Dialect.Ar8x00, "1"));
        Assert.Equal((true, 5), AorDriver.Meter(AorDriver.Dialect.Ar5001D, "LM FF"));
        Assert.False(AorDriver.Meter(AorDriver.Dialect.Ar5001D, "LM%10").Open);
        Assert.False(AorDriver.Meter(AorDriver.Dialect.Ar8x00, "LM%045").Open);
        Assert.False(AorDriver.Meter(AorDriver.Dialect.Ar8x00, "LM045%").Open);
        Assert.True(AorDriver.Meter(AorDriver.Dialect.Ar8x00, "LM045").Open);
        Assert.False(AorDriver.Meter(AorDriver.Dialect.ArDv1, "LM0000").Open);
        var s = AorDriver.Parse(AorDriver.Dialect.ArDv1, "RX MS0003 RF0154.43000 ST000.01 MD000 LM2001 TTFire Dispatch ", null);
        Assert.Equal(("Scan", "Fire Dispatch", 154_430_000L, true), (s.Mode, s.Channel, s.FrequencyHz!.Value, s.Receiving));
    }

    [Fact]
    public async Task Icom_scan_keys_and_unsupported_keys()
    {
        var sim = new SimulatedScanner("IC-R8600");
        await using var session = await ConnectAsync(sim);
        await session.QueryPlainAsync("KEY,H,P");
        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync("KEY,M,P"));
    }

    [Fact]
    public void Icom_bcd_and_meter()
    {
        Assert.Equal(145_125_000, IcomCivDriver.FromBcd(IcomDevice.FrequencyBcd(145_125_000)));
        Assert.Equal(1_234_567_890, IcomCivDriver.FromBcd(IcomDevice.FrequencyBcd(1_234_567_890)));
        Assert.Equal(new byte[] { 0x02, 0x55 }, IcomCivDriver.LevelBcd(255));
        Assert.Equal(-73, IcomCivDriver.SMeterToDbm(120));
        Assert.Equal(-13, IcomCivDriver.SMeterToDbm(241));
    }

    [Fact]
    public void Legacy_glg_frequency_or_talkgroup()
    {
        Assert.Equal((154_430_000L, (string?)null), UnidenLegacyDriver.FrequencyOrTalkgroup("01544300"));
        Assert.Equal(((long?)null, "1001"), UnidenLegacyDriver.FrequencyOrTalkgroup("1001"));
        Assert.Equal(((long?)null, "8-1234"), UnidenLegacyDriver.FrequencyOrTalkgroup("8-1234"));
    }

    [Fact]
    public async Task Driver_failure_drops_the_connection_and_the_session_reconnects()
    {
        var sim = new SimulatedScanner("BCD996P2");
        var devices = new List<UnidenLegacyDevice>();
        var session = new ScannerSession(() =>
        {
            var d = new UnidenLegacyDevice(sim);
            devices.Add(d);
            return ScannerFamily.CreateBridge("uniden-legacy", d)!;
        }, new ScannerSessionOptions { QueryTimeout = TimeSpan.FromSeconds(3), QueryRetries = 0, ReconnectDelays = [TimeSpan.FromMilliseconds(50)] });
        await using var _ = session;
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await devices[0].DisposeAsync();   // "unplug"
        await Assert.ThrowsAnyAsync<Exception>(() => session.GetScannerInfoAsync());
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (devices.Count < 2 || session.State != ConnectionState.Connected)
        {
            Assert.True(DateTime.UtcNow < deadline, "did not reconnect");
            await Task.Delay(20);
        }
    }
}
