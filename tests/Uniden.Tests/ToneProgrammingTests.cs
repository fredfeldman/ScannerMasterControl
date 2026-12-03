using ScannerMaster.Core;
using Uniden.Protocol;

namespace Uniden.Tests;

/// <summary>Phase 5 of the signal finder: tones go to the scanner's card and to other radios through CHIRP.</summary>
public class ToneProgrammingTests
{
    [Theory]
    [InlineData("CTCSS 151.4", "TONE=C151.4")]
    [InlineData("CTCSS 67.0", "TONE=C67.0")]
    [InlineData("DCS 023", "TONE=D023")]
    [InlineData("DCS 754", "TONE=D754")]
    [InlineData("NAC 128", "NAC=128")]
    [InlineData("NAC 1", "NAC=001")]
    [InlineData("NAC F7E", "NAC=F7E")]
    public void Audio_option_matches_what_the_scanner_writes(string tone, string field)
    {
        var sub = SubAudio.Parse(tone)!.Value;
        Assert.Equal(field, sub.UnidenAudioOption);
        Assert.Equal(sub, SubAudio.Parse(field));     // and reads back
    }

    [Fact]
    public void A_NAC_search_setting_is_not_a_tone() => Assert.Null(SubAudio.Parse("NAC=Srch"));

    [Fact]
    public void Chirp_export_sets_receive_tones_and_skips_talkgroups()
    {
        var list = new FrequencyList
        {
            Entries =
            [
                new() { Name = "Fire", FrequencyHz = 154_430_000, Modulation = "NFM", Tone = "CTCSS 156.7", Service = "Fire Dispatch" },
                new() { Name = "EMS", FrequencyHz = 155_340_000, Modulation = "NFM", Tone = "DCS 023" },
                new() { Name = "PD, main", FrequencyHz = 155_760_000, Modulation = "AUTO", Tone = "NAC 293", Avoid = true },
                new() { Name = "FRS 1", FrequencyHz = 462_562_500, Modulation = "FM" },
                new() { Name = "Tower", FrequencyHz = 119_100_000, Modulation = "AM" },
                new() { Name = "A talkgroup", Kind = EntryKind.Talkgroup, Tgid = "1001" },
            ],
        };
        var w = new StringWriter();
        var (written, skipped) = list.WriteChirpCsv(w);
        Assert.Equal((5, 1), (written, skipped));
        var lines = w.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\n')).ToList();
        Assert.Equal(FrequencyList.ChirpHeader, lines[0]);
        Assert.Equal("0,Fire,154.430000,,0.000000,TSQL,156.7,156.7,023,NN,023,Tone->Tone,NFM,5.00,,1.0W,Fire Dispatch,,,,", lines[1]);
        Assert.Equal("1,EMS,155.340000,,0.000000,DTCS,88.5,88.5,023,NN,023,Tone->Tone,NFM,5.00,,1.0W,,,,,", lines[2]);
        Assert.Equal("2,\"PD, main\",155.760000,,0.000000,,88.5,88.5,023,NN,023,Tone->Tone,NFM,5.00,S,1.0W,NAC 293,,,,", lines[3]);
        Assert.StartsWith("3,FRS 1,462.562500,,0.000000,,88.5,88.5,023,NN,023,Tone->Tone,FM,6.25,", lines[4]);
        Assert.StartsWith("4,Tower,119.100000,,0.000000,,88.5,88.5,023,NN,023,Tone->Tone,AM,5.00,", lines[5]);

        // CHIRP's own import reads the tones back.
        var back = FrequencyList.ReadCsv(new StringReader(w.ToString()), out _);
        Assert.Equal(["CTCSS 156.7", "DCS 023", "", "", ""], back.Entries.Select(e => e.Tone));
    }
}
