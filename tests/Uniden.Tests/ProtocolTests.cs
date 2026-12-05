using Uniden.Protocol;

namespace Uniden.Tests;

public class ScannerInfoTests
{
    [Fact]
    public void Idle_trunk_scan_snapshot()
    {
        var info = ScannerInfo.Parse(TestData.GsiIdleTrunk);

        Assert.Equal("Trunk Scan", info.Mode);
        Assert.Equal("trunk_scan", info.VScreen);
        Assert.Equal("NorthTexasTrucked", info.MonitorList?.Name);
        Assert.Equal("P25 Trunk", info.System?["SystemType"]);
        Assert.Equal(93u, info.System?.Index);
        Assert.False(info.System?.Avoid);

        // 4294967295 means "none selected" while scanning.
        Assert.Null(info.Department?.Index);
        Assert.Null(info.ChannelName);
        Assert.Null(info.TalkgroupId);   // "TGID: ---"
        Assert.Null(info.UnitIdValue);

        Assert.Equal("Dallas Layer 1", info.Site?.Name);
        Assert.Equal(774_568_750L, info.FrequencyHz);
        Assert.Equal("NFM", info.Modulation);
        Assert.False(info.IsReceiving);
        Assert.Null(info.Rssi);          // -999
        Assert.Equal(5, info.Volume);
        Assert.Equal(2, info.Squelch);
        Assert.Equal(3, info.SignalBars);
        Assert.Equal("Data", info.P25Status);
        Assert.Equal(["ID Scanning..."], info.ViewText);
    }

    [Fact]
    public void P25_voice_call_snapshot()
    {
        var info = ScannerInfo.Parse(TestData.PsiP25Call);

        Assert.True(info.IsReceiving);
        Assert.Equal("Allen PoliceFire", info.MonitorList?.Name);
        Assert.Equal("Allen Police", info.Department?.Name);
        Assert.Equal("AlnPD Disp 1", info.ChannelName);
        Assert.Equal("502", info.TalkgroupId);
        Assert.Equal("7555209", info.UnitIdValue);
        Assert.Equal("Law Dispatch", info.ServiceType);
        Assert.Equal(772_743_750L, info.FrequencyHz);
        Assert.Equal(-105, info.Rssi);
        Assert.Equal("PT1", info.P25Status);
        Assert.Empty(info.ViewText);
        Assert.EndsWith("[RX]", info.ToString());
    }

    [Fact]
    public void Unknown_elements_and_attributes_are_preserved()
    {
        var info = ScannerInfo.Parse("""<ScannerInfo Mode="X"><FutureThing Foo="1"/><Property Rssi="-80" NewAttr="y"/></ScannerInfo>""");
        Assert.Equal("1", info.Get("FutureThing")?["Foo"]);
        Assert.Equal("y", info.Property?["NewAttr"]);
        Assert.Equal(-80, info.Rssi);
        Assert.Null(info.System);
    }

    [Theory]
    [InlineData("<NotScannerInfo/>")]
    [InlineData("<ScannerInfo><broken")]
    [InlineData("")]
    public void Bad_xml_is_a_format_error(string xml)
    {
        Assert.Throws<FormatException>(() => ScannerInfo.Parse(xml));
        Assert.False(ScannerInfo.TryParse(xml, out _));
    }
}

public class GltTests
{
    [Fact]
    public void Favorites_lists_reply()
    {
        var glt = GltReply.Parse(TestData.GltFavorites);

        Assert.Equal("GLT", glt.Root);
        Assert.True(glt.EndOfTransfer);
        Assert.Equal(1, glt.FooterNumber);
        Assert.All(glt.Items, i => Assert.Equal("FL", i.Tag));
        Assert.Equal("Full Database", glt.Items[0].Name);
        Assert.Null(glt.Items[0].Index);
        Assert.Contains(glt.Items, i => i.Name == "FRS-GMRS" && i.Index == 18 && i["Monitor"] == "On");
    }

    [Fact]
    public void Missing_eot_means_more_pages()
    {
        var glt = GltReply.Parse("""<GLT><SYS Index="1" Name="A"/><Footer No="1" EOT="0"/></GLT>""");
        Assert.False(glt.EndOfTransfer);
        Assert.Single(glt.Items);
    }
}

public class PlainReplyTests
{
    [Fact]
    public void Model_and_version()
    {
        Assert.Equal("SDS200", Replies.Model(PlainReply.Parse("MDL,SDS200")));
        Assert.Equal("1.23.01", Replies.Version(PlainReply.Parse("VER,Version 1.23.01")));
    }

    [Fact]
    public void Power_reading()
    {
        var (rssi, hz) = Replies.Power(PlainReply.Parse("PWR,-999,07704062"));
        Assert.Null(rssi);
        Assert.Equal(770_406_200L, hz);

        Assert.Equal(-87, Replies.Power(PlainReply.Parse("PWR,-87,01544300")).RssiDbm);
    }

    [Fact]
    public void Date_time()
    {
        var clock = Replies.DateTime(PlainReply.Parse("DTM,1,2026,12,1,10,5,20,1"));
        Assert.Equal(new DateTime(2026, 12, 1, 10, 5, 20), clock.Local);
        Assert.True(clock.DaylightSaving);
        Assert.True(clock.RtcOk);
    }

    [Fact]
    public void Location()
    {
        // Made-up coordinates.
        var loc = Replies.Location(PlainReply.Parse("LCR,40.000000,-100.500000,25.0"));
        Assert.Equal(40.0, loc.Latitude);
        Assert.Equal(-100.5, loc.Longitude);
        Assert.Equal(25.0, loc.RangeMiles);
    }

    [Theory]
    [InlineData("ERR", "unknown command")]
    [InlineData("VOL,NG", "rejected")]
    [InlineData("SQL,2", "unexpected reply")]
    public void Failures_throw(string line, string reason)
    {
        var ex = Assert.Throws<ScannerCommandException>(() => Replies.Volume(PlainReply.Parse(line)));
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void Command_builders()
    {
        Assert.Equal("PSI,500", UnidenCommands.PushScannerInfo(500));
        Assert.Equal("GLT,FL", UnidenCommands.GetList(GltListType.FavoritesLists));
        Assert.Equal("GLT,DEPT,93", UnidenCommands.GetList(GltListType.Departments, 93));
        Assert.Equal("KEY,M,P", UnidenCommands.Key("M"));
        Assert.Equal("KEY,>,H", UnidenCommands.Key(">", KeyMode.Hold));
        Assert.Throws<ArgumentException>(() => UnidenCommands.Key("M,1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => UnidenCommands.SetVolume(-1));
    }

    [Fact]
    public void Hold_avoid_and_jump_name_the_item_by_its_list_index()
    {
        Assert.Equal("SYS", UnidenCommands.HoldAvoidType("SYS"));
        Assert.Equal("CHN", UnidenCommands.HoldAvoidType("TGID"));
        Assert.Equal("CHN", UnidenCommands.HoldAvoidType("CFREQ"));
        Assert.Null(UnidenCommands.HoldAvoidType("FL"));
        Assert.Null(UnidenCommands.HoldAvoidType("SITE"));
        Assert.Equal("HLD,DEPT,42", UnidenCommands.Hold("DEPT", 42));
        Assert.Equal("AVD,CHN,7,1", UnidenCommands.Avoid("CHN", 7, AvoidMode.Permanent));
        Assert.Equal("AVD,SYS,3,2", UnidenCommands.Avoid("SYS", 3, AvoidMode.Temporary));
        Assert.Equal("AVD,SYS,3,3", UnidenCommands.Avoid("SYS", 3, AvoidMode.Stop));
        Assert.Equal("JPM,SCN_MODE,1234", UnidenCommands.JumpToChannel(1234));
        Assert.Throws<ArgumentException>(() => UnidenCommands.Hold("FL", 1));
    }
}
