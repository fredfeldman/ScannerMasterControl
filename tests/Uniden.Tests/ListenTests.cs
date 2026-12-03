using ScannerMaster.Core;
using ScannerMaster.Drivers;
using ScannerMaster.Sdr;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Simulator;
using Uniden.Simulator.Devices;

namespace Uniden.Tests;

/// <summary>Phase 4 of the signal finder: tuning a scanner to a found signal and reading its tone, NAC and mode.</summary>
public class ListenTests
{
    private static readonly ScannerSessionOptions Fast = new() { QueryTimeout = TimeSpan.FromSeconds(3), QueryRetries = 0 };

    // ------------------------------------------------------------------ sub-audio

    [Theory]
    [InlineData("CTCSS 156.7", "CTCSS 156.7")]
    [InlineData("C156.7Hz", "CTCSS 156.7")]
    [InlineData("TONE=C100.0", "CTCSS 100.0")]
    [InlineData("156.7 PL", "CTCSS 156.7")]
    [InlineData("156.70", "CTCSS 156.7")]
    [InlineData("100", "CTCSS 100.0")]
    [InlineData("PL 88.5", "CTCSS 88.5")]
    [InlineData("DCS 023", "DCS 023")]
    [InlineData("D023N", "DCS 023")]
    [InlineData("023 DPL", "DCS 023")]
    [InlineData("023", "DCS 023")]
    [InlineData("D754I", "DCS 754")]
    [InlineData("NAC 293", "NAC 293")]
    [InlineData("NAC 293h", "NAC 293")]
    [InlineData("P25 NAC:44Ah", "NAC 44A")]
    [InlineData("293 NAC", "NAC 293")]
    [InlineData("NAC $F7E", "NAC F7E")]
    public void Sub_audio_is_read_in_the_usual_spellings(string text, string expected) =>
        Assert.Equal(expected, SubAudio.Parse(text)?.ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("None")]
    [InlineData("none")]
    [InlineData("Off")]
    [InlineData("All")]
    [InlineData("Search")]
    [InlineData("CSQ")]
    [InlineData("Data")]
    [InlineData("hello")]
    public void No_tone_reads_as_none(string? text) => Assert.Null(SubAudio.Parse(text));

    [Fact]
    public void Uniden_tone_codes_cover_the_standard_tables()
    {
        Assert.Equal(50, SubAudio.CtcssTones.Count);
        Assert.Equal(104, SubAudio.DcsCodes.Count);
        Assert.Equal(SubAudio.DcsCodes.Count, SubAudio.DcsCodes.Distinct().Count());
        Assert.All(SubAudio.DcsCodes, c => Assert.Matches("^[0-7]{1,3}$", c.ToString()));
        Assert.Equal("CTCSS 67.0", SubAudio.FromUnidenCode(64).ToString());
        Assert.Equal("CTCSS 100.0", SubAudio.FromUnidenCode(76).ToString());
        Assert.Equal("CTCSS 254.1", SubAudio.FromUnidenCode(113).ToString());
        Assert.Equal("DCS 023", SubAudio.FromUnidenCode(128).ToString());
        Assert.Equal("DCS 754", SubAudio.FromUnidenCode(231).ToString());
        Assert.Null(SubAudio.FromUnidenCode(0));
        Assert.Null(SubAudio.FromUnidenCode(127));
        for (var code = 64; code <= 231; code++)
            if (SubAudio.FromUnidenCode(code) is { } s) Assert.Equal(code, s.UnidenCode);
        Assert.Null(SubAudio.Nac(0x293).UnidenCode);
    }

    // ------------------------------------------------------------------ commands and status

    [Fact]
    public void Quick_search_hold_uses_eight_digits_of_100_Hz()
    {
        Assert.Equal("QSH,01544300", UnidenCommands.QuickSearchHold(154_430_000));
        Assert.Equal("QSH,08510125", UnidenCommands.QuickSearchHold(851_012_500));
        Assert.Equal("QSH,01544300,,NFM", UnidenCommands.QuickSearchHold(154_430_000, "nfm"));
        Assert.Equal(154_430_000, UnidenCommands.ParseQuickSearchFrequency("01544300"));
        Assert.Equal(851_012_500, UnidenCommands.ParseQuickSearchFrequency(" 08510125 "));
        Assert.Null(UnidenCommands.ParseQuickSearchFrequency("154.43"));
    }

    [Fact]
    public void Quick_search_hold_status_gives_frequency_mode_and_tone()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ScannerInfo Mode="Quick Search Hold" V_Screen="quick_search">
            <SrchFrequency Avoid="Off" Freq=" 154.430000MHz" Mod="NFM" Hold="On" SAD="C156.7Hz" IFX="Off" />
            <Property VOL="10" SQL="3" Sig="4" P25Status="None" Mute="Unmute" Rssi="-58" />
            </ScannerInfo>
            """;
        var info = ScannerInfo.Parse(xml);
        Assert.True(info.IsSearchHold);
        Assert.Equal(154_430_000, info.FrequencyHz);
        Assert.Equal("NFM", info.Modulation);
        Assert.Equal("CTCSS 156.7", info.DetectedSubAudio.ToString());
        Assert.True(info.IsReceiving);
    }

    [Fact]
    public void Bridged_status_carries_the_tone_in_SAD()
    {
        var status = new ReceiverStatus { Mode = "Scan", FrequencyHz = 155_340_000, Modulation = "NFM", Receiving = true, SubAudio = SubAudio.Dcs(23) };
        var info = ScannerInfo.Parse(StatusXml.Build(status, "BCD996P2"));
        Assert.Equal(SubAudio.Dcs(23), info.DetectedSubAudio);
        var none = ScannerInfo.Parse(StatusXml.Build(status with { SubAudio = null }, "BCD996P2"));
        Assert.Null(none.DetectedSubAudio);
    }

    [Fact]
    public void Older_Uniden_GLG_tone_code_and_NAC_are_read()
    {
        Assert.Equal(SubAudio.Ctcss(156.7), UnidenLegacyDriver.SubAudioOf("89", "NONE"));
        Assert.Equal(SubAudio.Dcs(23), UnidenLegacyDriver.SubAudioOf("128", ""));
        Assert.Equal(SubAudio.Nac(0x293), UnidenLegacyDriver.SubAudioOf("0", "293"));
        Assert.Null(UnidenLegacyDriver.SubAudioOf("0", "NONE"));
        var s = UnidenLegacyDriver.Parse("01544300,NFM,0,89,Sim County,Fire,Fire Dispatch,1,0,NONE,NONE,NONE".Split(','), null);
        Assert.Equal(SubAudio.Ctcss(156.7), s.SubAudio);
    }

    [Fact]
    public void Observer_times_the_open_squelch_and_keeps_the_commonest_tone()
    {
        var t0 = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        static string Xml(long hz, bool open, string sad, string p25 = "None") => $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ScannerInfo Mode="Quick Search Hold" V_Screen="quick_search">
            <SrchFrequency Freq=" {hz / 1e6:0.000000}MHz" Mod="NFM" SAD="{sad}" />
            <Property P25Status="{p25}" Mute="{(open ? "Unmute" : "Mute")}" Rssi="{(open ? -60 : -999)}" />
            </ScannerInfo>
            """;
        var o = new ListenObserver(154_430_000);
        o.Observe(ScannerInfo.Parse(Xml(155_000_000, true, "C100.0Hz"), t0));               // not there yet
        o.Observe(ScannerInfo.Parse(Xml(154_430_000, false, "None"), t0.AddSeconds(1)));
        o.Observe(ScannerInfo.Parse(Xml(154_430_000, true, "C156.7Hz"), t0.AddSeconds(2)));
        o.Observe(ScannerInfo.Parse(Xml(154_430_000, true, "C156.7Hz"), t0.AddSeconds(2.5)));
        o.Observe(ScannerInfo.Parse(Xml(154_430_000, true, "C103.5Hz"), t0.AddSeconds(3)));
        o.Observe(ScannerInfo.Parse(Xml(154_430_000, true, "C156.7Hz"), t0.AddSeconds(10)));   // a long gap counts at most 2 s
        var r = o.Result;
        Assert.Equal(SubAudio.Ctcss(156.7), r.SubAudio);
        Assert.Equal(TimeSpan.FromSeconds(3), r.HeardFor);
        Assert.Equal(5, r.Snapshots);
        Assert.Equal(-60, r.BestRssiDbm);
        Assert.False(r.Digital);
        Assert.True(o.Settled());
        Assert.Equal("Heard 3 s · CTCSS 156.7 · NFM · -60 dBm", r.Summary);

        var never = new ListenObserver(154_430_000);
        never.Observe(ScannerInfo.Parse(Xml(162_550_000, true, "None"), t0));
        Assert.Contains("stayed on 162.5500 MHz", never.Result.Summary);
    }

    // ------------------------------------------------------------------ frequency lists

    [Fact]
    public void Tone_goes_through_list_CSV_and_JSON()
    {
        var list = new FrequencyList { Name = "T" };
        list.Entries.Add(new FrequencyEntry { Name = "Fire", FrequencyHz = 154_430_000, Modulation = "NFM", Tone = "156.7 PL" });
        list.Entries.Add(new FrequencyEntry { Name = "PD", FrequencyHz = 155_340_000, Modulation = "AUTO", Tone = "nac 293h" });
        Assert.Equal("CTCSS 156.7", list.Entries[0].Tone);
        Assert.Equal("NAC 293", list.Entries[1].Tone);

        var csv = new StringWriter();
        list.WriteCsv(csv);
        Assert.EndsWith(",Tone", csv.ToString().Split('\n')[0].TrimEnd());
        var back = FrequencyList.ReadCsv(new StringReader(csv.ToString()), out var warnings);
        Assert.Empty(warnings);
        Assert.Equal(["CTCSS 156.7", "NAC 293"], back.Entries.Select(e => e.Tone));

        var path = Path.Combine(Path.GetTempPath(), $"smc-tone-{Guid.NewGuid():N}{FrequencyList.JsonExtension}");
        try
        {
            list.SaveJson(path);
            Assert.Equal(["CTCSS 156.7", "NAC 293"], FrequencyList.LoadJson(path).Entries.Select(e => e.Tone));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Tones_are_imported_from_RadioReference_and_CHIRP()
    {
        var rr = FrequencyList.ReadCsv(new StringReader(
            "Frequency,License,Type,Tone,Alpha Tag,Description,Mode,Tag\n" +
            "154.43000,KAB123,BM,156.7 PL,FD Disp,Fire Dispatch,FMN,Fire Dispatch\n" +
            "155.34000,KAB124,BM,023 DPL,EMS,EMS Dispatch,FMN,EMS Dispatch\n" +
            "155.76000,KAB125,BM,293 NAC,PD,Police,P25,Law Dispatch\n" +
            "462.56250,,,CSQ,FRS 1,,FMN,Business\n"), out _);
        Assert.Equal(["CTCSS 156.7", "DCS 023", "NAC 293", ""], rr.Entries.Select(e => e.Tone));

        var chirp = FrequencyList.ReadCsv(new StringReader(
            "Location,Name,Frequency,Duplex,Offset,Tone,rToneFreq,cToneFreq,DtcsCode,DtcsPolarity,Mode\n" +
            "0,FIRE,154.430000,,0.000000,TSQL,88.5,156.7,023,NN,NFM\n" +
            "1,EMS,155.340000,,0.000000,DTCS,88.5,88.5,023,NN,NFM\n" +
            "2,RPT,146.940000,-,0.600000,Tone,100.0,88.5,023,NN,FM\n" +
            "3,WX,162.550000,,0.000000,,88.5,88.5,023,NN,FM\n"), out _);
        Assert.Equal(["CTCSS 156.7", "DCS 023", "CTCSS 100.0", ""], chirp.Entries.Select(e => e.Tone));
    }

    // ------------------------------------------------------------------ against simulated scanners

    /// <summary>A simulator whose clock stays inside the first call on <paramref name="channel"/>.</summary>
    private static SimulatedScanner During(string model, string channel)
    {
        var t = TimeSpan.Zero;
        var probe = new SimulatedScanner(model, () => t);
        while (!(probe.OnAir() is { Receiving: true } a && a.Channel.Name == channel)) t += TimeSpan.FromMilliseconds(250);
        var at = t + TimeSpan.FromMilliseconds(100);
        return new SimulatedScanner(model, () => at);
    }

    private static async Task<ScannerSession> ConnectAsync(SimulatedScanner sim)
    {
        var session = sim.Info.Family == ScannerFamily.UnidenSds
            ? new ScannerSession(() => new SimulatorTransport(sim), Fast)
            : new ScannerSession(() => ScannerFamily.CreateBridge(sim.Info.Family, SimulatedDevices.Create(sim)!)!, Fast);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        return session;
    }

    private static Task<ListenResult> ListenAsync(ScannerSession session, SimulatedScanner sim, long hz, string mod = "NFM") =>
        FrequencyListener.ListenAsync(session, hz, sim.Info.Family == ScannerFamily.UnidenSds ? null : mod, TimeSpan.FromSeconds(2.5));

    [Theory]
    [InlineData("SDS200", "CTCSS 156.7")]
    [InlineData("BCD996P2", "CTCSS 156.7")]
    [InlineData("IC-R8600", null)]       // tuned, but CI-V has no tone read here
    [InlineData("TS-590SG", null)]
    [InlineData("rigctld", null)]
    public async Task Listening_tunes_the_scanner_and_reads_what_it_hears(string model, string? tone)
    {
        var sim = During(model, "Fire Dispatch");
        await using var session = await ConnectAsync(sim);
        var result = await ListenAsync(session, sim, 154_430_000);

        Assert.Equal(154_430_000, sim.HeldHz);
        Assert.True(result.Snapshots > 0, result.Summary);
        Assert.True(result.Heard, result.Summary);
        Assert.Equal(tone, result.SubAudio?.ToString());
        Assert.False(result.Digital);
    }

    [Fact]
    public async Task An_SDS_held_on_a_P25_voice_channel_reports_the_NAC()
    {
        var sim = During("SDS200", "PD Dispatch");
        var a = sim.OnAir();
        var voice = SimulatedScanner.VoiceHz(a.System, a.Channel);
        Assert.Equal(voice, SimulatedSpectrumSource.ActiveSignal(a)!.Value.Hz);
        await using var session = await ConnectAsync(sim);

        var result = await ListenAsync(session, sim, voice);
        Assert.True(result.Heard);
        Assert.True(result.Digital);
        Assert.Equal("NAC 293", result.SubAudio?.ToString());

        // The control channel: P25 data all the time, never open squelch.
        var control = await ListenAsync(session, sim, a.System.SiteFrequencyHz);
        Assert.False(control.Heard);
        Assert.True(control.Digital);
        Assert.Equal("NAC 293", control.SubAudio?.ToString());
        Assert.Contains("P25", control.Summary);
    }

    [Fact]
    public async Task Holding_follows_the_scanner_and_Scan_resumes()
    {
        var sim = During("SDS200", "Fire Dispatch");
        await using var session = await ConnectAsync(sim);
        // A quiet frequency: nothing heard, the scanner still shows it.
        var quiet = await ListenAsync(session, sim, 453_100_000);
        Assert.False(quiet.Heard);
        Assert.True(quiet.Snapshots > 0);
        Assert.Null(quiet.SubAudio);
        Assert.Equal("Nothing heard · NFM", quiet.Summary);

        await session.QueryPlainAsync(UnidenCommands.Key("S"));
        Assert.Null(sim.HeldHz);
        Assert.Equal("Fire Dispatch", sim.Now().Channel.Name);
    }

    [Theory]
    [InlineData("BC125AT")]        // no quick search
    [InlineData("HomePatrol-1")]   // no remote tuning
    [InlineData("TRX-1")]
    public async Task Scanners_that_cant_be_tuned_refuse(string model)
    {
        var sim = new SimulatedScanner(model);
        await using var session = await ConnectAsync(sim);
        await Assert.ThrowsAsync<ScannerCommandException>(() => ListenAsync(session, sim, 154_430_000));
        Assert.Null(sim.HeldHz);
    }

    [Fact]
    public void The_simulated_spectrum_ignores_the_scanners_hold()
    {
        var sim = During("SDS200", "Fire Dispatch");
        sim.Hold(453_100_000);
        Assert.Equal(453_100_000, sim.Now().Channel.FrequencyHz);
        Assert.Equal(154_430_000, SimulatedSpectrumSource.ActiveSignal(sim.OnAir())!.Value.Hz);
    }
}
