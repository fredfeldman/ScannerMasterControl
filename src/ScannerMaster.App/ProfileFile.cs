using System.IO;
using System.Text;
using System.Text.Json;

namespace ScannerMaster.App;

/// <summary>
/// Export/import of the app's scanner profiles (*.smcprofiles.json): name, connection, audio and
/// recording options. IDs are not exported; imported profiles get new ones, and names that already
/// exist get a suffix.
/// </summary>
public static class ProfileFile
{
    public const string Extension = ".smcprofiles.json";
    private const string FormatName = "ScannerMasterControl.Profiles";

    private sealed class Document
    {
        // No default: a file without the marker must not pass as a profiles file.
        public string? Format { get; set; }
        public int Version { get; set; } = 1;
        public DateTimeOffset Exported { get; set; } = DateTimeOffset.Now;
        public List<ScannerSettings> Scanners { get; set; } = [];
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static void Save(string path, IEnumerable<ScannerSettings> scanners)
    {
        var doc = new Document
        {
            Format = FormatName,
            Scanners = scanners.Select(s => new ScannerSettings
            {
                Id = "", Name = s.Name, SerialPort = s.SerialPort, UseNetwork = s.UseNetwork, Host = s.Host,
                PushIntervalMs = s.PushIntervalMs, AudioSource = s.AudioSource, RecordCalls = s.RecordCalls, MonitorAudio = s.MonitorAudio,
                DecodeAprs = s.DecodeAprs, Simulator = s.Simulator, Family = s.Family, BaudRate = s.BaudRate, Server = s.Server,
            }).ToList(),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(doc, Json), new UTF8Encoding(false));
    }

    /// <summary>Reads profiles and prepares them to add: new IDs, names unique against <paramref name="existingNames"/>.</summary>
    public static List<ScannerSettings> Load(string path, IEnumerable<string> existingNames)
    {
        Document? doc;
        try
        {
            doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), Json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Not a Scanner Master Control profiles file: {ex.Message}", ex);
        }
        if (doc?.Format != FormatName || doc.Scanners is null) throw new FormatException("Not a Scanner Master Control profiles file.");

        var names = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<ScannerSettings>();
        foreach (var s in doc.Scanners)
        {
            s.Id = ScannerSettings.NewId();
            var baseName = string.IsNullOrWhiteSpace(s.Name) ? "Scanner" : s.Name.Trim();
            var name = baseName;
            for (var i = 2; names.Contains(name); i++) name = $"{baseName} ({i})";
            s.Name = name;
            if (s.PushIntervalMs is < 100 or > 5000) s.PushIntervalMs = 500;
            names.Add(name);
            result.Add(s);
        }
        return result;
    }
}
