namespace ScannerMaster.Sdr;

/// <summary>
/// The built-in plans for other regions. They cover the bands a scanner listener meets most (broadcast, air, marine,
/// licence-free radios, amateur, land mobile) with each region's channel raster; local allocations vary, so a JSON
/// plan (see <see cref="Load"/>) can still be made from one of these and adjusted.
/// </summary>
public sealed partial class BandPlan
{
    public static BandPlan Canada => Ca.Value;
    public static BandPlan UnitedKingdom => Uk.Value;
    public static BandPlan Europe => Eu.Value;
    public static BandPlan Australia => Au.Value;

    /// <summary>Every built-in plan, the United States first.</summary>
    public static IReadOnlyList<BandPlan> BuiltIn => [UnitedStates, Canada, UnitedKingdom, Europe, Australia];

    // ------------------------------------------------------------------ Canada

    private static readonly BandSegment[] CanadaSegments =
    [
        new("CB", 26_965_000, 27_405_000, 10_000, "AM", "CB", 26_965_000),
        new("VHF low", 30_000_000, 49_990_000, 5_000, "NFM", "VHF low band"),
        new("6 m SSB/CW", 50_000_000, 50_300_000, 1_000, "USB", "Amateur 6 m weak signal"),
        new("6 m amateur", 50_000_000, 54_000_000, 5_000, "FM", "Amateur 6 m"),
        new("FM broadcast", 87_900_000, 107_900_000, 200_000, "WFM", "FM broadcast", 87_900_000),
        new("Aircraft", 108_000_000, 136_991_667, 8_333, "AM", "Aviation", 108_000_000),
        new("Military air", 225_000_000, 399_975_000, 25_000, "AM", "Military aviation"),
        new("2 m amateur", 144_000_000, 148_000_000, 5_000, "FM", "Amateur 2 m"),
        new("Marine VHF", 156_000_000, 162_025_000, 25_000, "FM", "Marine", 156_000_000),
        new("Weather radio", 162_400_000, 162_550_000, 25_000, "FM", "Weather (Weatheradio Canada)", 162_400_000),
        new("Railroad", 159_810_000, 161_565_000, 15_000, "NFM", "Railroad", 160_110_000),
        new("VHF high", 136_000_000, 174_000_000, 2_500, "NFM", "VHF high band"),
        new("1.25 m amateur", 222_000_000, 225_000_000, 5_000, "FM", "Amateur 1.25 m"),
        new("UHF 406-430", 406_100_000, 430_000_000, 6_250, "NFM", "UHF government/public safety"),
        new("70 cm amateur", 430_000_000, 450_000_000, 5_000, "FM", "Amateur 70 cm"),
        new("FRS/GMRS", 462_550_000, 467_725_000, 12_500, "NFM", "FRS/GMRS", 462_550_000),
        new("UHF", 450_000_000, 470_000_000, 6_250, "NFM", "UHF business/public safety"),
        new("700 MHz", 763_000_000, 805_000_000, 6_250, "NFM", "700 MHz public safety"),
        new("800 MHz", 806_000_000, 869_000_000, 6_250, "NFM", "800 MHz public safety/trunked"),
        new("900 MHz", 896_000_000, 941_000_000, 6_250, "NFM", "900 MHz business"),
        new("33 cm amateur", 902_000_000, 928_000_000, 12_500, "FM", "Amateur 33 cm"),
    ];

    private static readonly BandPreset[] CanadaPresets =
    [
        new("VHF high 136-174 MHz", 136_000_000, 174_000_000),
        new("UHF 406-470 MHz", 406_000_000, 470_000_000),
        new("700/800 MHz 763-869 MHz", 763_000_000, 869_000_000),
        new("Aircraft 118-137 MHz", 118_000_000, 137_000_000),
        new("Marine and weather 156-163 MHz", 156_000_000, 163_000_000),
        new("Railroad 159.8-161.6 MHz", 159_800_000, 161_600_000),
        new("FRS/GMRS 462-468 MHz", 462_000_000, 468_000_000),
        new("2 m amateur 144-148 MHz", 144_000_000, 148_000_000),
        new("VHF low 30-50 MHz", 30_000_000, 50_000_000),
        new("Military air 225-400 MHz", 225_000_000, 400_000_000),
        new("6 m amateur 50-54 MHz", 50_000_000, 54_000_000),
    ];

    private static List<NamedChannel> CanadaNamed()
    {
        var list = MarineInternational();
        double[] wx = [162.550, 162.400, 162.475, 162.425, 162.450, 162.500, 162.525];
        list.AddRange(wx.Select((f, i) => new NamedChannel(Mhz(f), $"Weatheradio WX{i + 1}")));
        for (var i = 0; i < 7; i++) list.Add(new NamedChannel(462_562_500 + i * 25_000L, $"FRS/GMRS {i + 1}"));
        for (var i = 0; i < 7; i++) list.Add(new NamedChannel(467_562_500 + i * 25_000L, $"FRS/GMRS {i + 8}"));
        for (var i = 0; i < 8; i++) list.Add(new NamedChannel(462_550_000 + i * 25_000L, $"FRS/GMRS {i + 15}"));
        for (var n = 7; n <= 97; n++) list.Add(new NamedChannel(160_110_000 + n * 15_000L, $"AAR {n:00}"));
        return list;
    }

    // ------------------------------------------------------------------ Europe (CEPT) and the United Kingdom

    private static readonly BandSegment[] EuropeSegments =
    [
        new("CB", 26_965_000, 27_405_000, 10_000, "FM", "CB (CEPT)", 26_965_000),
        new("6 m SSB/CW", 50_000_000, 50_300_000, 1_000, "USB", "Amateur 6 m weak signal"),
        new("6 m amateur", 50_000_000, 52_000_000, 10_000, "FM", "Amateur 6 m"),
        new("FM broadcast", 87_500_000, 108_000_000, 100_000, "WFM", "FM broadcast", 87_500_000),
        new("Aircraft", 108_000_000, 136_991_667, 8_333, "AM", "Aviation", 108_000_000),
        new("2 m amateur", 144_000_000, 146_000_000, 12_500, "FM", "Amateur 2 m"),
        new("VHF high", 146_000_000, 174_000_000, 12_500, "NFM", "VHF land mobile"),
        new("Marine VHF", 156_000_000, 162_025_000, 25_000, "FM", "Marine", 156_000_000),
        new("Military air", 225_000_000, 399_975_000, 25_000, "AM", "Military aviation"),
        new("TETRA", 380_000_000, 400_000_000, 25_000, "NFM", "TETRA emergency services (digital)", 380_012_500),
        new("UHF", 400_000_000, 470_000_000, 12_500, "NFM", "UHF land mobile"),
        new("70 cm amateur", 430_000_000, 440_000_000, 12_500, "FM", "Amateur 70 cm"),
        new("LPD433", 433_075_000, 434_775_000, 25_000, "NFM", "LPD433 licence-free", 433_075_000),
        new("PMR446", 446_000_000, 446_200_000, 12_500, "NFM", "PMR446 licence-free", 446_006_250),
    ];

    private static readonly BandPreset[] EuropePresets =
    [
        new("Aircraft 118-137 MHz", 118_000_000, 137_000_000),
        new("VHF 146-174 MHz", 146_000_000, 174_000_000),
        new("Marine VHF 156-162.1 MHz", 156_000_000, 162_100_000),
        new("UHF 400-470 MHz", 400_000_000, 470_000_000),
        new("PMR446 446.0-446.2 MHz", 446_000_000, 446_200_000),
        new("LPD433 433.05-434.79 MHz", 433_050_000, 434_790_000),
        new("2 m amateur 144-146 MHz", 144_000_000, 146_000_000),
        new("70 cm amateur 430-440 MHz", 430_000_000, 440_000_000),
        new("Military air 225-400 MHz", 225_000_000, 400_000_000),
        new("6 m amateur 50-52 MHz", 50_000_000, 52_000_000),
    ];

    private static List<NamedChannel> EuropeNamed()
    {
        var list = MarineInternational();
        for (var n = 1; n <= 16; n++) list.Add(new NamedChannel(446_006_250 + (n - 1) * 12_500L, $"PMR446 {n}"));
        for (var n = 1; n <= 69; n++) list.Add(new NamedChannel(433_075_000 + (n - 1) * 25_000L, $"LPD {n}"));
        return list;
    }

    private static readonly BandSegment[] UkSegments =
    [
        .. EuropeSegments,
        new("UK CB", 27_601_250, 27_991_250, 10_000, "FM", "CB (UK)", 27_601_250),
        new("4 m amateur", 70_000_000, 70_500_000, 12_500, "FM", "Amateur 4 m"),
    ];

    private static readonly BandPreset[] UkPresets =
    [
        .. EuropePresets,
        new("CB 26.96-27.99 MHz", 26_960_000, 28_000_000),
    ];

    private static List<NamedChannel> UkNamed()
    {
        var list = EuropeNamed();
        for (var n = 1; n <= 40; n++) list.Add(new NamedChannel(27_601_250 + (n - 1) * 10_000L, $"UK CB {n}"));
        return list;
    }

    // ------------------------------------------------------------------ Australia

    private static readonly BandSegment[] AustraliaSegments =
    [
        new("CB", 26_965_000, 27_405_000, 10_000, "AM", "27 MHz CB", 26_965_000),
        new("6 m SSB/CW", 50_000_000, 50_300_000, 1_000, "USB", "Amateur 6 m weak signal"),
        new("6 m amateur", 50_000_000, 54_000_000, 5_000, "FM", "Amateur 6 m"),
        new("FM broadcast", 87_500_000, 108_000_000, 100_000, "WFM", "FM broadcast", 87_500_000),
        new("Aircraft", 108_000_000, 137_000_000, 25_000, "AM", "Aviation", 108_000_000),
        new("2 m amateur", 144_000_000, 148_000_000, 12_500, "FM", "Amateur 2 m"),
        new("VHF high", 148_000_000, 174_000_000, 12_500, "NFM", "VHF land mobile"),
        new("Marine VHF", 156_000_000, 162_025_000, 25_000, "FM", "Marine", 156_000_000),
        new("Military air", 225_000_000, 399_975_000, 25_000, "AM", "Military aviation"),
        new("UHF", 400_000_000, 520_000_000, 12_500, "NFM", "UHF land mobile/public safety"),
        new("70 cm amateur", 420_000_000, 450_000_000, 12_500, "FM", "Amateur 70 cm"),
        new("UHF CB", 476_425_000, 477_412_500, 12_500, "NFM", "UHF CB", 476_425_000),
    ];

    private static readonly BandPreset[] AustraliaPresets =
    [
        new("UHF CB 476.4-477.4 MHz", 476_400_000, 477_420_000),
        new("Aircraft 118-137 MHz", 118_000_000, 137_000_000),
        new("VHF 148-174 MHz", 148_000_000, 174_000_000),
        new("Marine VHF 156-162.1 MHz", 156_000_000, 162_100_000),
        new("UHF 400-520 MHz", 400_000_000, 520_000_000),
        new("2 m amateur 144-148 MHz", 144_000_000, 148_000_000),
        new("70 cm amateur 420-450 MHz", 420_000_000, 450_000_000),
        new("Military air 225-400 MHz", 225_000_000, 400_000_000),
        new("6 m amateur 50-54 MHz", 50_000_000, 54_000_000),
    ];

    private static List<NamedChannel> AustraliaNamed()
    {
        var list = MarineInternational();
        // UHF CB: channels 1-40 every 25 kHz from 476.425, 41-80 in between them from 476.4375.
        for (var n = 1; n <= 40; n++) list.Add(new NamedChannel(476_425_000 + (n - 1) * 25_000L, $"UHF CB {n}"));
        for (var n = 41; n <= 80; n++) list.Add(new NamedChannel(476_437_500 + (n - 41) * 25_000L, $"UHF CB {n}"));
        return list;
    }

    // ------------------------------------------------------------------ shared

    private static long Mhz(double mhz) => (long)Math.Round(mhz * 1e6);

    /// <summary>
    /// International marine VHF (ITU Appendix 18): channels 1–28 at 156.050 + 50 kHz steps and 60–88 at 156.025 +
    /// 50 kHz steps (the ship's frequency). Duplex channels' coast stations send 4.6 MHz higher.
    /// </summary>
    private static List<NamedChannel> MarineInternational()
    {
        var list = new List<NamedChannel>();
        bool Simplex(int ch) => ch is >= 6 and <= 17 && ch != 7 || ch is >= 67 and <= 77 && ch != 70;
        void Add(int ch, long ship)
        {
            if (ch == 70)
            {
                list.Add(new NamedChannel(ship, "Marine 70 (DSC)"));
                return;
            }
            list.Add(new NamedChannel(ship, $"Marine {ch}"));
            if (!Simplex(ch)) list.Add(new NamedChannel(ship + 4_600_000, $"Marine {ch} (coast)"));
        }
        for (var ch = 1; ch <= 28; ch++) Add(ch, 156_000_000 + ch * 50_000L);
        for (var ch = 60; ch <= 88; ch++) Add(ch, 156_025_000 + (ch - 60) * 50_000L);
        return list;
    }

    // Declared after the arrays they use, so those are set first.
    private static readonly Lazy<BandPlan> Ca = new(() => new BandPlan("Canada", CanadaSegments, CanadaPresets, CanadaNamed()));
    private static readonly Lazy<BandPlan> Uk = new(() => new BandPlan("United Kingdom", UkSegments, UkPresets, UkNamed()));
    private static readonly Lazy<BandPlan> Eu = new(() => new BandPlan("Europe (CEPT)", EuropeSegments, EuropePresets, EuropeNamed()));
    private static readonly Lazy<BandPlan> Au = new(() => new BandPlan("Australia", AustraliaSegments, AustraliaPresets, AustraliaNamed()));
}
