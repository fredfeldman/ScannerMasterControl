using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Uniden.Protocol;

namespace ScannerMaster.Core;

public enum EntryKind
{
    /// <summary>A conventional channel: one frequency.</summary>
    Conventional,
    /// <summary>A trunked talkgroup (needs the system's sites to be scanned).</summary>
    Talkgroup,
}

/// <summary>One channel in a frequency list.</summary>
public sealed class FrequencyEntry
{
    /// <summary>System (scanner) or group heading. Entries with the same System and Department are grouped.</summary>
    public string System { get; set; } = "";
    public string Department { get; set; } = "";
    public string Name { get; set; } = "";
    public EntryKind Kind { get; set; } = EntryKind.Conventional;

    /// <summary>Conventional only.</summary>
    public long? FrequencyHz { get; set; }

    /// <summary>Talkgroup only (decimal, e.g. "32021").</summary>
    public string? Tgid { get; set; }

    /// <summary>AUTO, AM, FM, NFM, WFM, FMB (conventional); ignored for talkgroups.</summary>
    public string Modulation { get; set; } = "AUTO";

    /// <summary>Service type, e.g. "Fire Dispatch".</summary>
    public string Service { get; set; } = "";
    public bool Avoid { get; set; }
    public string Notes { get; set; } = "";

    private string _tone = "";

    /// <summary>
    /// CTCSS tone, DCS code or P25 NAC ("CTCSS 156.7", "DCS 023", "NAC 293"); empty for none. Anything
    /// <see cref="SubAudio.Parse"/> understands is stored in that form; other text is kept as typed.
    /// </summary>
    public string Tone
    {
        get => _tone;
        set => _tone = NormalizeTone(value);
    }

    public static string NormalizeTone(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "" : SubAudio.Parse(text) is { } s ? s.ToString()
        : text.Trim().ToUpperInvariant() is "NONE" or "OFF" or "CSQ" or "0" ? "" : text.Trim();

    [JsonIgnore]
    public string FrequencyMHz
    {
        get => FrequencyHz is { } hz ? (hz / 1_000_000m).ToString("0.0000##", CultureInfo.InvariantCulture) : "";
        // Blank clears the frequency; anything else that isn't a frequency keeps the old one, and the grid shows the error.
        set => FrequencyHz = string.IsNullOrWhiteSpace(value)
            ? null
            : FrequencyList.ParseMHz(value) ?? throw new FormatException($"'{value.Trim()}' isn't a frequency. Type it in MHz, for example 154.4300.");
    }

    public FrequencyEntry Clone() => (FrequencyEntry)MemberwiseClone();
}

/// <summary>
/// A named list of channels, kept by the app and saved as JSON (*.smclist.json) or CSV.
/// Lists come from the user, from a CSV file, or from a scanner's favorites (read live or from its SD card).
/// </summary>
public sealed class FrequencyList
{
    public const string JsonExtension = ".smclist.json";
    public const string CsvHeader = "System,Department,Name,Type,Frequency MHz,TGID,Modulation,Service,Avoid,Notes,Tone";

    public string Name { get; set; } = "New list";
    public string Description { get; set; } = "";

    /// <summary>Where it came from, e.g. "SDS200 favorites list 'Allen PoliceFire'".</summary>
    public string Source { get; set; } = "";
    public DateTimeOffset Modified { get; set; } = DateTimeOffset.Now;
    public List<FrequencyEntry> Entries { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ------------------------------------------------------------------ JSON

    public void SaveJson(string path)
    {
        Modified = DateTimeOffset.Now;
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public static FrequencyList LoadJson(string path)
    {
        var list = JsonSerializer.Deserialize<FrequencyList>(File.ReadAllText(path), Json)
                   ?? throw new FormatException("The file does not contain a frequency list.");
        list.Entries ??= [];
        return list;
    }

    // ------------------------------------------------------------------ CSV

    public void SaveCsv(string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(true)); // BOM: Excel reads UTF-8
        WriteCsv(w);
    }

    public void WriteCsv(TextWriter w)
    {
        w.WriteLine(CsvHeader);
        foreach (var e in Entries)
        {
            w.WriteLine(string.Join(',',
                CsvExport.Field(e.System), CsvExport.Field(e.Department), CsvExport.Field(e.Name),
                e.Kind == EntryKind.Talkgroup ? "Talkgroup" : "Conventional",
                e.FrequencyMHz, CsvExport.Field(e.Tgid), CsvExport.Field(e.Modulation), CsvExport.Field(e.Service),
                e.Avoid ? "Yes" : "", CsvExport.Field(e.Notes), CsvExport.Field(e.Tone)));
        }
    }

    // ------------------------------------------------------------------ CHIRP

    /// <summary>The columns of CHIRP's generic CSV format.</summary>
    public const string ChirpHeader =
        "Location,Name,Frequency,Duplex,Offset,Tone,rToneFreq,cToneFreq,DtcsCode,DtcsPolarity,RxDtcsCode,CrossMode,Mode,TStep,Skip,Power,Comment,URCALL,RPT1CALL,RPT2CALL,DVCODE";

    /// <summary>Saves the conventional channels in CHIRP's CSV format; returns (written, skipped talkgroups).</summary>
    public (int Written, int Skipped) SaveChirpCsv(string path)
    {
        using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        return WriteChirpCsv(w);
    }

    /// <summary>
    /// Writes CHIRP's generic CSV, for programming other radios with CHIRP: simplex, receive tone as TSQL
    /// (CTCSS) or DTCS (DCS) so the radio only opens for that channel, avoided channels marked to skip.
    /// A P25 NAC has no CHIRP field, so it goes in the comment. Talkgroups are left out.
    /// </summary>
    public (int Written, int Skipped) WriteChirpCsv(TextWriter w)
    {
        w.WriteLine(ChirpHeader);
        var location = 0;
        foreach (var e in Entries.Where(e => e.Kind == EntryKind.Conventional && e.FrequencyHz is not null))
        {
            var hz = e.FrequencyHz!.Value;
            var sub = SubAudio.Parse(e.Tone);
            var (tone, ctcss, dcs) = sub switch
            {
                { Kind: SubAudioKind.Ctcss } s => ("TSQL", s.Hz.ToString("0.0", CultureInfo.InvariantCulture), "023"),
                { Kind: SubAudioKind.Dcs } s => ("DTCS", "88.5", s.Value.ToString("D3", CultureInfo.InvariantCulture)),
                _ => ("", "88.5", "023"),
            };
            var mode = e.Modulation switch { "AM" => "AM", "WFM" or "FMB" => "WFM", "FM" => "FM", _ => "NFM" };
            var step = new[] { 5_000, 6_250, 2_500, 12_500 }.FirstOrDefault(s => hz % s == 0) is var st and > 0 ? st : 5_000;
            var comment = string.Join("; ", new[] { e.Service, sub is { Kind: SubAudioKind.Nac } n ? n.ToString() : "", e.Notes }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            string[] cells =
            [
                location++.ToString(CultureInfo.InvariantCulture), e.Name,
                (hz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture), "", "0.000000",
                tone, ctcss, ctcss, dcs, "NN", dcs, "Tone->Tone", mode,
                (step / 1000.0).ToString("0.00", CultureInfo.InvariantCulture), e.Avoid ? "S" : "", "1.0W",
                comment.Length > 60 ? comment[..60] : comment, "", "", "", "",
            ];
            w.WriteLine(string.Join(',', cells.Select(CsvExport.Field)));
        }
        return (location, Entries.Count - location);
    }

    /// <summary>
    /// Reads CSV. Columns are matched by header name (case-insensitive, any order, extra columns ignored).
    /// The minimum is a frequency column: "Frequency"/"Frequency MHz"/"Freq". Header aliases cover common
    /// exports (RadioReference: "Alpha Tag", "Description", "Mode", "Tag", "Tone"; CHIRP: "Name", "Frequency", "Mode",
    /// and its tone columns "Tone" (the tone mode), "rToneFreq", "cToneFreq" and "DtcsCode").
    /// Unparseable rows are skipped and reported in <paramref name="warnings"/>.
    /// </summary>
    public static FrequencyList LoadCsv(string path, out List<string> warnings)
    {
        using var r = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var list = ReadCsv(r, out warnings);
        list.Name = Path.GetFileNameWithoutExtension(path);
        list.Source = $"CSV file {Path.GetFileName(path)}";
        return list;
    }

    public static FrequencyList ReadCsv(TextReader r, out List<string> warnings)
    {
        warnings = [];
        var rows = ParseCsv(r).ToList();
        if (rows.Count == 0) throw new FormatException("The file is empty.");

        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int Col(params string[] names)
        {
            foreach (var n in names)
            {
                var i = header.IndexOf(n);
                if (i >= 0) return i;
            }
            return -1;
        }

        var cFreq = Col("frequency mhz", "frequency", "freq", "output freq", "rx freq");
        var cTgid = Col("tgid", "dec", "talkgroup", "tg");
        if (cFreq < 0 && cTgid < 0)
            throw new FormatException("No Frequency (or TGID) column found. The first row must be a header such as: " + CsvHeader);
        var cName = Col("name", "alpha tag", "channel", "alpha");
        var cDesc = Col("description");
        var cSys = Col("system", "agency");
        var cDept = Col("department", "group", "category");
        var cType = Col("type");
        var cMod = Col("modulation", "mode");
        var cSvc = Col("service", "tag", "service type");
        var cAvoid = Col("avoid");
        var cNotes = Col("notes", "comment", "comments");
        // CHIRP's "Tone" column is the tone mode (Tone, TSQL, DTCS); elsewhere it holds the tone itself.
        var cChirpCtcss = Col("ctonefreq");
        var cChirpRtone = Col("rtonefreq");
        var cChirpDcs = Col("dtcscode");
        var chirp = cChirpCtcss >= 0 || cChirpDcs >= 0;
        var cTone = Col("tone", "ctcss/dcs", "ctcss", "pl tone", "squelch tone", "sub-audio", "subaudio", "nac");

        string Cell(List<string> row, int col) => col >= 0 && col < row.Count ? row[col].Trim() : "";

        var list = new FrequencyList();
        for (var i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.All(string.IsNullOrWhiteSpace)) continue;

            var e = new FrequencyEntry
            {
                System = Cell(row, cSys),
                Department = Cell(row, cDept),
                Name = Cell(row, cName) is { Length: > 0 } n ? n : Cell(row, cDesc),
                Modulation = NormalizeModulation(Cell(row, cMod)),
                Service = Cell(row, cSvc),
                Avoid = Cell(row, cAvoid).ToLowerInvariant() is "yes" or "y" or "true" or "1" or "on",
                Notes = cName >= 0 && cDesc >= 0 ? Cell(row, cDesc) : Cell(row, cNotes),
                Tone = chirp
                    ? Cell(row, cTone).ToUpperInvariant() switch
                    {
                        "TSQL" => "CTCSS " + Cell(row, cChirpCtcss),
                        "TONE" => "CTCSS " + Cell(row, cChirpRtone),
                        "DTCS" => "DCS " + Cell(row, cChirpDcs),
                        _ => "",
                    }
                    : Cell(row, cTone),
            };

            var type = Cell(row, cType).ToLowerInvariant();
            var tgid = Cell(row, cTgid);
            var freq = ParseMHz(Cell(row, cFreq));
            if (type.StartsWith("talk", StringComparison.Ordinal) || type == "tg" || (freq is null && tgid.Length > 0))
            {
                if (!long.TryParse(tgid, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                {
                    warnings.Add($"Row {i + 1}: talkgroup without a valid TGID, skipped.");
                    continue;
                }
                e.Kind = EntryKind.Talkgroup;
                e.Tgid = tgid;
            }
            else
            {
                if (freq is null)
                {
                    warnings.Add($"Row {i + 1}: no valid frequency ('{Cell(row, cFreq)}'), skipped.");
                    continue;
                }
                e.FrequencyHz = freq;
            }
            if (e.Name.Length == 0) e.Name = e.Kind == EntryKind.Talkgroup ? $"TG {e.Tgid}" : e.FrequencyMHz;
            list.Entries.Add(e);
        }
        return list;
    }

    /// <summary>"154.4300", "154.43 MHz", "154430000" (Hz) or "154430" (kHz) → Hz. Range 25 MHz to 1.3 GHz.</summary>
    public static long? ParseMHz(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = s.Trim().Replace("MHz", "", StringComparison.OrdinalIgnoreCase).Trim();
        // A decimal comma (154,43 as typed or saved in much of Europe), but not a thousands separator (154,430,000).
        if (!t.Contains('.') && t.Count(c => c == ',') == 1) t = t.Replace(',', '.');
        if (!decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) || v <= 0) return null;
        // Bare integers that are clearly Hz or kHz.
        var hz = v switch
        {
            >= 25_000_000m => v,
            >= 25_000m and < 1_300_000m when !t.Contains('.') => v * 1_000m,
            _ => v * 1_000_000m,
        };
        return hz is >= 25_000_000m and <= 1_300_000_000m ? (long)Math.Round(hz) : null;
    }

    public static string NormalizeModulation(string m) => m.Trim().ToUpperInvariant() switch
    {
        "" or "AUTO" => "AUTO",
        "FMN" or "NFM" or "FM NARROW" => "NFM",
        "FM" or "FMW" => "FM",
        "WFM" or "FM BROADCAST" => "WFM",
        "AM" => "AM",
        "FMB" => "FMB",
        "P25" or "DIGITAL" or "DMR" or "NXDN" => "AUTO", // digital conventional: scanner auto-detects
        var other => other,
    };

    /// <summary>Minimal RFC 4180 reader: quotes, doubled quotes, commas and newlines inside quotes.</summary>
    private static IEnumerable<List<string>> ParseCsv(TextReader r)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        int c;
        while ((c = r.Read()) != -1)
        {
            var ch = (char)c;
            if (quoted)
            {
                if (ch == '"')
                {
                    if (r.Peek() == '"') { field.Append('"'); r.Read(); }
                    else quoted = false;
                }
                else field.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '"' when field.Length == 0: quoted = true; break;
                case ',': row.Add(field.ToString()); field.Clear(); break;
                case '\r': break;
                case '\n':
                    row.Add(field.ToString()); field.Clear();
                    yield return row;
                    row = [];
                    break;
                default: field.Append(ch); break;
            }
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }
}
