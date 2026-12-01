using System.Xml.Linq;

namespace Uniden.Protocol;

/// <summary>
/// One XML element from a GSI/PSI/GLT reply, kept as raw attributes so unknown firmware
/// additions are never lost. Typed accessors cover the attributes seen so far.
/// </summary>
public sealed class ScannerElement
{
    private readonly Dictionary<string, string> _attributes;

    public ScannerElement(string tag, IEnumerable<KeyValuePair<string, string>> attributes, IReadOnlyList<ScannerElement>? children = null)
    {
        Tag = tag;
        _attributes = new Dictionary<string, string>(attributes, StringComparer.Ordinal);
        Children = children ?? [];
    }

    public string Tag { get; }

    public IReadOnlyDictionary<string, string> Attributes => _attributes;

    public IReadOnlyList<ScannerElement> Children { get; }

    public string? this[string attribute] => _attributes.GetValueOrDefault(attribute);

    public string? Name => this["Name"];

    /// <summary>Database index; null when absent or 0xFFFFFFFF ("none").</summary>
    public uint? Index => UnidenValues.ParseIndex(this["Index"]);

    public bool? Avoid => UnidenValues.ParseOnOff(this["Avoid"]);

    public bool? Hold => UnidenValues.ParseOnOff(this["Hold"]);

    /// <summary>Quick key number, or null for "None"/absent.</summary>
    public int? QuickKey => UnidenValues.ParseInt(this["Q_Key"]);

    /// <summary>Number tag, or null for "None"/absent.</summary>
    public int? NumberTag => UnidenValues.ParseInt(this["N_Tag"]);

    public static ScannerElement From(XElement e) => new(
        e.Name.LocalName,
        e.Attributes().Select(a => KeyValuePair.Create(a.Name.LocalName, a.Value)),
        e.Elements().Select(From).ToList());

    public override string ToString() =>
        $"<{Tag} {string.Join(' ', _attributes.Select(kv => $"{kv.Key}=\"{kv.Value}\""))}>";
}
