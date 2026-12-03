using System.Xml.Linq;

namespace Uniden.Protocol;

/// <summary>
/// Snapshot of the scanner display/reception state from a GSI reply or PSI push
/// (&lt;ScannerInfo&gt; root). Parsing is tolerant: unknown elements and attributes are kept in
/// <see cref="Elements"/>, and missing ones simply yield null.
/// </summary>
public sealed class ScannerInfo
{
    private readonly Dictionary<string, ScannerElement> _byTag;

    private ScannerInfo(string? mode, string? vScreen, IReadOnlyList<ScannerElement> elements, DateTimeOffset received)
    {
        Mode = mode;
        VScreen = vScreen;
        Elements = elements;
        Received = received;
        _byTag = new Dictionary<string, ScannerElement>(StringComparer.Ordinal);
        foreach (var e in elements) _byTag.TryAdd(e.Tag, e);
    }

    /// <summary>When the frame carrying this snapshot arrived.</summary>
    public DateTimeOffset Received { get; }

    /// <summary>e.g. "Trunk Scan", "Conventional Scan".</summary>
    public string? Mode { get; }

    /// <summary>Screen identifier, e.g. "trunk_scan".</summary>
    public string? VScreen { get; }

    public IReadOnlyList<ScannerElement> Elements { get; }

    public ScannerElement? Get(string tag) => _byTag.GetValueOrDefault(tag);

    public ScannerElement? MonitorList => Get("MonitorList");
    public ScannerElement? System => Get("System");
    public ScannerElement? Department => Get("Department");
    public ScannerElement? Tgid => Get("TGID");
    public ScannerElement? ConvFrequency => Get("ConvFrequency");
    public ScannerElement? UnitId => Get("UnitID");
    public ScannerElement? Site => Get("Site");
    public ScannerElement? SiteFrequency => Get("SiteFrequency");
    public ScannerElement? DualWatch => Get("DualWatch");
    public ScannerElement? Property => Get("Property");

    /// <summary>The frequency held in Quick Search Hold (QSH), and other search modes.</summary>
    public ScannerElement? SrchFrequency => Get("SrchFrequency");

    /// <summary>The current channel: a trunked TGID or a conventional frequency.</summary>
    public ScannerElement? Channel => Tgid ?? ConvFrequency;

    /// <summary>Channel name when one is selected (not while scanning between channels).</summary>
    public string? ChannelName => Channel?.Index is not null ? Channel.Name : null;

    /// <summary>Talkgroup ID without the "TGID:" prefix, or null ("TGID: ---").</summary>
    public string? TalkgroupId => UnidenValues.StripPrefix(Tgid?["TGID"], "TGID:");

    /// <summary>Talking unit ID without the "UID:" prefix, or null.</summary>
    public string? UnitIdValue => UnidenValues.StripPrefix(UnitId?["U_Id"], "UID:");

    /// <summary>Service type, e.g. "Law Dispatch".</summary>
    public string? ServiceType => Channel?["SvcType"];

    /// <summary>Frequency in Hz from the site (trunked) or conventional channel.</summary>
    public long? FrequencyHz =>
        UnidenValues.ParseFrequencyHz(SiteFrequency?["Freq"]) ?? UnidenValues.ParseFrequencyHz(ConvFrequency?["Freq"])
        ?? UnidenValues.ParseFrequencyHz(SrchFrequency?["Freq"]);

    public string? Modulation => Site?["Mod"] ?? ConvFrequency?["Mod"] ?? SrchFrequency?["Mod"];

    /// <summary>
    /// The CTCSS tone, DCS code or P25 NAC the scanner detected on the current frequency (the SAD attribute of
    /// the conventional, search or site frequency), or null when it reports none. The SAD value format is
    /// documented only as a separate sheet: [verify] against an SDS100/200.
    /// </summary>
    public SubAudio? DetectedSubAudio =>
        SubAudio.Parse(ConvFrequency?["SAD"]) ?? SubAudio.Parse(SrchFrequency?["SAD"]) ?? SubAudio.Parse(SiteFrequency?["SAD"])
        ?? SubAudio.Parse(Get("CcHitsChannel")?["SAD"]);

    /// <summary>Held on one frequency by Quick Search Hold (or another search hold).</summary>
    public bool IsSearchHold => Mode?.Contains("Search Hold", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Audio is open (Property Mute="Unmute"). Start and end of a transmission.</summary>
    public bool IsReceiving => string.Equals(Property?["Mute"], "Unmute", StringComparison.OrdinalIgnoreCase);

    public int? Volume => UnidenValues.ParseInt(Property?["VOL"]);
    public int? Squelch => UnidenValues.ParseInt(Property?["SQL"]);

    /// <summary>Signal bars 0-5.</summary>
    public int? SignalBars => UnidenValues.ParseInt(Property?["Sig"]);

    /// <summary>RSSI dBm, or null when the scanner reports -999.</summary>
    public int? Rssi => UnidenValues.ParseRssi(Property?["Rssi"]);

    /// <summary>e.g. "PT1" (voice), "Data" (idle on control channel).</summary>
    public string? P25Status => Property?["P25Status"];

    public bool? Recording => UnidenValues.ParseOnOff(Property?["Rec"]);

    public bool? KeyLock => UnidenValues.ParseOnOff(Property?["KeyLock"]);

    public bool? Attenuator => UnidenValues.ParseOnOff(Property?["Att"]);

    /// <summary>Any on-screen overlay text (e.g. "ID Scanning...").</summary>
    public IReadOnlyList<string> ViewText =>
        Get("ViewDescription")?.Children
            .Select(c => c["Text"])
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t!)
            .ToList() ?? [];

    /// <summary>Parses a &lt;ScannerInfo&gt; document. Throws <see cref="FormatException"/> on bad XML or a wrong root.</summary>
    public static ScannerInfo Parse(string xml, DateTimeOffset? received = null)
    {
        XElement root;
        try
        {
            root = XDocument.Parse(xml).Root ?? throw new FormatException("Empty XML document.");
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException($"ScannerInfo XML is malformed: {ex.Message}", ex);
        }
        if (root.Name.LocalName != "ScannerInfo")
            throw new FormatException($"Expected <ScannerInfo>, got <{root.Name.LocalName}>.");

        return new ScannerInfo(
            (string?)root.Attribute("Mode"),
            (string?)root.Attribute("V_Screen"),
            root.Elements().Select(ScannerElement.From).ToList(),
            received ?? DateTimeOffset.UtcNow);
    }

    public static bool TryParse(string xml, out ScannerInfo? info, DateTimeOffset? received = null)
    {
        try
        {
            info = Parse(xml, received);
            return true;
        }
        catch (FormatException)
        {
            info = null;
            return false;
        }
    }

    public override string ToString() =>
        $"{Mode}: {System?.Name} / {Department?.Name} / {ChannelName ?? "-"}" +
        (TalkgroupId is null ? "" : $" TG {TalkgroupId}") +
        (UnitIdValue is null ? "" : $" UID {UnitIdValue}") +
        (IsReceiving ? " [RX]" : "");
}
