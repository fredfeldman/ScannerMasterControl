using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScannerMaster.Core;

public enum IdKind
{
    Talkgroup,
    Unit,
}

/// <summary>
/// One talkgroup or unit ID the user named or wants to hear about. <see cref="Id"/> is one ID ("1234", "1:234") or a
/// range of numbers written with two dots ("1000..1099").
/// </summary>
public sealed class IdEntry : INotifyPropertyChanged
{
    private IdKind _kind = IdKind.Unit;
    private string _id = "", _name = "", _system = "", _notes = "";
    private bool _alert;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    public IdKind Kind { get => _kind; set => Set(ref _kind, value); }
    public string Id { get => _id; set => Set(ref _id, (value ?? "").Trim()); }
    public string Name { get => _name; set => Set(ref _name, (value ?? "").Trim()); }

    /// <summary>The system it belongs to (as the scanner names it); empty for any system.</summary>
    public string System { get => _system; set => Set(ref _system, (value ?? "").Trim()); }

    /// <summary>Show a notification when it is heard.</summary>
    public bool Alert { get => _alert; set => Set(ref _alert, value); }

    public string Notes { get => _notes; set => Set(ref _notes, value ?? ""); }

    /// <summary>The range's ends when <see cref="Id"/> is a range, otherwise null.</summary>
    internal (long From, long To)? Range
    {
        get
        {
            var dots = Id.IndexOf("..", StringComparison.Ordinal);
            if (dots <= 0) return null;
            return long.TryParse(Id[..dots].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var a) &&
                   long.TryParse(Id[(dots + 2)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var b) && a <= b
                ? (a, b)
                : null;
        }
    }

    [JsonIgnore] public bool IsRange => Range is not null;

    /// <summary>Whether this entry covers <paramref name="id"/> heard on <paramref name="system"/>.</summary>
    public bool Matches(IdKind kind, string id, string? system)
    {
        if (kind != Kind || string.IsNullOrWhiteSpace(Id)) return false;
        if (System.Length > 0 && !string.Equals(System.Trim(), system?.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        var heard = id.Trim();
        if (Range is { } r)
            return long.TryParse(heard, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= r.From && n <= r.To;
        return string.Equals(Id.Trim(), heard, StringComparison.OrdinalIgnoreCase) || SameNumber(Id.Trim(), heard);
    }

    /// <summary>"0123" and "123" are the same unit.</summary>
    private static bool SameNumber(string a, string b) =>
        long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var x) &&
        long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && x == y;

    /// <summary>How closely it matches: a single ID beats a range, and a named system beats any system.</summary>
    internal int Specificity => (IsRange ? 0 : 2) + (System.Length > 0 ? 1 : 0);

    public IdEntry Clone() => new() { Kind = Kind, Id = Id, Name = Name, System = System, Alert = Alert, Notes = Notes };

    /// <summary>Identifies the entry for "already alerted": kind, ID and system.</summary>
    [JsonIgnore] public string Key => $"{Kind}|{Id.ToUpperInvariant()}|{System.ToUpperInvariant()}";
}

/// <summary>
/// Names for talkgroup and unit IDs, and which of them raise an alert when heard. Kept in ids.json in the data folder.
/// Lookups are thread-safe; the entries are replaced as a whole (<see cref="Replace"/>).
/// </summary>
public sealed class IdBook
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private volatile IReadOnlyList<IdEntry> _entries = [];

    /// <summary>The book the app uses (ids.json); loaded on first use.</summary>
    public static IdBook Default => _default.Value;

    private static readonly Lazy<IdBook> _default = new(() =>
    {
        var book = new IdBook();
        try
        {
            book.Load(AppPaths.IdBookFile);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Talkgroup and unit names couldn't be read ({ex.Message}).");
        }
        return book;
    });

    /// <summary>A copy of the entries.</summary>
    public IReadOnlyList<IdEntry> Entries => _entries;

    /// <summary>Raised after <see cref="Replace"/> or <see cref="Load"/>, on the caller's thread.</summary>
    public event Action? Changed;

    public void Replace(IEnumerable<IdEntry> entries)
    {
        _entries = entries.Where(e => !string.IsNullOrWhiteSpace(e.Id)).Select(e => e.Clone()).ToList();
        Changed?.Invoke();
    }

    /// <summary>The best entry for <paramref name="id"/>, or null.</summary>
    public IdEntry? Find(IdKind kind, string? id, string? system) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : _entries.Where(e => e.Matches(kind, id, system)).OrderByDescending(e => e.Specificity).FirstOrDefault();

    /// <summary>The most specific name for <paramref name="id"/>, or null when it has none.</summary>
    public string? NameOf(IdKind kind, string? id, string? system) =>
        string.IsNullOrWhiteSpace(id)
            ? null
            : _entries.Where(e => e.Name.Length > 0 && e.Matches(kind, id, system)).OrderByDescending(e => e.Specificity).FirstOrDefault()?.Name;

    /// <summary>"1234 Engine 5", or just the ID when it has no name.</summary>
    public string Label(IdKind kind, string? id, string? system) =>
        string.IsNullOrWhiteSpace(id) ? "" : NameOf(kind, id, system) is { } name ? $"{id} {name}" : id;

    /// <summary>The entries set to alert that cover this call's talkgroup or unit.</summary>
    public IReadOnlyList<IdEntry> AlertsFor(string? talkgroup, string? unit, string? system)
    {
        var hits = new List<IdEntry>();
        foreach (var e in _entries)
        {
            if (!e.Alert) continue;
            var id = e.Kind == IdKind.Talkgroup ? talkgroup : unit;
            if (!string.IsNullOrWhiteSpace(id) && e.Matches(e.Kind, id, system)) hits.Add(e);
        }
        return hits;
    }

    // ------------------------------------------------------------------ files

    private sealed class FileData
    {
        public int Version { get; set; } = 1;
        public List<IdEntry> Entries { get; set; } = [];
    }

    public void Load(string path)
    {
        if (!File.Exists(path))
        {
            Replace([]);
            return;
        }
        var data = JsonSerializer.Deserialize<FileData>(File.ReadAllText(path), Json) ?? throw new JsonException("the file holds null");
        Replace(data.Entries);
    }

    public void Save(string path) =>
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(new FileData { Entries = [.. _entries] }, Json));

    public const string CsvHeader = "Type,ID,Name,System,Alert,Notes";

    public static void WriteCsv(TextWriter w, IEnumerable<IdEntry> entries)
    {
        w.WriteLine(CsvHeader);
        foreach (var e in entries)
            w.WriteLine(string.Join(',', e.Kind, CsvExport.Field(e.Id), CsvExport.Field(e.Name), CsvExport.Field(e.System),
                e.Alert ? "Yes" : "", CsvExport.Field(e.Notes)));
    }

    /// <summary>
    /// Reads CSV with a header row. Columns are found by name: ID ("Unit ID", "Radio ID", "TGID", "DEC", "Talkgroup"),
    /// Name ("Alpha Tag", "Description", "Alias"), Type, System, Alert and Notes. Without a Type column, a file whose
    /// ID column is named like a talkgroup (TGID, DEC, Talkgroup) holds talkgroups, otherwise units.
    /// </summary>
    public static List<IdEntry> ReadCsv(TextReader r, out List<string> warnings)
    {
        var warned = new List<string>();
        warnings = warned;
        var rows = FrequencyList.ParseCsv(r).ToList();
        if (rows.Count == 0) throw new FormatException("The file is empty.");
        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(params string[] names)
        {
            foreach (var n in names)
                if (header.IndexOf(n) is >= 0 and var i) return i;
            return -1;
        }
        var cTgId = Col("tgid", "dec", "talkgroup", "talkgroup id", "tg");
        var cUnitId = Col("id", "unit id", "unit", "uid", "radio id", "rid");
        var cId = cUnitId >= 0 ? cUnitId : cTgId;
        if (cId < 0) throw new FormatException("No ID column found. The first row must be a header such as: " + CsvHeader);
        var cType = Col("type", "kind");
        var cName = Col("name", "alpha tag", "alias", "description", "label");
        var cSys = Col("system");
        var cAlert = Col("alert", "watch");
        var cNotes = Col("notes", "comment", "comments");
        if (cNotes == cName) cNotes = -1;
        var defaultKind = cUnitId < 0 ? IdKind.Talkgroup : IdKind.Unit;

        string Cell(List<string> row, int col) => col >= 0 && col < row.Count ? row[col].Trim().TrimStart('\'') : "";

        var list = new List<IdEntry>();
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            var id = Cell(row, cId);
            if (id.Length == 0)
            {
                warnings.Add($"Row {i + 1}: no ID; skipped.");
                continue;
            }
            var kind = Cell(row, cType).ToLowerInvariant() switch
            {
                "talkgroup" or "tg" or "tgid" or "group" => IdKind.Talkgroup,
                "unit" or "uid" or "radio" or "unit id" => IdKind.Unit,
                "" => defaultKind,
                var other => Warn(other),
            };
            IdKind Warn(string other)
            {
                warned.Add($"Row {i + 1}: type \"{other}\" isn't Talkgroup or Unit; taken as {defaultKind}.");
                return defaultKind;
            }
            list.Add(new IdEntry
            {
                Kind = kind,
                Id = id,
                Name = Cell(row, cName),
                System = Cell(row, cSys),
                Alert = Cell(row, cAlert).ToLowerInvariant() is "yes" or "y" or "true" or "1" or "on" or "x",
                Notes = Cell(row, cNotes),
            });
        }
        return list;
    }

    public static List<IdEntry> LoadCsv(string path, out List<string> warnings)
    {
        using var r = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return ReadCsv(r, out warnings);
    }
}
