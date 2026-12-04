using System.Net;
using System.Text;
using ScannerMaster.Core.RadioReference;
using Xunit;

namespace Uniden.Tests;

/// <summary>The RadioReference client and lookups, against canned replies in the service's rpc/encoded style.</summary>
public sealed class RadioReferenceTests : IDisposable
{
    private readonly string _cacheFile = Path.Combine(Path.GetTempPath(), "smc-rr-" + Guid.NewGuid().ToString("N") + ".json");

    public void Dispose()
    {
        if (File.Exists(_cacheFile)) File.Delete(_cacheFile);
    }

    /// <summary>Answers each SOAP action with a canned reply and keeps the requests.</summary>
    private sealed class FakeService(Func<string, string, string?> answer) : HttpMessageHandler
    {
        public List<(string Action, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var action = request.Headers.GetValues("SOAPAction").Single().Trim('"');
            action = action[(action.IndexOf('#') + 1)..];
            var body = await request.Content!.ReadAsStringAsync(ct);
            Requests.Add((action, body));
            var reply = answer(action, body);
            return reply is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = Latin1(Envelope(Fault("Server", "Unknown method"))) }
                : new HttpResponseMessage(reply.Contains("<SOAP-ENV:Fault>") ? HttpStatusCode.InternalServerError : HttpStatusCode.OK) { Content = Latin1(reply) };
        }

        private static ByteArrayContent Latin1(string xml)
        {
            var c = new ByteArrayContent(Encoding.Latin1.GetBytes(xml));
            c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/xml") { CharSet = "ISO-8859-1" };
            return c;
        }
    }

    private static string Envelope(string body) =>
        "<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?><SOAP-ENV:Envelope SOAP-ENV:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\" " +
        "xmlns:SOAP-ENV=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" " +
        "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:SOAP-ENC=\"http://schemas.xmlsoap.org/soap/encoding/\" " +
        "xmlns:tns=\"http://api.radioreference.com/soap2\"><SOAP-ENV:Body>" + body + "</SOAP-ENV:Body></SOAP-ENV:Envelope>";

    private static string Fault(string code, string text) =>
        $"<SOAP-ENV:Fault><faultcode xsi:type=\"xsd:string\">{code}</faultcode><faultstring xsi:type=\"xsd:string\">{text}</faultstring></SOAP-ENV:Fault>";

    private static string Return(string method, string inner) =>
        Envelope($"<ns1:{method}Response xmlns:ns1=\"http://api.radioreference.com/soap2\"><return>{inner}</return></ns1:{method}Response>");

    private static string Array(string type, params string[] items) =>
        string.Concat(items.Select(i => $"<item xsi:type=\"tns:{type}\">{i}</item>"));

    // ------------------------------------------------------------------ a small made-up county

    private const string Zip = "<zipCode>80903</zipCode><lat>38.83</lat><lon>-104.82</lon><city>Colorado Springs</city><stid>8</stid><ctid>3001</ctid>";

    private static readonly string County =
        "<ctid>3001</ctid><countyName>Example</countyName><stid>8</stid>" +
        "<cats>" + Array("cat",
            "<cid>1</cid><cName>Law Enforcement</cName><subcats>" + Array("subcat", "<scid>11</scid><scName>Sheriff</scName>") + "</subcats>",
            "<cid>2</cid><cName>Fire</cName><subcats>" + Array("subcat", "<scid>21</scid><scName>County Fire</scName>") + "</subcats>") + "</cats>" +
        "<trsList>" + Array("TrsListDef",
            "<sid>500</sid><sName>Example Business LTR</sName><sType>3</sType><sCity>Town</sCity>",
            "<sid>501</sid><sName>Example County P25</sName><sType>8</sType><sCity>County</sCity>") + "</trsList>";

    private static string Freq(string mhz, string alpha, string descr, string tone, int scid, int ctid, string mode = "FMN", int tag = 2) =>
        $"<out>{mhz}</out><in></in><callsign>KAB123</callsign><descr>{descr}</descr><alpha>{alpha}</alpha><tone>{tone}</tone><mode>{mode}</mode>" +
        $"<class>BM</class><tags>{Array("tag", $"<tagId>{tag}</tagId><tagDescr>Law Dispatch</tagDescr>")}</tags><scid>{scid}</scid><sid>0</sid><aid>0</aid><ctid>{ctid}</ctid><enc>0</enc>";

    private static readonly string Sites500 =
        Array("TrsSite", "<siteId>9000</siteId><sid>500</sid><siteNumber>1</siteNumber><siteDescr>Town</siteDescr><siteFreqs>" +
            Array("TrsSiteFreq", "<lcn>1</lcn><freq>851.0125</freq><use></use>", "<lcn>2</lcn><freq>851.5125</freq><use></use>") + "</siteFreqs>");

    private static readonly string Sites501 =
        Array("TrsSite",
            "<siteId>9101</siteId><sid>501</sid><siteNumber>1</siteNumber><siteDescr>North Simulcast</siteDescr><nac>293</nac><siteFreqs>" +
                Array("TrsSiteFreq", "<lcn>0</lcn><freq>851.2625</freq><use></use>", "<lcn>0</lcn><freq>851.0125</freq><use>d</use>",
                    "<lcn>0</lcn><freq>852.1125</freq><use>a</use>") + "</siteFreqs>",
            "<siteId>9102</siteId><sid>501</sid><siteNumber>2</siteNumber><siteDescr>South</siteDescr><siteFreqs>" +
                Array("TrsSiteFreq", "<lcn>0</lcn><freq>853.0000</freq><use>d</use>") + "</siteFreqs>");

    private static readonly string Types =
        Array("trsTypeDef", "<sType>3</sType><sTypeDescr>LTR Standard</sTypeDescr>", "<sType>8</sType><sTypeDescr>Project 25 Phase II</sTypeDescr>");

    private static string? Answer(string action, string body) => action switch
    {
        "getUserData" => Return(action, "<username>tester</username><subExpireDate>2027-05-01</subExpireDate>"),
        "getZipcodeInfo" when body.Contains(">80903<") => Return(action, Zip),
        "getZipcodeInfo" => Envelope(Fault("ZIP", "Invalid zipcode")),
        "getCountyInfo" => Return(action, County),
        "getStateInfo" => Return(action, "<stid>8</stid><stateName>Colorado</stateName><trsList></trsList>"),
        "searchCountyFreq" when body.Contains(">155.475<") => Return(action, Array("searchFreqResult",
            Freq("155.4750", "Statewide", "Statewide Mutual Aid", "", 0, 3002),
            Freq("155.4750", "SO Disp", "Sheriff Dispatch", "156.7 PL", 11, 3001))),
        "searchCountyFreq" => Return(action, ""),
        "searchStateFreq" when body.Contains(">154.28<") => Return(action, Array("searchFreqResult",
            Freq("154.2800", "Fire Mutual", "Fire Mutual Aid", "", 0, 3009, tag: 3))),
        "searchStateFreq" => Return(action, ""),
        "getTrsSites" when body.Contains(">500<") => Return(action, Sites500),
        "getTrsSites" => Return(action, Sites501),
        "getTrsType" => Return(action, Types),
        "getTrsTalkgroupCats" => Return(action, Array("TalkgroupCat", "<tgCid>71</tgCid><sid>501</sid><tgCname>Sheriff</tgCname>",
            "<tgCid>72</tgCid><sid>501</sid><tgCname>Fire</tgCname>")),
        "getTrsTalkgroups" => Return(action, Array("Talkgroup",
            "<tgId>1</tgId><tgDec>1001</tgDec><tgAlpha>SO Disp</tgAlpha><tgDescr>Sheriff Dispatch</tgDescr><tgMode>D</tgMode><enc>0</enc><tgCid>71</tgCid>" +
                "<tags>" + Array("tag", "<tagId>2</tagId><tagDescr>Law Dispatch</tagDescr>") + "</tags>",
            "<tgId>2</tgId><tgDec>1002</tgDec><tgAlpha></tgAlpha><tgDescr>Sheriff Tactical with a very long description</tgDescr><tgMode>E</tgMode><enc>2</enc><tgCid>71</tgCid><tags></tags>",
            "<tgId>3</tgId><tgDec>2001</tgDec><tgAlpha>Fire Disp</tgAlpha><tgDescr>Fire Dispatch</tgDescr><tgMode>A</tgMode><enc>0</enc><tgCid>99</tgCid>" +
                "<tags>" + Array("tag", "<tagId>3</tagId><tagDescr>Fire Dispatch</tagDescr>") + "</tags>")),
        _ => null,
    };

    private static RadioReferenceLogin TestLogin => new("tester", "p<w>&d", "KEY-123");

    private (RadioReferenceLookup Lookup, FakeService Service, RadioReferenceClient Client) Make(string? cacheFile = null, Func<DateTime>? now = null)
    {
        var service = new FakeService(Answer);
        var client = new RadioReferenceClient(TestLogin, service);
        return (new RadioReferenceLookup(client, new RadioReferenceCache(cacheFile, now)), service, client);
    }

    // ------------------------------------------------------------------ tests

    [Fact]
    public async Task Requests_carry_the_login_and_version_and_faults_become_errors()
    {
        var (lookup, service, client) = Make();
        using var _ = client;
        var user = await lookup.CheckLoginAsync();
        Assert.Equal(("tester", "2027-05-01"), (user.Username, user.SubscriptionEnds));

        var body = Assert.Single(service.Requests).Body;
        Assert.Contains("<tns:getUserData>", body);
        Assert.Contains("<password xsi:type=\"xsd:string\">p&lt;w&gt;&amp;d</password>", body);   // escaped
        Assert.Contains("<appKey xsi:type=\"xsd:string\">KEY-123</appKey>", body);
        Assert.Contains("<version xsi:type=\"xsd:string\">18</version>", body);
        Assert.Contains("<style xsi:type=\"xsd:string\">rpc</style>", body);

        var ex = await Assert.ThrowsAsync<RadioReferenceException>(() => lookup.PlaceAsync(99999));
        Assert.Equal("ZIP", ex.Code);
        Assert.Contains("Invalid zipcode", ex.Message);

        // Nothing is sent without a complete login.
        using var empty = new RadioReferenceClient(new RadioReferenceLogin("tester", "", "KEY"), service);
        var auth = await Assert.ThrowsAsync<RadioReferenceException>(() => empty.GetUserAsync());
        Assert.True(auth.IsLoginProblem);
        Assert.Equal(2, service.Requests.Count);
        Assert.DoesNotContain("p<w>", TestLogin.ToString());
    }

    [Fact]
    public async Task A_frequency_is_named_from_the_county_preferring_the_matching_tone()
    {
        var (lookup, service, client) = Make();
        using var _ = client;
        var place = await lookup.PlaceAsync(80903);
        Assert.Equal("Example County (Colorado Springs 80903)", place.ToString());
        Assert.Equal("Law Enforcement / Sheriff", place.County.Subcategories[11]);
        Assert.Equal(2, place.County.Systems.Count);

        var m = await lookup.LookUpAsync(155_475_000, "CTCSS 156.7", place, searchState: true);
        Assert.NotNull(m);
        Assert.Equal(("SO Disp", "Sheriff Dispatch", "Law Enforcement / Sheriff", "CTCSS 156.7", "county", 1),
            (m.Name, m.Description, m.Department, m.Tone, m.Where, m.Others));
        Assert.Equal("Sheriff Dispatch · Law Enforcement / Sheriff · FMN · CTCSS 156.7 (+1 more)", m.Summary);
        Assert.Contains("<freq xsi:type=\"xsd:decimal\">155.475</freq>", service.Requests.Last().Body);

        // Nothing in the county: the state is searched.
        var state = await lookup.LookUpAsync(154_280_000, "", place, searchState: true);
        Assert.Equal(("Fire Mutual", "state"), (state!.Name, state.Where));
        Assert.EndsWith("(elsewhere in the state)", state.Summary);
        Assert.Null(await lookup.LookUpAsync(154_280_000, "", place, searchState: false));
        Assert.Null(await lookup.LookUpAsync(460_000_000, "", place, searchState: true));
    }

    [Fact]
    public async Task Lookups_are_cached_on_disk_until_they_expire()
    {
        var now = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var (lookup, service, client) = Make(_cacheFile, () => now);
        using (client)
        {
            var place = await lookup.PlaceAsync(80903);
            await lookup.LookUpAsync(155_475_000, "", place, true);
            var asked = service.Requests.Count;
            await lookup.LookUpAsync(155_475_000, "", await lookup.PlaceAsync(80903), true);
            Assert.Equal(asked, service.Requests.Count);
            lookup.SaveCache();
        }
        Assert.DoesNotContain("KEY-123", File.ReadAllText(_cacheFile));
        Assert.DoesNotContain("p<w>", File.ReadAllText(_cacheFile));

        // A new run reads the file; a week later the search is still fresh, three weeks later it's asked again.
        var (again, service2, client2) = Make(_cacheFile, () => now.AddDays(7));
        using (client2)
        {
            var m = await again.LookUpAsync(155_475_000, "", await again.PlaceAsync(80903), true);
            Assert.Equal("SO Disp", m!.Name);
            Assert.Empty(service2.Requests);
            again.Refresh = true;
            await again.LookUpAsync(155_475_000, "", await again.PlaceAsync(80903), true);
            Assert.Equal(["getZipcodeInfo", "getCountyInfo", "searchCountyFreq"], service2.Requests.Select(r => r.Action));
        }
        var (later, service3, client3) = Make(_cacheFile, () => now.AddDays(21));
        using (client3)
        {
            await later.LookUpAsync(155_475_000, "", await later.PlaceAsync(80903), true);
            Assert.Contains(service3.Requests, r => r.Action == "searchCountyFreq");
        }
    }

    [Fact]
    public async Task A_found_trunked_system_is_matched_to_the_site_holding_its_control_channel()
    {
        var (lookup, _, client) = Make();
        using var c = client;
        var place = await lookup.PlaceAsync(80903);

        // 851.0125 is on both systems, but only the P25 site lists it as a control channel, and 851.2625 is there too.
        var m = await lookup.MatchSystemAsync([851_012_500], [851_262_500, 860_000_000], place, searchState: true);
        Assert.NotNull(m);
        Assert.Equal(("Example County P25", "Project 25 Phase II", "North Simulcast", 2, 3), (m.System.Name, m.TypeName, m.SiteName, m.Matched, m.Found));
        Assert.Equal([851_012_500L, 852_112_500, 851_262_500], m.SiteHz);   // control channels first
        Assert.Equal([851_012_500L, 852_112_500], m.ControlHz);
        Assert.Equal("P25Standard", RadioReferenceLookup.CardType(m.TypeName, []));

        Assert.Null(await lookup.MatchSystemAsync([862_000_000], [], place, searchState: true));
    }

    [Fact]
    public async Task Talkgroups_come_with_category_audio_type_and_function_tag()
    {
        var (lookup, _, client) = Make();
        using var c = client;
        var tgs = await lookup.TalkgroupsAsync(501);
        Assert.Equal(
        [
            new TalkgroupInfo("Sheriff", "SO Disp", 1001, "DIGITAL", 2, false),
            new TalkgroupInfo("Sheriff", "Sheriff Tactical with a very lon", 1002, "DIGITAL", 0, true),
            new TalkgroupInfo("Talkgroups", "Fire Disp", 2001, "ANALOG", 3, false),
        ], tgs);
    }

    [Theory]
    [InlineData("Project 25 Phase I", "P25Standard")]
    [InlineData("Motorola Type II Smartzone", "Motorola")]
    [InlineData("EDACS Standard", "Edacs")]
    [InlineData("DMR Tier III", "MotoTrbo")]
    [InlineData("NXDN 48", "NXDN 48")]   // nothing like it on the card: left for the user
    public void RadioReference_system_types_map_to_the_cards_names(string rrType, string expected) =>
        Assert.Equal(expected, RadioReferenceLookup.CardType(rrType, ["P25Standard", "Edacs", "MotoTrbo"]));
}
