using ScannerMaster.Core;
using Xunit;

namespace Uniden.Tests;

public sealed class IdBookTests
{
    private static IdBook Book(params IdEntry[] entries)
    {
        var b = new IdBook();
        b.Replace(entries);
        return b;
    }

    [Fact]
    public void Names_come_from_the_closest_match()
    {
        var b = Book(
            new IdEntry { Kind = IdKind.Unit, Id = "1000..1099", Name = "Fire" },
            new IdEntry { Kind = IdKind.Unit, Id = "1005", Name = "Engine 5" },
            new IdEntry { Kind = IdKind.Unit, Id = "1005", Name = "County Engine 5", System = "County P25" },
            new IdEntry { Kind = IdKind.Talkgroup, Id = "1005", Name = "Fire Dispatch" });

        Assert.Equal("Engine 5", b.NameOf(IdKind.Unit, "1005", "City"));
        Assert.Equal("County Engine 5", b.NameOf(IdKind.Unit, "1005", "county p25"));
        Assert.Equal("Fire", b.NameOf(IdKind.Unit, "1042", null));
        Assert.Equal("Engine 5", b.NameOf(IdKind.Unit, "01005", null));   // leading zero
        Assert.Null(b.NameOf(IdKind.Unit, "1100", null));
        Assert.Equal("Fire Dispatch", b.NameOf(IdKind.Talkgroup, "1005", null));
        Assert.Equal("1005 Engine 5", b.Label(IdKind.Unit, "1005", null));
        Assert.Equal("77", b.Label(IdKind.Unit, "77", null));
        Assert.Equal("", b.Label(IdKind.Unit, null, null));
    }

    [Fact]
    public void Alerts_match_talkgroups_and_units_of_the_call()
    {
        var b = Book(
            new IdEntry { Kind = IdKind.Talkgroup, Id = "1:234", Alert = true },
            new IdEntry { Kind = IdKind.Unit, Id = "500..599", Alert = true, System = "Metro" },
            new IdEntry { Kind = IdKind.Unit, Id = "42", Name = "no alert" });

        Assert.Single(b.AlertsFor("1:234", "42", "Metro"));
        Assert.Equal(2, b.AlertsFor("1:234", "550", "Metro").Count);
        Assert.Empty(b.AlertsFor("1:235", "550", "Elsewhere"));
        Assert.Empty(b.AlertsFor(null, null, null));
    }

    [Fact]
    public void Csv_round_trips_and_reads_other_headers()
    {
        var entries = new[]
        {
            new IdEntry { Kind = IdKind.Talkgroup, Id = "2001", Name = "Ops, North", Alert = true, System = "Metro" },
            new IdEntry { Kind = IdKind.Unit, Id = "-5", Name = "=odd" },
        };
        var w = new StringWriter();
        IdBook.WriteCsv(w, entries);
        var back = IdBook.ReadCsv(new StringReader(w.ToString()), out var warnings);
        Assert.Empty(warnings);
        Assert.Equal(2, back.Count);
        Assert.Equal("Ops, North", back[0].Name);
        Assert.True(back[0].Alert);
        Assert.Equal(IdKind.Talkgroup, back[0].Kind);
        Assert.Equal("-5", back[1].Id);
        Assert.Equal("=odd", back[1].Name);

        // A RadioReference talkgroup export: DEC and Alpha Tag, no Type column.
        var rr = IdBook.ReadCsv(new StringReader("DEC,HEX,Alpha Tag,Mode,Description\n1001,3e9,FD Disp,D,Fire Dispatch\n"), out _);
        Assert.Equal(IdKind.Talkgroup, rr[0].Kind);
        Assert.Equal("1001", rr[0].Id);
        Assert.Equal("FD Disp", rr[0].Name);

        // A unit list.
        var units = IdBook.ReadCsv(new StringReader("Radio ID,Alias\n7001,Medic 1\n,blank\n"), out var w2);
        Assert.Equal(IdKind.Unit, units.Single().Kind);
        Assert.Single(w2);
        Assert.Throws<FormatException>(() => IdBook.ReadCsv(new StringReader("Name\nx\n"), out _));
    }

    [Fact]
    public void Saves_and_loads()
    {
        var path = Path.Combine(Path.GetTempPath(), $"smc-ids-{Guid.NewGuid():N}.json");
        try
        {
            var b = Book(new IdEntry { Kind = IdKind.Talkgroup, Id = "9", Name = "Nine", Alert = true }, new IdEntry { Id = "" });
            b.Save(path);
            var c = new IdBook();
            c.Load(path);
            var e = Assert.Single(c.Entries);
            Assert.Equal(("9", "Nine", true, IdKind.Talkgroup), (e.Id, e.Name, e.Alert, e.Kind));
            Assert.DoesNotContain("IsRange", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".bak");
        }
    }
}
