using System.Xml.Linq;

namespace Uniden.Protocol;

/// <summary>
/// List types accepted by GLT. Confirmed on SDS200 fw 1.23.01: FL, SYS,&lt;fl&gt;, DEPT,&lt;sys&gt;,
/// SITE,&lt;sys&gt;, TGID,&lt;dept&gt; and CFREQ,&lt;dept&gt; (all indexes are the Index attributes from the parent level).
/// </summary>
public enum GltListType
{
    FavoritesLists,      // FL
    Systems,             // SYS,<fl index>
    Departments,         // DEPT,<sys index>
    Sites,               // SITE,<sys index>
    ConventionalFreqs,   // CFREQ,<dept index>
    Talkgroups,          // TGID,<dept index>
    SearchFreqs,         // SFREQ
    AvoidedFreqs,        // AFREQ
    AvoidedTalkgroups,   // ATGID
    FtoChannels,         // FTO
    CustomSearchBanks,   // CS_BANK
    RecordingFolders,    // UREC_FOLDER
    RecordingFiles,      // UREC_FILE
    TrunkDiscovery,      // TRN_DISCOV
    ConventionalDiscovery, // CNV_DISCOV
}

/// <summary>Parsed GLT reply: the items plus the paging footer.</summary>
public sealed class GltReply
{
    private GltReply(string root, IReadOnlyList<ScannerElement> items, int? footerNumber, bool endOfTransfer)
    {
        Root = root;
        Items = items;
        FooterNumber = footerNumber;
        EndOfTransfer = endOfTransfer;
    }

    public string Root { get; }

    /// <summary>All child elements except the &lt;Footer&gt;.</summary>
    public IReadOnlyList<ScannerElement> Items { get; }

    /// <summary>Footer No attribute (page number, starting at 1).</summary>
    public int? FooterNumber { get; }

    /// <summary>Footer EOT="1": this is the last page. Missing footer is treated as complete.</summary>
    public bool EndOfTransfer { get; }

    public static GltReply Parse(string xml)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(xml).Root ?? throw new FormatException("Empty XML document.");
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException($"GLT XML is malformed: {ex.Message}", ex);
        }

        var footer = root.Element("Footer");
        var items = root.Elements().Where(e => e.Name.LocalName != "Footer").Select(ScannerElement.From).ToList();
        return new GltReply(
            root.Name.LocalName,
            items,
            UnidenValues.ParseInt((string?)footer?.Attribute("No")),
            footer is null || (string?)footer.Attribute("EOT") == "1");
    }

    private static readonly System.Text.RegularExpressions.Regex FooterRegex =
        new(@"<Footer\s+No=""(\d+)""\s+EOT=""(\d)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Reads just the paging footer without parsing the document. Returns (null, null) when there is no footer.
    /// Confirmed on SDS200 fw 1.23.01: one GLT request streams pages No=1..n by itself, EOT="1" on the last.
    /// </summary>
    public static (int? Number, bool? EndOfTransfer) PeekFooter(string xml)
    {
        var m = FooterRegex.Match(xml);
        return m.Success ? (int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), m.Groups[2].Value == "1") : (null, null);
    }

    /// <summary>Joins the pages of one list in order.</summary>
    public static GltReply Combine(IReadOnlyList<GltReply> pages)
    {
        if (pages.Count == 0) throw new ArgumentException("No pages.", nameof(pages));
        if (pages.Count == 1) return pages[0];
        return new GltReply(pages[0].Root, pages.SelectMany(p => p.Items).ToList(), pages[^1].FooterNumber, pages[^1].EndOfTransfer);
    }

    internal static string Code(GltListType type) => type switch
    {
        GltListType.FavoritesLists => "FL",
        GltListType.Systems => "SYS",
        GltListType.Departments => "DEPT",
        GltListType.Sites => "SITE",
        GltListType.ConventionalFreqs => "CFREQ",
        GltListType.Talkgroups => "TGID",
        GltListType.SearchFreqs => "SFREQ",
        GltListType.AvoidedFreqs => "AFREQ",
        GltListType.AvoidedTalkgroups => "ATGID",
        GltListType.FtoChannels => "FTO",
        GltListType.CustomSearchBanks => "CS_BANK",
        GltListType.RecordingFolders => "UREC_FOLDER",
        GltListType.RecordingFiles => "UREC_FILE",
        GltListType.TrunkDiscovery => "TRN_DISCOV",
        GltListType.ConventionalDiscovery => "CNV_DISCOV",
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };
}
