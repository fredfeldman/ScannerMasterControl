using System.IO.Compression;
using ScannerMaster.Core;

namespace Uniden.Tests;

public class FrequencyListTests
{
    [Theory]
    [InlineData("154.4300", 154_430_000L)]
    [InlineData("154.43 MHz", 154_430_000L)]
    [InlineData("462550000", 462_550_000L)]   // Hz
    [InlineData("462550", 462_550_000L)]      // kHz
    [InlineData("27.185", 27_185_000L)]
    [InlineData("12", null)]                  // below range
    [InlineData("2400.0", null)]              // above range
    [InlineData("abc", null)]
    public void Parses_frequencies(string text, long? hz) => Assert.Equal(hz, FrequencyList.ParseMHz(text));

    [Fact]
    public void Csv_round_trip_keeps_everything()
    {
        var list = new FrequencyList
        {
            Entries =
            [
                new() { System = "Sim, County", Department = "Fire", Name = "Dispatch \"A\"", FrequencyHz = 154_430_000, Modulation = "NFM", Service = "Fire Dispatch", Notes = "line1" },
                new() { System = "NorthTexasTrucked", Department = "DFD", Name = "DFD Fire 2", Kind = EntryKind.Talkgroup, Tgid = "32002", Avoid = true },
            ],
        };
        var sw = new StringWriter();
        list.WriteCsv(sw);
        var back = FrequencyList.ReadCsv(new StringReader(sw.ToString()), out var warnings);

        Assert.Empty(warnings);
        Assert.Equal(2, back.Entries.Count);
        var a = back.Entries[0];
        Assert.Equal(("Sim, County", "Fire", "Dispatch \"A\"", 154_430_000L, "NFM", "Fire Dispatch", "line1"),
            (a.System, a.Department, a.Name, a.FrequencyHz!.Value, a.Modulation, a.Service, a.Notes));
        var b = back.Entries[1];
        Assert.Equal((EntryKind.Talkgroup, "32002", true, (long?)null), (b.Kind, b.Tgid, b.Avoid, b.FrequencyHz));
    }

    [Fact]
    public void Reads_radioreference_style_csv_and_reports_bad_rows()
    {
        const string csv = """
            Frequency,License,Type,Tone,Alpha Tag,Description,Mode,Tag
            155.34000,KNGW123,BM,CSQ,County EMS,EMS Dispatch,FMN,EMS Dispatch
            453.2500,,RM,,PD Main,"Police, main",FM,Law Dispatch
            not-a-freq,,,,Broken,,FM,
            """;
        var list = FrequencyList.ReadCsv(new StringReader(csv), out var warnings);

        Assert.Equal(2, list.Entries.Count);
        Assert.Equal(("County EMS", 155_340_000L, "NFM", "EMS Dispatch", "EMS Dispatch"),
            (list.Entries[0].Name, list.Entries[0].FrequencyHz!.Value, list.Entries[0].Modulation, list.Entries[0].Service, list.Entries[0].Notes));
        Assert.Equal("Police, main", list.Entries[1].Notes);
        Assert.Single(warnings);
        Assert.Contains("Row 4", warnings[0]);
    }

    [Fact]
    public void Missing_frequency_column_is_a_clear_error()
    {
        var ex = Assert.Throws<FormatException>(() => FrequencyList.ReadCsv(new StringReader("Name,Notes\nA,B\n"), out _));
        Assert.Contains("Frequency", ex.Message);
    }

    [Fact]
    public void Json_round_trip()
    {
        var path = Path.Combine(Path.GetTempPath(), $"smc-{Guid.NewGuid():N}{FrequencyList.JsonExtension}");
        try
        {
            var list = new FrequencyList { Name = "Mine", Description = "d", Entries = [new() { Name = "X", FrequencyHz = 162_550_000, Modulation = "FM" }] };
            list.SaveJson(path);
            var back = FrequencyList.LoadJson(path);
            Assert.Equal(("Mine", "d", "X", 162_550_000L), (back.Name, back.Description, back.Entries[0].Name, back.Entries[0].FrequencyHz!.Value));
            Assert.Contains("\"Kind\": \"Conventional\"", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

[Collection("Card backups")] // both make safety backups in the same folder
public sealed class ScannerCardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "smc-card-" + Guid.NewGuid().ToString("N"));
    private string Bcd => Path.Combine(_root, "BCDx36HP");
    private string Fav => Path.Combine(Bcd, "favorites_lists");
    private readonly List<string> _created = [];

    // Layouts copied from a real SDS200 card. Files the scanner writes leave the id fields blank and link
    // records by order; files from Sentinel carry ids. The tone and location here are deliberately non-empty.
    private static readonly string Dqk = "DQKs_Status\t\tOn" + string.Concat(Enumerable.Repeat("\tOff", 99));

    private static readonly string GmrsFile =
        "TargetModel\tBCDx36HP\r\nFormatVersion\t1.00\r\n" +
        "Conventional\t\t\tGMRS\tOff\t\tConventional\t6\t6\t0\tOff\tOff\t400\tAuto\t8\r\n" +
        Dqk + "\r\n" +
        "C-Group\t\t\tGMRS\tOff\t39.489000\t-117.987000\t2700.0\tCircle\t0\tGlobal\r\n" +
        "C-Freq\t\t\tGMRS 462.5500\tOff\t462550000\tFM\tTONE=C67.0\t21\tOff\t2\t0\tOff\tAuto\tOff\tOn\tOff\tOff\r\n";

    private const string TrunkFile =
        "TargetModel\tBCDx36HP\r\nFormatVersion\t1.00\r\n" +
        "Trunk\t\t\tNorthTexasTrucked\tOff\t11/16/2021 8:33:22 PM\tP25Standard\r\n" +
        "Site\tSiteId=1085\tTrunkId=1083\tPAWM Simulcast\tOff\t33.04781\t-96.696167\t15\r\n" +
        "T-Group\tTGroupId=1095\tTrunkId=1083\tDallas Fire Rescue\tOff\t33.02\t-96.54\t5\tCircle\t\r\n" +
        "TGID\t\t\tDFD Fire 2\tOff\t32002\tALL\t3\r\n";

    private const string SentinelConvFile =
        "TargetModel\tBCDx36HP\r\nFormatVersion\t1.00\r\n" +
        "Conventional\t\t\tDallas\tOff\t01/01/2010 10:00:00\tConventional\tOff\t\t\tOff\r\n" +
        "C-Group\tCGroupId=1079\tAgencyId=1078\tDallas County Other\tOff\t32.77\t-96.77\t22\tCircle\t\tGlobal\r\n" +
        "C-Freq\t\t\tDal Co Fire\tOff\t153755000\tAUTO\tTONE=C151.4\t3\tOff\t2\t0\r\n";

    public ScannerCardTests()
    {
        Directory.CreateDirectory(Fav);
        Directory.CreateDirectory(Path.Combine(Bcd, "HPDB"));
        File.WriteAllText(Path.Combine(Bcd, "HPDB", "s_000001.hpd"), new string('x', 1000));
        File.WriteAllText(Path.Combine(Bcd, "profile.cfg"), "TargetModel\tBCDx36HP\r\nFormatVersion\t1.00\r\nBacklight\tOn\r\n");
        File.WriteAllText(Path.Combine(Fav, "f_000001.hpd"), TrunkFile);
        File.WriteAllText(Path.Combine(Fav, "f_000002.hpd"), SentinelConvFile);
        File.WriteAllText(Path.Combine(Fav, "f_000003.hpd"), GmrsFile);
        File.WriteAllText(Path.Combine(Fav, "f_list.cfg"),
            "TargetModel\tBCDx36HP\r\nFormatVersion\t1.00\r\n" +
            "F-List\tNorthTexasTrucked\tf_000001.hpd\tOff\tOn\tOff\t0\tOff\tOn\tOff\t\r\n" +
            "F-List\tDallas\tf_000002.hpd\tOff\tOff\tOff\t0\tOff\tOff\tOff\t\r\n" +
            "F-List\tFRS-GMRS\tf_000003.hpd\tOff\tOn\tOff\t0\tOff\tOff\tOn\t\r\n");
    }

    private ScannerCard Card => ScannerCard.Open(Bcd) ?? throw new InvalidOperationException("not a card");

    [Fact]
    public void Opens_a_card_and_reads_its_lists()
    {
        Assert.Null(ScannerCard.Open(_root)); // the drive root itself is not the BCDx36HP folder
        var favs = Card.ReadFavoritesLists();
        Assert.Equal(["NorthTexasTrucked", "Dallas", "FRS-GMRS"], favs.Select(f => f.Name));

        var trunk = Card.ReadFavoritesList(favs[0]);
        var tg = Assert.Single(trunk.Entries);
        Assert.Equal((EntryKind.Talkgroup, "32002", "DFD Fire 2", "Dallas Fire Rescue", "NorthTexasTrucked"), (tg.Kind, tg.Tgid, tg.Name, tg.Department, tg.System));

        var sentinel = Assert.Single(Card.ReadFavoritesList(favs[1]).Entries);
        Assert.Equal(("Dal Co Fire", 153_755_000L, "Dallas County Other", "Dallas"), (sentinel.Name, sentinel.FrequencyHz!.Value, sentinel.Department, sentinel.System));

        var conv = Assert.Single(Card.ReadFavoritesList(favs[2]).Entries);
        Assert.Equal(("GMRS 462.5500", 462_550_000L, "FM", "GMRS", "GMRS"), (conv.Name, conv.FrequencyHz!.Value, conv.Modulation, conv.Department, conv.System));
    }

    [Fact]
    public void Writes_a_new_conventional_list_using_the_cards_own_layout()
    {
        var list = new FrequencyList
        {
            Name = "Marine",
            Entries =
            [
                new() { System = "Marine", Department = "Calling", Name = "Ch 16", FrequencyHz = 156_800_000, Modulation = "FM" },
                new() { System = "Marine", Department = "Working", Name = "Ch 68", FrequencyHz = 156_425_000, Modulation = "NFM", Avoid = true },
                new() { Name = "A talkgroup", Kind = EntryKind.Talkgroup, Tgid = "1" }, // skipped
            ],
        };

        var (file, backup, written) = Card.WriteConventionalList(list);
        _created.Add(backup);

        Assert.Equal("f_000004.hpd", file);
        Assert.Equal(2, written);
        Assert.True(File.Exists(backup));

        // Registered in f_list.cfg in the existing layout: monitored, no quick keys copied from the template entry.
        var lastLine = File.ReadAllLines(Path.Combine(Fav, "f_list.cfg")).Last();
        Assert.Equal("F-List\tMarine\tf_000004.hpd\tOff\tOn\tOff\t0\tOff\tOff\tOff\t", lastLine);

        // Copied from the scanner-written file (blank ids, linked by order); quick key, tone and location cleared.
        var lines = File.ReadAllLines(Path.Combine(Fav, file));
        Assert.Equal(["TargetModel\tBCDx36HP", "FormatVersion\t1.00"], lines.Take(2));
        Assert.Equal("Conventional\t\t\tMarine\tOff\t\tConventional\tOff\tOff\t0\tOff\tOff\t400\tAuto\t8", lines[2]);
        Assert.Equal(Dqk, lines[3]);
        Assert.Equal("C-Group\t\t\tCalling\tOff\t0.000000\t0.000000\t0.0\tCircle\t0\tGlobal", lines[4]);
        Assert.Equal("C-Freq\t\t\tCh 16\tOff\t156800000\tFM\t\t21\tOff\t2\t0\tOff\tAuto\tOff\tOn\tOff\tOff", lines[5]);
        Assert.StartsWith("C-Group\t\t\tWorking\tOff\t0.000000", lines[6]);
        Assert.StartsWith("C-Freq\t\t\tCh 68\tOn\t156425000\tNFM\t\t", lines[7]);

        var back = Card.ReadFavoritesList(Card.ReadFavoritesLists().Single(f => f.Name == "Marine"));
        Assert.Equal(["Ch 16", "Ch 68"], back.Entries.Select(e => e.Name));
        Assert.Equal(["Calling", "Working"], back.Entries.Select(e => e.Department));

        // Same name again is refused.
        Assert.Throws<InvalidOperationException>(() => Card.WriteConventionalList(list));
    }

    private static readonly string ScannerTrunkFile =
        "TargetModel\tBCDx36HP\r\nFormatVersion\t1.00\r\n" +
        "Trunk\t\t\tCounty P25\tOff\t11/13/2020 11:58:57 PM\tP25Standard\tOff\t\t\tIgnore\t\tOn\t7\t\tOff\tOff\t\tOff\tOff\tOn\r\n" +
        Dqk + "\r\n" +
        "Site\t\t\tCounty Simulcast\tOff\t32.896944\t-97.038056\t5\tAUTO\tStandard\tWide\tCircle\tOff\t\t\t\tOff\t\t\r\n" +
        "T-Freq\t\t\t\tOff\t857887500\t4\tSrch\r\n" +
        "T-Freq\t\t\t\tOff\t858887500\t5\tSrch\r\n" +
        "T-Group\t\t\tFire\tOff\t32.77\t-96.77\t22\tCircle\t\r\n" +
        "TGID\t\t\tFire Disp\tOff\t800\tALL\t2\t2\t0\tOff\tAuto\tOff\tOn\tOff\tOff\tSrch\r\n";

    [Fact]
    public void Writes_a_found_trunked_system_using_the_cards_own_layout()
    {
        File.WriteAllText(Path.Combine(Fav, "f_000009.hpd"), ScannerTrunkFile);
        File.AppendAllText(Path.Combine(Fav, "f_list.cfg"), "F-List\tCounty\tf_000009.hpd\tOff\tOn\tOff\t0\tOff\tOff\tOff\t\r\n");
        Assert.Equal(["P25Standard"], Card.TrunkTypesOnCard());

        var (file, backup, _) = Card.WriteTrunkedSystem("Found 851", "System 1 (800 MHz)", "Motorola", "Found by SDR", [851_012_500, 851_062_500, 851_162_500]);
        _created.Add(backup);
        Assert.Equal("f_000010.hpd", file);
        Assert.Equal("F-List\tFound 851\tf_000010.hpd\tOff\tOn\tOff\t0\tOff\tOff\tOff\t", File.ReadAllLines(Path.Combine(Fav, "f_list.cfg")).Last());

        // From the scanner-written system (blank ids): the type set, ID search on, the quick key and number tag cleared,
        // the site's location cleared, a T-Freq per frequency without LCN, one empty talkgroup group.
        var lines = File.ReadAllLines(Path.Combine(Fav, file));
        Assert.Equal(["TargetModel\tBCDx36HP", "FormatVersion\t1.00"], lines.Take(2));
        var trunk = lines[2].Split('\t');
        Assert.Equal(("Trunk", "System 1 (800 MHz)", "Off", "Motorola", "On", "Off", ""), (trunk[0], trunk[3], trunk[4], trunk[6], trunk[7], trunk[12], trunk[13]));
        Assert.True(DateTime.TryParse(trunk[5], System.Globalization.CultureInfo.InvariantCulture, out _));
        Assert.Equal(Dqk, lines[3]);
        Assert.Equal("Site\t\t\tFound by SDR\tOff\t0.000000\t0.000000\t0.0\tAUTO\tStandard\tWide\tCircle\tOff\t\t\t\tOff\t\t", lines[4]);
        Assert.Equal(["T-Freq\t\t\t\tOff\t851012500\t0\tSrch", "T-Freq\t\t\t\tOff\t851062500\t0\tSrch", "T-Freq\t\t\t\tOff\t851162500\t0\tSrch"], lines[5..8]);
        Assert.Equal("T-Group\t\t\tFound talkgroups\tOff\t0.000000\t0.000000\t0.0\tCircle\t", lines[8]);
        Assert.Equal(9, lines.Length);

        // Read back: a trunked list with no talkgroups yet.
        Assert.Empty(Card.ReadFavoritesList(Card.ReadFavoritesLists().Single(f => f.Name == "Found 851")).Entries);
        Assert.Throws<InvalidOperationException>(() => Card.WriteTrunkedSystem("Found 851", "x", "Motorola", "x", [851_012_500]));
    }

    [Fact]
    public void Writes_a_trunked_system_with_its_talkgroups_in_the_cards_own_layout()
    {
        File.WriteAllText(Path.Combine(Fav, "f_000009.hpd"), ScannerTrunkFile);
        File.AppendAllText(Path.Combine(Fav, "f_list.cfg"), "F-List\tCounty\tf_000009.hpd\tOff\tOn\tOff\t0\tOff\tOff\tOff\t\r\n");

        TrunkTalkgroup[] tgs =
        [
            new("Law", "PD Disp", 1001, "DIGITAL", 2),
            new("Fire", "FD Enc", 2001, "DIGITAL", 3, Avoid: true),
            new("Law", "PD Tac", 1002),   // no function tag: the card's is kept
        ];
        var (file, backup, written) = Card.WriteTrunkedSystem("Metro", "Metro P25", "P25Standard", "Simulcast", [857_887_500, 858_887_500], tgs);
        _created.Add(backup);
        Assert.Equal(3, written);

        var lines = File.ReadAllLines(Path.Combine(Fav, file));
        Assert.Equal(
        [
            "T-Group\t\t\tLaw\tOff\t0.000000\t0.000000\t0.0\tCircle\t",
            "TGID\t\t\tPD Disp\tOff\t1001\tDIGITAL\t2\t2\t0\tOff\tAuto\tOff\tOn\tOff\tOff\tSrch",
            "TGID\t\t\tPD Tac\tOff\t1002\tALL\t2\t2\t0\tOff\tAuto\tOff\tOn\tOff\tOff\tSrch",
            "T-Group\t\t\tFire\tOff\t0.000000\t0.000000\t0.0\tCircle\t",
            "TGID\t\t\tFD Enc\tOn\t2001\tDIGITAL\t3\t2\t0\tOff\tAuto\tOff\tOn\tOff\tOff\tSrch",
        ], lines[7..]);

        var back = Card.ReadFavoritesList(Card.ReadFavoritesLists().Single(f => f.Name == "Metro"));
        Assert.Equal([("1001", "Law"), ("1002", "Law"), ("2001", "Fire")], back.Entries.Select(e => (e.Tgid, e.Department)));
        Assert.True(back.Entries[2].Avoid);
    }

    [Fact]
    public void Talkgroups_are_left_out_when_the_card_has_none_to_copy()
    {
        // A trunked system without a TGID record: the layout of a talkgroup is unknown.
        var noTgid = ScannerTrunkFile[..ScannerTrunkFile.IndexOf("TGID", StringComparison.Ordinal)];
        File.WriteAllText(Path.Combine(Fav, "f_000009.hpd"), noTgid);
        File.AppendAllText(Path.Combine(Fav, "f_list.cfg"), "F-List\tCounty\tf_000009.hpd\tOff\tOn\tOff\t0\tOff\tOff\tOff\t\r\n");
        var (file, backup, written) = Card.WriteTrunkedSystem("Metro", "Metro P25", "P25Standard", "Simulcast", [857_887_500], [new("Law", "PD", 1001)]);
        _created.Add(backup);
        Assert.Equal(0, written);
        Assert.Equal("T-Group\t\t\tFound talkgroups\tOff\t0.000000\t0.000000\t0.0\tCircle\t", File.ReadAllLines(Path.Combine(Fav, file)).Last());
    }

    [Fact]
    public void Refuses_to_write_a_trunked_system_without_a_trunked_template()
    {
        // The fixture's own trunked list has no T-Freq records to copy.
        var ex = Assert.Throws<InvalidOperationException>(() => Card.WriteTrunkedSystem("X", "X", "P25Standard", "X", [851_012_500]));
        Assert.Contains("No trunked system", ex.Message);
        Assert.Equal(3, Card.ReadFavoritesLists().Count);
    }

    [Fact]
    public void Refuses_to_write_without_a_conventional_template()
    {
        File.Delete(Path.Combine(Fav, "f_000002.hpd"));
        File.Delete(Path.Combine(Fav, "f_000003.hpd"));
        var list = new FrequencyList { Name = "X", Entries = [new() { Name = "a", FrequencyHz = 156_800_000 }] };
        var ex = Assert.Throws<InvalidOperationException>(() => Card.WriteConventionalList(list));
        Assert.Contains("No conventional favorites list", ex.Message);
        Assert.Equal(3, Card.ReadFavoritesLists().Count); // nothing changed
    }

    [Fact]
    public void Backup_skips_database_and_restore_undoes_changes()
    {
        var zip = Path.Combine(_root, "b.zip");
        Card.Backup(zip);
        using (var z = ZipFile.OpenRead(zip))
        {
            var names = z.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("favorites_lists/f_list.cfg", names);
            Assert.Contains("favorites_lists/f_000002.hpd", names);
            Assert.Contains("profile.cfg", names);
            Assert.DoesNotContain(names, n => n.StartsWith("HPDB/", StringComparison.Ordinal));
        }

        _created.Add(Card.WriteConventionalList(new FrequencyList { Name = "Temp", Entries = [new() { Name = "a", FrequencyHz = 156_800_000 }] }).BackupPath);
        File.WriteAllText(Path.Combine(Bcd, "profile.cfg"), "changed");
        Assert.Equal(4, Card.ReadFavoritesLists().Count);

        var safety = Card.Restore(zip);
        _created.Add(safety);

        Assert.True(File.Exists(safety));
        Assert.Equal(3, Card.ReadFavoritesLists().Count);
        Assert.False(File.Exists(Path.Combine(Fav, "f_000004.hpd")));
        Assert.Contains("Backlight", File.ReadAllText(Path.Combine(Bcd, "profile.cfg")));
        Assert.True(File.Exists(Path.Combine(Bcd, "HPDB", "s_000001.hpd"))); // database untouched

        File.WriteAllText(Path.Combine(_root, "not-a-backup.zip"), "");
        Assert.ThrowsAny<Exception>(() => Card.Restore(Path.Combine(_root, "not-a-backup.zip")));

        // A zip entry that climbs out of the favorites folder is refused before anything changes.
        var evil = Path.Combine(_root, "evil.zip");
        using (var z = ZipFile.Open(evil, ZipArchiveMode.Create))
        {
            z.CreateEntry("favorites_lists/f_list.cfg");
            z.CreateEntry("favorites_lists/../../escaped.txt");
        }
        Assert.Throws<InvalidDataException>(() => Card.Restore(evil));
        Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
        Assert.Equal(3, Card.ReadFavoritesLists().Count);
    }

    [Fact]
    public void Writes_tones_in_the_scanners_own_audio_option_format_and_reads_them_back()
    {
        var list = new FrequencyList
        {
            Name = "Found",
            Entries =
            [
                new() { System = "Signal finder", Department = "VHF high", Name = "Fire", FrequencyHz = 154_430_000, Modulation = "NFM", Tone = "CTCSS 156.7" },
                new() { System = "Signal finder", Department = "VHF high", Name = "EMS", FrequencyHz = 155_340_000, Modulation = "NFM", Tone = "D023N" },
                new() { System = "Signal finder", Department = "VHF high", Name = "PD", FrequencyHz = 155_760_000, Modulation = "AUTO", Tone = "NAC 293" },
                new() { System = "Signal finder", Department = "VHF high", Name = "Open", FrequencyHz = 155_820_000, Modulation = "NFM" },
            ],
        };
        var (file, backup, _) = Card.WriteConventionalList(list);
        _created.Add(backup);

        var audio = File.ReadAllLines(Path.Combine(Fav, file)).Where(l => l.StartsWith("C-Freq	", StringComparison.Ordinal))
            .Select(l => l.Split('	')[7]).ToList();
        Assert.Equal(["TONE=C156.7", "TONE=D023", "NAC=293", ""], audio);

        var back = Card.ReadFavoritesList(Card.ReadFavoritesLists().Single(f => f.Name == "Found"));
        Assert.Equal(["CTCSS 156.7", "DCS 023", "NAC 293", ""], back.Entries.Select(e => e.Tone));

        // Lists the scanner wrote keep their tones when read.
        var others = Card.ReadFavoritesLists().Where(f => f.FileName != file).SelectMany(f => Card.ReadFavoritesList(f).Entries).ToList();
        Assert.Contains(others, e => e.Tone == "CTCSS 67.0");
        Assert.Contains(others, e => e.Tone == "CTCSS 151.4");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        // Safety backups go to the real data folder; remove only the ones these tests created.
        foreach (var f in _created)
            try { File.Delete(f); } catch (IOException) { }
    }
}
