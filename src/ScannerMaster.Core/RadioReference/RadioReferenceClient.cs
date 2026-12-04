using System.Globalization;
using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace ScannerMaster.Core.RadioReference;

/// <summary>
/// A RadioReference premium member's login and the application key RadioReference issued for this program.
/// Every call carries all three: the API checks the member's own subscription.
/// </summary>
public sealed record RadioReferenceLogin(string Username, string Password, string AppKey)
{
    public bool IsComplete => Username.Length > 0 && Password.Length > 0 && AppKey.Length > 0;

    // Never print the password or key.
    public override string ToString() => $"RadioReference login for {Username}";
}

/// <summary>A fault the RadioReference service returned ("AUTH", "Invalid zipcode", ...) or a failed request.</summary>
public sealed class RadioReferenceException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The SOAP fault code ("AUTH", ...), "HTTP" or "NET" for transport problems, "FORMAT" for a reply we can't read.</summary>
    public string Code { get; } = code;

    public bool IsLoginProblem => Code.Equals("AUTH", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The RadioReference Database Web Service (SOAP2, rpc/encoded, version 18): just the calls this program uses.
/// Requests are built by hand and replies read with LINQ to XML, so no SOAP library is needed.
/// See https://api.radioreference.com/soap2/?wsdl&amp;v=latest and
/// https://wiki.radioreference.com/index.php/RadioReference.com_Web_Service3.1.
/// </summary>
public sealed class RadioReferenceClient : IDisposable
{
    public static readonly Uri DefaultEndpoint = new("https://api.radioreference.com/soap2/index.php");

    /// <summary>
    /// For testing the program against a local stand-in service: SMC_RR_ENDPOINT names it. Only a loopback address
    /// (localhost, 127.0.0.1) is accepted, so the login can never be sent anywhere else this way.
    /// </summary>
    private static Uri? TestEndpoint =>
        Environment.GetEnvironmentVariable("SMC_RR_ENDPOINT") is { Length: > 0 } e && Uri.TryCreate(e, UriKind.Absolute, out var u) && u.IsLoopback ? u : null;

    /// <summary>The API version the replies are read as (version 18 added tdma_cc to sites).</summary>
    public const string ApiVersion = "18";

    private const string Tns = "http://api.radioreference.com/soap2";
    private readonly HttpClient _http;
    private readonly Uri _endpoint;

    public RadioReferenceLogin Login { get; }

    /// <summary>How many requests were sent (tests use it to check the cache).</summary>
    public int Requests { get; private set; }

    public RadioReferenceClient(RadioReferenceLogin login, HttpMessageHandler? handler = null, Uri? endpoint = null)
    {
        Login = login;
        _endpoint = endpoint ?? TestEndpoint ?? DefaultEndpoint;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ScannerMasterControl/{typeof(RadioReferenceClient).Assembly.GetName().Version?.ToString(3) ?? "1"}");
    }

    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------------ calls

    /// <summary>The member's subscription: user name and when it runs out ("2027-05-01", "Never - Admin").</summary>
    public async Task<RrUser> GetUserAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("getUserData", [], ct).ConfigureAwait(false);
        return new RrUser(Str(r, "username"), Str(r, "subExpireDate"));
    }

    /// <summary>County, state, city and location of a United States ZIP code.</summary>
    public async Task<RrZip> GetZipAsync(int zip, CancellationToken ct = default)
    {
        var r = await CallAsync("getZipcodeInfo", [Arg("zipcode", zip)], ct).ConfigureAwait(false);
        return new RrZip(zip, Int(r, "ctid"), Int(r, "stid"), Str(r, "city"), Dbl(r, "lat"), Dbl(r, "lon"));
    }

    /// <summary>A county's name, its frequency categories and subcategories, and the trunked systems in it.</summary>
    public async Task<RrCounty> GetCountyAsync(int ctid, CancellationToken ct = default)
    {
        var r = await CallAsync("getCountyInfo", [Arg("ctid", ctid)], ct).ConfigureAwait(false);
        return new RrCounty(Int(r, "ctid") is var id && id > 0 ? id : ctid, Str(r, "countyName"), Int(r, "stid"),
            Subcategories(r), Systems(r));
    }

    /// <summary>A state's name and the trunked systems listed for the whole state.</summary>
    public async Task<RrState> GetStateAsync(int stid, CancellationToken ct = default)
    {
        var r = await CallAsync("getStateInfo", [Arg("stid", stid)], ct).ConfigureAwait(false);
        return new RrState(Int(r, "stid") is var id && id > 0 ? id : stid, Str(r, "stateName"), Systems(r));
    }

    /// <summary>Conventional frequencies in a county that match <paramref name="hz"/>.</summary>
    public Task<IReadOnlyList<RrFrequency>> SearchCountyAsync(int ctid, long hz, CancellationToken ct = default) =>
        SearchAsync("searchCountyFreq", "ctid", ctid, hz, ct);

    /// <summary>Conventional frequencies anywhere in a state that match <paramref name="hz"/>.</summary>
    public Task<IReadOnlyList<RrFrequency>> SearchStateAsync(int stid, long hz, CancellationToken ct = default) =>
        SearchAsync("searchStateFreq", "stid", stid, hz, ct);

    private async Task<IReadOnlyList<RrFrequency>> SearchAsync(string method, string idName, int id, long hz, CancellationToken ct)
    {
        var r = await CallAsync(method, [Arg(idName, id), Arg("freq", hz / 1_000_000m), Arg("tone", "")], ct).ConfigureAwait(false);
        return [.. Items(r).Select(x => new RrFrequency(
            Hz(x, "out"), Hz(x, "in"), Str(x, "callsign"), Str(x, "descr"), Str(x, "alpha"), Str(x, "tone"), Str(x, "mode"), Str(x, "class"),
            Tags(x), Int(x, "scid"), Int(x, "aid"), Int(x, "ctid"), Int(x, "enc")))];
    }

    /// <summary>A trunked system's type, name and system ids.</summary>
    public async Task<RrSystem> GetSystemAsync(int sid, CancellationToken ct = default)
    {
        var r = await CallAsync("getTrsDetails", [Arg("sid", sid)], ct).ConfigureAwait(false);
        var ids = El(r, "sysid") is { } s ? Items(s).Select(x => Str(x, "sysid")).Where(x => x.Length > 0).ToList() : [];
        return new RrSystem(sid, Str(r, "sName"), Int(r, "sType"), Int(r, "sFlavor"), Int(r, "sVoice"), Str(r, "sCity"), ids);
    }

    /// <summary>A trunked system's sites with their frequencies.</summary>
    public async Task<IReadOnlyList<RrSite>> GetSitesAsync(int sid, CancellationToken ct = default)
    {
        var r = await CallAsync("getTrsSites", [Arg("sid", sid)], ct).ConfigureAwait(false);
        return [.. Items(r).Select(x => new RrSite(
            Int(x, "siteId"), Int(x, "sid") is var s && s > 0 ? s : sid, Int(x, "siteNumber"), Str(x, "siteDescr"), Str(x, "siteCt"),
            Str(x, "nac"), Int(x, "rfss"), Dbl(x, "lat"), Dbl(x, "lon"),
            El(x, "siteFreqs") is { } f
                ? [.. Items(f).Select(y => new RrSiteFreq(Int(y, "lcn"), Hz(y, "freq"), Str(y, "use"))).Where(y => y.Hz > 0)]
                : []))];
    }

    /// <summary>A trunked system's talkgroup categories (id → name).</summary>
    public async Task<IReadOnlyDictionary<int, string>> GetTalkgroupCategoriesAsync(int sid, CancellationToken ct = default)
    {
        var r = await CallAsync("getTrsTalkgroupCats", [Arg("sid", sid)], ct).ConfigureAwait(false);
        var cats = new Dictionary<int, string>();
        foreach (var x in Items(r)) cats[Int(x, "tgCid")] = Str(x, "tgCname");
        return cats;
    }

    /// <summary>Every talkgroup of a trunked system.</summary>
    public async Task<IReadOnlyList<RrTalkgroup>> GetTalkgroupsAsync(int sid, CancellationToken ct = default)
    {
        var r = await CallAsync("getTrsTalkgroups", [Arg("sid", sid), Arg("tgCid", 0), Arg("tgTag", 0), Arg("tgDec", 0)], ct).ConfigureAwait(false);
        return [.. Items(r).Select(x => new RrTalkgroup(
            Int(x, "tgDec"), Str(x, "tgAlpha"), Str(x, "tgDescr"), Str(x, "tgMode"), Int(x, "enc"), Int(x, "tgCid"), Tags(x)))];
    }

    /// <summary>The trunked system type names ("Project 25 Phase I", "Motorola Type II Smartnet", ...) by type id.</summary>
    public async Task<IReadOnlyDictionary<int, string>> GetSystemTypesAsync(CancellationToken ct = default)
    {
        var r = await CallAsync("getTrsType", [Arg("id", 0)], ct).ConfigureAwait(false);
        var types = new Dictionary<int, string>();
        foreach (var x in Items(r)) types[Int(x, "sType")] = Str(x, "sTypeDescr");
        return types;
    }

    // ------------------------------------------------------------------ SOAP

    private readonly record struct SoapArg(string Name, string XsdType, string Value);

    private static SoapArg Arg(string name, int value) => new(name, "xsd:int", value.ToString(CultureInfo.InvariantCulture));
    private static SoapArg Arg(string name, decimal value) => new(name, "xsd:decimal", value.ToString("0.######", CultureInfo.InvariantCulture));
    private static SoapArg Arg(string name, string value) => new(name, "xsd:string", value);

    /// <summary>The rpc/encoded request envelope for <paramref name="method"/>, with the login as authInfo.</summary>
    private string Envelope(string method, IEnumerable<SoapArg> args)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.Append("<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" ");
        sb.Append("xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:tns=\"").Append(Tns).Append("\" ");
        sb.Append("soap:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><soap:Body>");
        sb.Append("<tns:").Append(method).Append('>');
        foreach (var a in args) Value(sb, a);
        sb.Append("<authInfo xsi:type=\"tns:authInfo\">");
        Value(sb, Arg("username", Login.Username));
        Value(sb, Arg("password", Login.Password));
        Value(sb, Arg("appKey", Login.AppKey));
        Value(sb, Arg("version", ApiVersion));
        Value(sb, Arg("style", "rpc"));
        sb.Append("</authInfo></tns:").Append(method).Append("></soap:Body></soap:Envelope>");
        return sb.ToString();

        static void Value(StringBuilder sb, SoapArg a) =>
            sb.Append('<').Append(a.Name).Append(" xsi:type=\"").Append(a.XsdType).Append("\">")
              .Append(SecurityElement.Escape(a.Value)).Append("</").Append(a.Name).Append('>');
    }

    /// <summary>Sends one call and returns its "return" element; a SOAP fault becomes a <see cref="RadioReferenceException"/>.</summary>
    private async Task<XElement> CallAsync(string method, IEnumerable<SoapArg> args, CancellationToken ct)
    {
        if (!Login.IsComplete)
            throw new RadioReferenceException("AUTH", "Enter your RadioReference username, password and the program's API key first.");
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(Envelope(method, args), Encoding.UTF8, "text/xml"),
        };
        request.Headers.Add("SOAPAction", $"\"{Tns}#{method}\"");
        Requests++;
        XDocument doc;
        HttpStatusCodeHolder status;
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            status = new HttpStatusCodeHolder((int)response.StatusCode, response.ReasonPhrase ?? "");
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            try
            {
                using var ms = new MemoryStream(bytes);
                doc = XDocument.Load(ms);
            }
            catch (System.Xml.XmlException ex)
            {
                throw new RadioReferenceException(status.Code is >= 200 and < 300 ? "FORMAT" : "HTTP",
                    status.Code is >= 200 and < 300 ? $"RadioReference sent a reply that isn't SOAP ({ex.Message})." : $"RadioReference answered {status.Code} {status.Reason}.", ex);
            }
        }
        catch (HttpRequestException ex)
        {
            throw new RadioReferenceException("NET", $"Can't reach RadioReference: {ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RadioReferenceException("NET", "RadioReference didn't answer in 30 seconds.", ex);
        }
        return ReadReply(doc, status);
    }

    private readonly record struct HttpStatusCodeHolder(int Code, string Reason);

    private static XElement ReadReply(XDocument doc, HttpStatusCodeHolder status)
    {
        var body = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Body")
            ?? throw new RadioReferenceException("FORMAT", "RadioReference sent a reply without a SOAP body.");
        var first = body.Elements().FirstOrDefault()
            ?? throw new RadioReferenceException("FORMAT", "RadioReference sent an empty reply.");
        if (first.Name.LocalName == "Fault")
        {
            var code = Str(first, "faultcode");
            var text = Str(first, "faultstring");
            if (code.Contains(':')) code = code[(code.IndexOf(':') + 1)..];
            throw new RadioReferenceException(code.Length > 0 ? code : "FAULT", text.Length > 0 ? $"RadioReference: {text}" : "RadioReference refused the request.");
        }
        if (status.Code is < 200 or >= 300)
            throw new RadioReferenceException("HTTP", $"RadioReference answered {status.Code} {status.Reason}.");
        return first.Elements().FirstOrDefault() ?? new XElement("return");
    }

    // ------------------------------------------------------------------ reading replies (names match by local name; arrays are any child elements)

    private static XElement? El(XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name);

    private static bool IsNil(XElement x) => x.Attributes().Any(a => a.Name.LocalName == "nil" && a.Value is "true" or "1");

    private static string Str(XElement e, string name) => El(e, name) is { } x && !IsNil(x) ? x.Value.Trim() : "";

    private static int Int(XElement e, string name) =>
        int.TryParse(Str(e, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static double Dbl(XElement e, string name) =>
        double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>A frequency in MHz ("851.0125") as Hz, or 0.</summary>
    private static long Hz(XElement e, string name) =>
        decimal.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var mhz) && mhz > 0 ? (long)Math.Round(mhz * 1_000_000m) : 0;

    private static IEnumerable<XElement> Items(XElement array) => array.Elements().Where(x => !IsNil(x));

    private static IReadOnlyList<RrTag> Tags(XElement e) =>
        El(e, "tags") is { } t ? [.. Items(t).Select(x => new RrTag(Int(x, "tagId"), Str(x, "tagDescr"))).Where(x => x.Id > 0)] : [];

    private static IReadOnlyList<RrSystemRef> Systems(XElement r) =>
        El(r, "trsList") is { } l
            ? [.. Items(l).Select(x => new RrSystemRef(Int(x, "sid"), Str(x, "sName"), Int(x, "sType"), Str(x, "sCity"))).Where(x => x.Sid > 0)]
            : [];

    private static IReadOnlyDictionary<int, string> Subcategories(XElement r)
    {
        var names = new Dictionary<int, string>();
        if (El(r, "cats") is not { } cats) return names;
        foreach (var cat in Items(cats))
        {
            var cName = Str(cat, "cName");
            if (El(cat, "subcats") is not { } subs) continue;
            foreach (var s in Items(subs))
            {
                var scName = Str(s, "scName");
                names[Int(s, "scid")] = cName.Length == 0 ? scName : scName.Length == 0 ? cName : $"{cName} / {scName}";
            }
        }
        return names;
    }
}
