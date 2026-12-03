using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScannerMaster.Sdr;

public sealed partial class BandPlan
{
    // The file format: frequencies in MHz and spacing in kHz, so plans are easy to write by hand.
    private sealed class PlanFile
    {
        public string Name { get; set; } = "";
        public List<SegmentFile> Segments { get; set; } = [];
        public List<PresetFile> Presets { get; set; } = [];
        public List<ChannelFile> Channels { get; set; } = [];
    }

    private sealed class SegmentFile
    {
        public string Name { get; set; } = "";
        public double LowMHz { get; set; }
        public double HighMHz { get; set; }
        public double RasterKHz { get; set; }
        /// <summary>Where the raster starts (channels are OffsetMHz + n × RasterKHz); 0 for whole multiples.</summary>
        public double OffsetMHz { get; set; }
        public string Modulation { get; set; } = "NFM";
        public string Service { get; set; } = "";
    }

    private sealed class PresetFile
    {
        public string Name { get; set; } = "";
        public double StartMHz { get; set; }
        public double StopMHz { get; set; }
    }

    private sealed class ChannelFile
    {
        [JsonPropertyName("mhz")]
        public double MHz { get; set; }
        public string Name { get; set; } = "";
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static long Hz(double mhz) => (long)Math.Round(mhz * 1e6);
    private static double MHz(long hz) => Math.Round(hz / 1e6, 6);

    public string ToJson()
    {
        var file = new PlanFile
        {
            Name = Name,
            Segments = [.. Segments.Select(s => new SegmentFile
            {
                Name = s.Name, LowMHz = MHz(s.LowHz), HighMHz = MHz(s.HighHz), RasterKHz = s.RasterHz / 1000.0,
                OffsetMHz = MHz(s.OffsetHz), Modulation = s.Modulation, Service = s.Service,
            })],
            Presets = [.. Presets.Select(p => new PresetFile { Name = p.Name, StartMHz = MHz(p.StartHz), StopMHz = MHz(p.StopHz) })],
            Channels = [.. Channels.Select(c => new ChannelFile { MHz = MHz(c.Hz), Name = c.Name })],
        };
        return JsonSerializer.Serialize(file, Json);
    }

    /// <summary>Reads a plan written by <see cref="ToJson"/> (or by hand). Throws <see cref="FormatException"/> saying what's wrong.</summary>
    public static BandPlan FromJson(string json, string fallbackName = "Band plan")
    {
        PlanFile? file;
        try
        {
            file = JsonSerializer.Deserialize<PlanFile>(json, Json);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Not a band plan: {ex.Message}", ex);
        }
        if (file is null) throw new FormatException("The file is empty.");

        var segments = new List<BandSegment>();
        foreach (var s in file.Segments)
        {
            var where = string.IsNullOrWhiteSpace(s.Name) ? $"Segment {segments.Count + 1}" : $"Segment '{s.Name}'";
            if (s.LowMHz <= 0 || s.HighMHz <= s.LowMHz) throw new FormatException($"{where}: highMHz must be above lowMHz, and both above 0.");
            // 8.33 kHz aviation channels are written as 8.333 (or 8.33) and kept to the hertz as 8333.
            var raster = (long)Math.Round(s.RasterKHz * 1000);
            if (raster < 100) throw new FormatException($"{where}: rasterKHz must be at least 0.1.");
            segments.Add(new BandSegment(s.Name.Trim(), Hz(s.LowMHz), Hz(s.HighMHz), raster,
                string.IsNullOrWhiteSpace(s.Modulation) ? "AUTO" : s.Modulation.Trim().ToUpperInvariant(), s.Service.Trim(), Hz(s.OffsetMHz)));
        }
        var presets = new List<BandPreset>();
        foreach (var p in file.Presets)
        {
            if (p.StartMHz <= 0 || p.StopMHz <= p.StartMHz)
                throw new FormatException($"Preset '{p.Name}': stopMHz must be above startMHz, and both above 0.");
            var name = string.IsNullOrWhiteSpace(p.Name)
                ? $"{p.StartMHz.ToString("0.###", CultureInfo.InvariantCulture)}-{p.StopMHz.ToString("0.###", CultureInfo.InvariantCulture)} MHz"
                : p.Name.Trim();
            presets.Add(new BandPreset(name, Hz(p.StartMHz), Hz(p.StopMHz)));
        }
        var channels = new List<NamedChannel>();
        foreach (var c in file.Channels)
        {
            if (c.MHz <= 0 || string.IsNullOrWhiteSpace(c.Name)) throw new FormatException("Every channel needs an mhz above 0 and a name.");
            channels.Add(new NamedChannel(Hz(c.MHz), c.Name.Trim()));
        }
        return new BandPlan(string.IsNullOrWhiteSpace(file.Name) ? fallbackName : file.Name.Trim(), segments, presets, channels);
    }

    /// <summary>Reads a band plan file; the file name is the plan's name if it doesn't give one.</summary>
    public static BandPlan Load(string path)
    {
        try
        {
            return FromJson(File.ReadAllText(path), Path.GetFileNameWithoutExtension(path));
        }
        catch (FormatException ex)
        {
            throw new FormatException($"{Path.GetFileName(path)}: {ex.Message}", ex);
        }
    }
}
