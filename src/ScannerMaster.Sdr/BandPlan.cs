namespace ScannerMaster.Sdr;

/// <summary>A stretch of spectrum: its channel raster, usual modulation and what it's used for.</summary>
/// <param name="RasterHz">Channel spacing that frequencies snap to.</param>
/// <param name="OffsetHz">Raster origin (channels are OffsetHz + n × RasterHz).</param>
public sealed record BandSegment(string Name, long LowHz, long HighHz, long RasterHz, string Modulation, string Service, long OffsetHz = 0)
{
    public bool Contains(long hz) => hz >= LowHz && hz <= HighHz;
}

/// <summary>A sweep range offered in the UI.</summary>
public sealed record BandPreset(string Name, long StartHz, long StopHz)
{
    public override string ToString() => Name;
}

/// <summary>A frequency with a well-known name ("Marine 16", "GMRS 20").</summary>
public sealed record NamedChannel(long Hz, string Name);

/// <summary>
/// A band plan: segments (to snap found signals to real channels and guess the service), sweep presets for
/// the UI, and channels with well-known names. <see cref="UnitedStates"/> is built in (FCC allocations:
/// marine VHF, NOAA weather, FRS/GMRS, MURS, AAR railroad channels, the aviation band, and the usual
/// public-safety rasters). Others are JSON files (<see cref="Load"/>, <see cref="ToJson"/>), so other
/// regions can be added without a new build.
/// </summary>
public sealed partial class BandPlan
{
    public static BandPlan UnitedStates => Us.Value;

    public BandPlan(string name, IEnumerable<BandSegment> segments, IEnumerable<BandPreset> presets, IEnumerable<NamedChannel> channels)
    {
        Name = name;
        Segments = [.. segments];
        Presets = [.. presets];
        Channels = [.. channels.OrderBy(c => c.Hz)];
        _channelHz = [.. Channels.Select(c => c.Hz)];
    }

    public string Name { get; }
    public IReadOnlyList<BandSegment> Segments { get; }
    public IReadOnlyList<BandPreset> Presets { get; }
    public IReadOnlyList<NamedChannel> Channels { get; }
    private readonly long[] _channelHz;

    public override string ToString() => Name;

    private static readonly BandSegment[] UsSegments =
    [
        new("CB", 26_965_000, 27_405_000, 10_000, "AM", "CB", 26_965_000),
        new("VHF low", 30_000_000, 49_990_000, 5_000, "NFM", "VHF low band"),
        new("6 m SSB/CW", 50_000_000, 50_300_000, 1_000, "USB", "Amateur 6 m weak signal"),
        new("6 m amateur", 50_000_000, 54_000_000, 5_000, "FM", "Amateur 6 m"),
        new("FM broadcast", 87_900_000, 107_900_000, 200_000, "WFM", "FM broadcast", 87_900_000),
        new("Aircraft", 108_000_000, 136_991_667, 8_333, "AM", "Aviation", 108_000_000),
        new("Military air", 225_000_000, 399_975_000, 25_000, "AM", "Military aviation"),
        new("2 m amateur", 144_000_000, 148_000_000, 5_000, "FM", "Amateur 2 m"),
        new("Marine VHF", 156_000_000, 157_450_000, 25_000, "FM", "Marine", 156_000_000),
        new("NOAA weather", 162_400_000, 162_550_000, 25_000, "FM", "Weather", 162_400_000),
        new("Railroad", 159_810_000, 161_565_000, 15_000, "NFM", "Railroad", 160_110_000),
        new("VHF high", 136_000_000, 174_000_000, 2_500, "NFM", "VHF high band"),
        new("1.25 m amateur", 222_000_000, 225_000_000, 5_000, "FM", "Amateur 1.25 m"),
        new("70 cm amateur", 420_000_000, 450_000_000, 5_000, "FM", "Amateur 70 cm"),
        new("FRS/GMRS", 462_550_000, 467_725_000, 12_500, "NFM", "FRS/GMRS", 462_550_000),
        new("UHF", 450_000_000, 470_000_000, 6_250, "NFM", "UHF business/public safety"),
        new("UHF T-band", 470_000_000, 512_000_000, 6_250, "NFM", "UHF T-band"),
        new("700 MHz", 763_000_000, 805_000_000, 6_250, "NFM", "700 MHz public safety"),
        new("800 MHz", 806_000_000, 869_000_000, 6_250, "NFM", "800 MHz public safety/trunked"),
        new("900 MHz", 896_000_000, 941_000_000, 6_250, "NFM", "900 MHz business"),
        new("33 cm amateur", 902_000_000, 928_000_000, 12_500, "FM", "Amateur 33 cm"),
    ];

    private static readonly BandPreset[] UsPresets =
    [
        new("VHF high 136-174 MHz", 136_000_000, 174_000_000),
        new("UHF 400-512 MHz", 400_000_000, 512_000_000),
        new("UHF 450-470 MHz", 450_000_000, 470_000_000),
        new("700/800 MHz 763-869 MHz", 763_000_000, 869_000_000),
        new("Aircraft 118-137 MHz", 118_000_000, 137_000_000),
        new("Marine and weather 156-163 MHz", 156_000_000, 163_000_000),
        new("Railroad 159.8-161.6 MHz", 159_800_000, 161_600_000),
        new("FRS/GMRS 462-468 MHz", 462_000_000, 468_000_000),
        new("MURS 151-155 MHz", 151_000_000, 155_000_000),
        new("2 m amateur 144-148 MHz", 144_000_000, 148_000_000),
        new("VHF low 30-50 MHz", 30_000_000, 50_000_000),
        new("Military air 225-400 MHz", 225_000_000, 400_000_000),
        new("6 m amateur 50-54 MHz", 50_000_000, 54_000_000),
    ];

    // Declared after the arrays it uses, so they are set first.
    private static readonly Lazy<BandPlan> Us = new(() => new BandPlan("United States", UsSegments, UsPresets, BuildNamed()));

    /// <summary>The most specific segment (the narrowest one) that holds <paramref name="hz"/>.</summary>
    public BandSegment? SegmentFor(long hz) =>
        Segments.Where(s => s.Contains(hz)).OrderBy(s => s.HighHz - s.LowHz).FirstOrDefault();

    /// <summary>Nearest channel on the band's raster (the frequency itself outside the plan).</summary>
    public long Snap(long hz)
    {
        if (NamedChannel(hz, out var named) is not null) return named;
        if (SegmentFor(hz) is not { } seg) return (long)Math.Round(hz / 1000.0) * 1000;
        var steps = Math.Round((hz - seg.OffsetHz) / (double)seg.RasterHz);
        var snapped = seg.OffsetHz + (long)steps * seg.RasterHz;
        // The aviation 8.33 kHz raster is quoted to the nearest 5 kHz.
        if (seg.RasterHz == 8_333) snapped = (long)Math.Round(snapped / 5000.0) * 5000;
        return snapped;
    }

    /// <summary>A known channel's name ("Marine 16", "GMRS 20", "NOAA WX2", "MURS 3", "AAR 46"), or null.</summary>
    public string? ChannelName(long hz) => NamedChannel(hz, out _);

    /// <summary>The suggested name for a found signal: a named channel, else the band and frequency.</summary>
    public string SuggestName(long hz) =>
        ChannelName(hz) ?? $"{SegmentFor(hz)?.Name ?? "Signal"} {hz / 1e6:0.0000}";

    private static List<NamedChannel> BuildNamed()
    {
        var list = new List<NamedChannel>();
        // Marine VHF (US), ship/simplex side.
        (string Ch, double Mhz)[] marine =
        [
            ("6", 156.300), ("7A", 156.350), ("8", 156.400), ("9", 156.450), ("10", 156.500), ("11", 156.550), ("12", 156.600),
            ("13", 156.650), ("14", 156.700), ("15", 156.750), ("16", 156.800), ("17", 156.850), ("67", 156.375), ("68", 156.425),
            ("69", 156.475), ("71", 156.575), ("72", 156.625), ("73", 156.675), ("74", 156.725), ("77", 156.875), ("22A", 157.100),
            ("24", 161.800), ("25", 161.850), ("26", 161.900), ("27", 161.950), ("28", 162.000), ("84", 161.825), ("85", 161.875),
            ("86", 161.925), ("87", 161.975), ("88", 162.025),
        ];
        list.AddRange(marine.Select(m => new NamedChannel((long)Math.Round(m.Mhz * 1e6), $"Marine {m.Ch}")));
        // NOAA weather radio.
        double[] wx = [162.550, 162.400, 162.475, 162.425, 162.450, 162.500, 162.525];
        list.AddRange(wx.Select((f, i) => new NamedChannel((long)Math.Round(f * 1e6), $"NOAA WX{i + 1}")));
        // MURS.
        double[] murs = [151.820, 151.880, 151.940, 154.570, 154.600];
        list.AddRange(murs.Select((f, i) => new NamedChannel((long)Math.Round(f * 1e6), $"MURS {i + 1}")));
        // FRS/GMRS 1-22 and the GMRS repeater inputs.
        for (var i = 0; i < 7; i++) list.Add(new NamedChannel(462_562_500 + i * 25_000L, $"FRS/GMRS {i + 1}"));
        for (var i = 0; i < 7; i++) list.Add(new NamedChannel(467_562_500 + i * 25_000L, $"FRS {i + 8}"));
        for (var i = 0; i < 8; i++) list.Add(new NamedChannel(462_550_000 + i * 25_000L, $"FRS/GMRS {i + 15}"));
        for (var i = 0; i < 8; i++) list.Add(new NamedChannel(467_550_000 + i * 25_000L, $"GMRS {i + 15}R input"));
        // AAR railroad channels 07-97: 160.110 MHz + 15 kHz × n.
        for (var n = 7; n <= 97; n++) list.Add(new NamedChannel(160_110_000 + n * 15_000L, $"AAR {n:00}"));
        return list;
    }

    private string? NamedChannel(long hz, out long channelHz)
    {
        channelHz = 0;
        string? best = null;
        var bestError = long.MaxValue;
        var i = Array.BinarySearch(_channelHz, hz - 3_000);
        if (i < 0) i = ~i;
        for (; i < _channelHz.Length && _channelHz[i] <= hz + 3_000; i++)
        {
            var error = Math.Abs(_channelHz[i] - hz);
            if (error < bestError)
            {
                best = Channels[i].Name;
                bestError = error;
                channelHz = _channelHz[i];
            }
        }
        return best;
    }
}
