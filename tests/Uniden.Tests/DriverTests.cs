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
    [InlineData("TS-590SG")]
    [InlineData("TH-D74")]
    [InlineData("FT-991A")]
    [InlineData("FT-817")]
    [InlineData("PSR-500")]
    [InlineData("PSR-600")]
    [InlineData("HomePatrol-1")]
    [InlineData("rigctld")]
    [InlineData("Gqrx")]
    public async Task Identifies_and_reports_a_conventional_call(string model)
    {
        var sim = At(model, a => a.Receiving && !a.Channel.IsTalkgroup && !a.Channel.Aprs);
        await using var session = await ConnectAsync(sim);
        Assert.Equal(model == "FT-817" ? "FT-817/857/897" : model, session.Identity!.Model);
        if (model is "PSR-500" or "PSR-600" or "HomePatrol-1")
        {
            var named = await session.GetScannerInfoAsync();
            Assert.Equal(sim.Now().Channel.Name, named.ChannelName);
            Assert.Equal(sim.Now().System.Name, named.System?.Name);
        }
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
    [InlineData("TS-590SG")]
    [InlineData("TH-D74")]
    [InlineData("FT-991A")]
    [InlineData("FT-817")]
    [InlineData("VR-5000")]
    [InlineData("PSR-500")]
    [InlineData("HomePatrol-1")]
    [InlineData("rigctld")]
    [InlineData("Gqrx")]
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
    [InlineData("TS-590SG")]
    [InlineData("TH-D74")]
    [InlineData("FT-991A")]
    [InlineData("HomePatrol-1")]
    [InlineData("rigctld")]
    [InlineData("Gqrx")]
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

    [Fact]
    public async Task Vr5000_reports_signal_and_squelch_and_switches_cat_off()
    {
        var sim = At("VR-5000", a => a.Receiving);
        var device = new YaesuBinaryDevice(sim);
        var session = new ScannerSession(() => ScannerFamily.CreateBridge("yaesu-5byte", device)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("VR-5000", session.Identity!.Model);
        Assert.True(device.CatOn);
        var info = await session.GetScannerInfoAsync();
        Assert.True(info.IsReceiving);
        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync(UnidenCommands.GetVolume));
        await session.DisposeAsync();
        Assert.False(device.CatOn);
    }

    [Theory]
    [InlineData("TS-590SG")]
    [InlineData("FT-991A")]
    public async Task Auto_information_is_off_while_connected_and_restored(string model)
    {
        var sim = new SimulatedScanner(model);
        var device = SimulatedDevices.Create(sim)!;
        int AutoInfo() => device is KenwoodDevice k ? k.AutoInfo : ((YaesuCatDevice)device).AutoInfo;
        var session = new ScannerSession(() => ScannerFamily.CreateBridge(sim.Info.Family, device)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await session.GetScannerInfoAsync();
        Assert.Equal(0, AutoInfo());
        await session.DisposeAsync();
        Assert.Equal(1, AutoInfo());
    }

    [Fact]
    public async Task Kenwood_knob_steps_the_vfo()
    {
        var sim = new SimulatedScanner("TS-590SG");
        var device = new KenwoodDevice(sim);
        await using var session = new ScannerSession(() => ScannerFamily.CreateBridge("kenwood", device)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await session.QueryPlainAsync("KEY,>,P");
        await session.QueryPlainAsync("KEY,<,P");
        await session.GetScannerInfoAsync();
        Assert.Equal(["UP", "DN"], device.Steps);
        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync("KEY,M,P"));
    }

    [Fact]
    public void Kenwood_replies_parse()
    {
        var ts = KenwoodDriver.ParseTs("TS-590SG", "FA00014250000", "MD2", "SM00015", "BY10");
        Assert.Equal((14_250_000L, "USB", true), (ts.FrequencyHz!.Value, ts.Modulation, ts.Receiving));
        Assert.Equal(-73, ts.RssiDbm);
        var t890 = KenwoodDriver.ParseTs("TS-890S", "FA00007100000", "MD1", "SM0070", "BY0");
        Assert.Equal((5, false, -13), (t890.SignalBars, t890.Receiving, t890.RssiDbm));
        var t990 = KenwoodDriver.ParseTs("TS-990S", "FA00145000000", "OM04", "SM00000", null);
        Assert.Equal(("FM", false), (t990.Modulation, t990.Receiving));
        var th = KenwoodDriver.ParseTh("TH-D74", "FQ 0,0162550000", "MD 0,8", "BY 0,1", "SM 0,4");
        Assert.Equal((162_550_000L, "WFM", true, 4), (th.FrequencyHz!.Value, th.Modulation, th.Receiving, th.SignalBars!.Value));
        Assert.Equal(0, KenwoodDriver.ParseTh("TH-D74", "FQ 0,0162550000", "MD 0,0", "BY 0,0", "SM 0,4").SignalBars);
        Assert.Equal(145_000_000L, KenwoodDriver.ParseTh("TH-F6A", "FQ 00145000000,0", null, null, null).FrequencyHz);
    }

    [Fact]
    public void Yaesu_replies_parse()
    {
        var cat = YaesuCatDriver.Parse("FA145125000", "MD0E", "SM0130", "BY10");
        Assert.Equal((145_125_000L, "C4FM", true, -73), (cat.FrequencyHz!.Value, cat.Modulation, cat.Receiving, cat.RssiDbm!.Value));
        Assert.False(YaesuCatDriver.Parse("FA14125000", "MD01", "SM0010", null).Receiving);   // no BY: below the threshold
        Assert.True(YaesuCatDriver.Parse("FA14125000", "MD01", "SM0090", null).Receiving);
        Assert.Equal(100, YaesuCatDriver.SquelchMax("FT-991A"));
        Assert.Equal(255, YaesuCatDriver.SquelchMax("FT-450D"));

        var ft = YaesuBinaryDriver.Parse([0x14, 0x65, 0x20, 0x00, 0x88], 0x09);   // 146.520 MHz FM narrow, S9, open
        Assert.Equal((146_520_000L, "FM", true, -73), (ft.FrequencyHz!.Value, ft.Modulation, ft.Receiving, ft.RssiDbm!.Value));
        Assert.False(YaesuBinaryDriver.Parse([0x14, 0x65, 0x20, 0x00, 0x08], 0x80).Receiving);
        Assert.True(YaesuBinaryDriver.ParseVr5000(0x95).Receiving);
        Assert.False(YaesuBinaryDriver.ParseVr5000(0x15).Receiving);
    }

    [Theory]
    [InlineData("PSR-500")]
    [InlineData("HomePatrol-1")]
    public async Task Trunked_call_carries_the_talkgroup(string model)
    {
        var sim = At(model, a => a.Receiving && a.Channel.IsTalkgroup);
        await using var session = await ConnectAsync(sim);
        var info = await session.GetScannerInfoAsync();
        Assert.Equal(sim.Now().Channel.Tgid.ToString(), info.TalkgroupId);
        Assert.Equal(sim.Now().Channel.Name, info.ChannelName);
        if (model == "HomePatrol-1") Assert.Equal(sim.Now().UnitId, info.UnitIdValue);
    }

    [Fact]
    public async Task Psr_keys_use_the_psr_codes()
    {
        var sim = new SimulatedScanner("PSR-600");
        var device = new WhistlerDevice(sim);
        await using var session = new ScannerSession(() => ScannerFamily.CreateBridge("gre-psr", device)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("PSR-600", session.Identity!.Model);
        await session.QueryPlainAsync("KEY,S,P");
        await session.QueryPlainAsync("KEY,5,P");
        await session.GetScannerInfoAsync();
        Assert.Equal(new byte[] { 15, 28 }, device.KeysPressed);
    }

    [Fact]
    public async Task HomePatrol_keys_become_rmt_commands()
    {
        var sim = new SimulatedScanner("HomePatrol-1");
        var device = new HomePatrolDevice(sim);
        await using var session = new ScannerSession(() => ScannerFamily.CreateBridge("uniden-hp1", device)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("HomePatrol-1 v2.05", session.Identity!.ToString());
        await session.QueryPlainAsync("KEY,H,P");
        await session.QueryPlainAsync("KEY,>,P");
        await session.QueryPlainAsync("KEY,S,P");
        Assert.Equal(["CHOLD", "CNEXT", "JPM SCN_MODE"], device.Actions);
    }

    [Fact]
    public async Task SdrPlusPlus_reports_frequency_only()
    {
        var sim = At("SDR++", a => a.Receiving);
        await using var session = await ConnectAsync(sim);
        Assert.Equal("SDR++", session.Identity!.Model);
        var info = await session.GetScannerInfoAsync();
        Assert.Equal(sim.Now().Channel.FrequencyHz, info.FrequencyHz);
        Assert.False(info.IsReceiving);
        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync(UnidenCommands.GetVolume));
    }

    [Theory]
    [InlineData("DJ-X100")]
    [InlineData("DX-R8")]
    public async Task Alinco_reports_frequency(string model)
    {
        var sim = At(model, a => a.Receiving);
        await using var session = await ConnectAsync(sim);
        Assert.Equal(model, session.Identity!.Model);
        var info = await session.GetScannerInfoAsync();
        Assert.Equal(sim.Now().Channel.FrequencyHz, info.FrequencyHz);
        if (model == "DJ-X100")
        {
            await session.QueryPlainAsync(UnidenCommands.SetVolume(29));
            Assert.Equal(29, sim.Volume);
        }
    }

    [Fact]
    public void Rigctl_homepatrol_and_alinco_parsing()
    {
        Assert.Equal("RMT\tMODEL\t" + "RMT\tMODEL\t".Sum(c => (int)c), HomePatrolDriver.Command("RMT", "MODEL"));
        Assert.Equal((154_430_000L, (string?)null), HomePatrolDriver.FrequencyOrTalkgroup("154.4300"));
        Assert.Equal(((long?)null, "1234"), HomePatrolDriver.FrequencyOrTalkgroup("TGID:1234"));

        var hamlib = RigctlDriver.Parse(RigctlDriver.Server.Hamlib, "145500000", "FM", "0", null, "1");
        Assert.Equal((145_500_000L, "FM", true, -73), (hamlib.FrequencyHz!.Value, hamlib.Modulation, hamlib.Receiving, hamlib.RssiDbm!.Value));
        Assert.False(RigctlDriver.Parse(RigctlDriver.Server.Hamlib, "145500000", "FM", "-50", null, null).Receiving);   // no DCD: weak
        Assert.True(RigctlDriver.Parse(RigctlDriver.Server.Gqrx, "145500000", "FM", "-45.2", "-60.0", null).Receiving);
        Assert.False(RigctlDriver.Parse(RigctlDriver.Server.Gqrx, "145500000", "FM", "-75.0", "-60.0", null).Receiving);

        Assert.Equal(464_884_374L, AlincoDriver.Parse("464.884374, 464.884375", null, null).FrequencyHz);
        var r8 = AlincoDriver.Parse(null, "14212000", "01");
        Assert.Equal((14_212_000L, "LSB"), (r8.FrequencyHz!.Value, r8.Modulation));

        Assert.Equal(("localhost", 7356), Uniden.Transport.TcpTransport.Parse("localhost:7356", 4532));
        Assert.Equal(("10.0.0.5", 4532), Uniden.Transport.TcpTransport.Parse("10.0.0.5", 4532));
        Assert.Equal(("::1", 4532), Uniden.Transport.TcpTransport.Parse("::1", 4532));
        Assert.Equal(("::1", 7356), Uniden.Transport.TcpTransport.Parse("[::1]:7356", 4532));
    }

    [Fact]
    public async Task Rigctl_works_over_a_real_tcp_connection()
    {
        var sim = At("rigctld", a => a.Receiving);
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            // One connection: socket bytes in → simulated rigctld → socket bytes out.
            using var client = await listener.AcceptTcpClientAsync(stop.Token);
            var stream = client.GetStream();
            var device = new RigctlDevice(sim);
            await device.OpenAsync(stop.Token);
            var pumpOut = Task.Run(async () =>
            {
                var buf = new byte[4096];
                int n;
                while ((n = await device.ReadAsync(buf, stop.Token)) > 0) await stream.WriteAsync(buf.AsMemory(0, n), stop.Token);
            });
            var inBuf = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(inBuf, stop.Token)) > 0) await device.WriteAsync(inBuf.AsMemory(0, read), stop.Token);
            await device.DisposeAsync();
        });
        try
        {
            await using var session = new ScannerSession(() => ScannerFamily.CreateBridge("rigctl", ScannerFamily.OpenTcp("rigctl", $"127.0.0.1:{port}"))!, Fast);
            session.Start();
            await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("rigctld", session.Identity!.Model);
            var info = await session.GetScannerInfoAsync();
            Assert.True(info.IsReceiving);
            Assert.Equal(sim.Now().Channel.FrequencyHz, info.FrequencyHz);
        }
        finally
        {
            stop.Cancel();
            listener.Stop();
            try { await server; } catch { /* cancelled */ }
        }
    }
}
