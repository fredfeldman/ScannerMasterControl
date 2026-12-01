using System.Text;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Transport;

namespace Uniden.Tests;

public class GltPagingTests
{
    private static int CountItems(IEnumerable<string> pages, string tag) =>
        pages.Sum(p => p.Split('\n').Count(l => l.TrimStart().StartsWith($"<{tag} ", StringComparison.Ordinal)));

    [Theory]
    [InlineData("glt-dept-93", "DEPT", 9)]
    [InlineData("glt-site-93", "SITE", 2)]
    [InlineData("glt-tgid-285", "TGID", 2)]
    [InlineData("glt-cfreq-4226", "CFREQ", 3)]
    [InlineData("glt-sys-18", "SYS", 1)]
    public void Real_pages_combine_into_one_list(string folder, string tag, int pageCount)
    {
        var raw = TestData.GltPages(folder);
        Assert.Equal(pageCount, raw.Count);

        var pages = raw.Select(GltReply.Parse).ToList();
        Assert.Equal(Enumerable.Range(1, pageCount), pages.Select(p => p.FooterNumber!.Value));
        Assert.All(pages.SkipLast(1), p => Assert.False(p.EndOfTransfer));
        Assert.True(pages[^1].EndOfTransfer);

        var list = GltReply.Combine(pages);
        Assert.Equal(CountItems(raw, tag), list.Items.Count);
        Assert.All(list.Items, i => Assert.Equal(tag, i.Tag));
        Assert.Equal(list.Items.Count, list.Items.Select(i => i.Index).Distinct().Count());
    }

    [Fact]
    public void Item_attributes_from_each_level()
    {
        var sys = GltReply.Parse(TestData.GltPages("glt-sys-18")[0]).Items.First(i => i.Name == "GMRS");
        Assert.Equal(("GMRS", 4223u, "Conventional", 6), (sys.Name, sys.Index!.Value, sys["Type"], sys.QuickKey!.Value));

        var tg = GltReply.Combine(TestData.GltPages("glt-tgid-285").Select(GltReply.Parse).ToList()).Items[0];
        Assert.Equal(("Arl FD 1", "7017", "Fire Dispatch", "DIGITAL"), (tg.Name, tg["TGID"], tg["SvcType"], tg["AudioType"]));
        Assert.Null(tg.NumberTag);

        var cf = GltReply.Combine(TestData.GltPages("glt-cfreq-4226").Select(GltReply.Parse).ToList()).Items[0];
        Assert.Equal(462_550_000L, UnidenValues.ParseFrequencyHz(cf["Freq"]));
    }

    [Fact]
    public void Footer_peek()
    {
        Assert.Equal((3, false), GltReply.PeekFooter("<GLT>\n<Footer No=\"3\" EOT=\"0\"/>\n</GLT>"));
        Assert.Equal((null, null), GltReply.PeekFooter("<GLT><FL Index=\"1\"/></GLT>"));
    }

    [Fact]
    public void Real_byte_stream_of_one_request_yields_nine_pages_in_order()
    {
        var frames = new UnidenFramer().Push(Encoding.UTF8.GetString(TestData.GltDeptStream)).Where(f => f.Command == "GLT").ToList();
        var started = false;
        var verdicts = frames.Select(f => ScannerSession.ClassifyGltPage(f, ref started)).ToList();

        Assert.Equal(9, frames.Count);
        Assert.Equal([.. Enumerable.Repeat(PageVerdict.Continue, 8), PageVerdict.Last], verdicts);
    }

    [Fact]
    public void Stale_pages_before_page_one_are_skipped()
    {
        UnidenFrame Page(int no, bool eot) =>
            new(DateTimeOffset.UtcNow, "GLT", $"<GLT><Footer No=\"{no}\" EOT=\"{(eot ? 1 : 0)}\"/></GLT>", "GLT,<XML>,", true, true);

        var started = false;
        var verdicts = new[] { Page(4, false), Page(5, true), Page(1, false), Page(2, true) }
            .Select(f => ScannerSession.ClassifyGltPage(f, ref started));
        Assert.Equal([PageVerdict.Skip, PageVerdict.Skip, PageVerdict.Continue, PageVerdict.Last], verdicts);

        var errStarted = false;
        Assert.Equal(PageVerdict.Last, ScannerSession.ClassifyGltPage(
            new UnidenFrame(DateTimeOffset.UtcNow, "GLT", "GLT,NG", "GLT,NG", false, true), ref errStarted));
    }

    [Fact]
    public void Favorites_quick_keys()
    {
        var states = Replies.FavoritesQuickKeys(PlainReply.Parse("FQK," + string.Join(',', Enumerable.Repeat("0", 100))));
        Assert.Equal(100, states.Count);
        Assert.All(states, s => Assert.Equal(QuickKeyState.NotAssigned, s));

        var cmd = UnidenCommands.SetFavoritesQuickKeys([QuickKeyState.On, .. Enumerable.Repeat(QuickKeyState.NotAssigned, 98), QuickKeyState.Off]);
        Assert.StartsWith("FQK,1,0,0", cmd);
        Assert.EndsWith(",0,2", cmd);
        Assert.Equal(101, cmd.Split(',').Length);
        Assert.Throws<ArgumentException>(() => UnidenCommands.SetFavoritesQuickKeys([QuickKeyState.On]));
    }
}

public class SessionListTests
{
    private static readonly ScannerSessionOptions Fast = new()
    {
        QueryTimeout = TimeSpan.FromMilliseconds(500),
        ReconnectDelays = [TimeSpan.FromMilliseconds(50)],
        HealthCheckPeriod = TimeSpan.FromMilliseconds(25),
    };

    [Fact]
    public async Task Collects_all_streamed_pages_and_ignores_stale_ones()
    {
        var device = new FakeScanner();
        await using var session = new ScannerSession(device.CreateTransport, Fast);
        await session.SetPushIntervalAsync(5); // pushes interleave with the pages
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        var pages = TestData.GltPages("glt-dept-93");
        device.StaleGltPages.AddRange(TestData.GltPages("glt-site-93").Skip(1)); // tail of an older SITE list

        var depts = await session.GetListAsync(GltListType.Departments, [93]);
        Assert.Equal(pages.Sum(p => p.Split('\n').Count(l => l.Contains("<DEPT "))), depts.Items.Count);
        Assert.All(depts.Items, i => Assert.Equal("DEPT", i.Tag));
        Assert.True(depts.EndOfTransfer);

        // The link is back in step: the next query gets its own reply.
        Assert.Equal(5, Replies.Volume(await session.QueryPlainAsync(UnidenCommands.GetVolume)));
        var fl = await session.GetListAsync(GltListType.FavoritesLists);
        Assert.Equal("FL", fl.Items[0].Tag);

        var qk = await session.GetFavoritesQuickKeysAsync();
        Assert.Equal((QuickKeyState.On, QuickKeyState.Off), (qk[3], qk[7]));
    }
}
