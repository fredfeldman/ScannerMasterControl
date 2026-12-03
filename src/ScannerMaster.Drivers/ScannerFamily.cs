using Uniden.Transport;

namespace ScannerMaster.Drivers;

/// <summary>The remote-control protocols the app speaks.</summary>
public static class ScannerFamily
{
    /// <summary>Uniden SDS100/150/200 and BCD436HP/536HP: the app's native protocol, no bridge.</summary>
    public const string UnidenSds = "uniden-sds";
    public const string UnidenLegacy = "uniden-legacy";
    public const string Icom = "icom-civ";
    public const string Aor = "aor";
    public const string Whistler = "whistler";
    public const string Kenwood = "kenwood";
    public const string YaesuCat = "yaesu";
    public const string YaesuBinary = "yaesu-5byte";
    public const string HomePatrol1 = "uniden-hp1";
    public const string GrePsr = "gre-psr";
    public const string Alinco = "alinco";
    public const string Rigctl = "rigctl";

    /// <param name="TwoStopBits">The serial line is 8N2.</param>
    /// <param name="TcpPort">Reached over TCP only (no serial port); the server's usual port.</param>
    /// <param name="Transceiver">Can transmit: DTR is left off so it can't key the radio.</param>
    public sealed record Info(string Key, string Name, string Models, int DefaultBaud, bool Network, bool TwoStopBits = false, bool Transceiver = false, int? TcpPort = null)
    {
        /// <summary>Shown to screen readers in the scanner type picker.</summary>
        public override string ToString() => Name;
    }

    public static IReadOnlyList<Info> All { get; } =
    [
        new(UnidenSds, "Uniden SDS / HomePatrol", "SDS100, SDS150, SDS200, BCD436HP, BCD536HP", SerialTransport.DefaultBaudRate, Network: true),
        new(HomePatrol1, "Uniden HomePatrol-1", "HomePatrol-1 (firmware 2.02+ with the Extreme upgrade)", HomePatrolDriver.DefaultBaudRate, Network: false),
        new(UnidenLegacy, "Uniden (older models)", "BCD996P2/XT, BCD396XT, BCD325P2, BC125AT, UBC125XLT, UBC126AT, BC75XLT…", UnidenLegacyDriver.DefaultBaudRate, Network: false),
        new(Icom, "Icom (CI-V)", "IC-R8600, IC-R30, IC-R9500, IC-R75, IC-R20…", IcomCivDriver.DefaultBaudRate, Network: false),
        new(Aor, "AOR", "AR-DV1, AR5001D, AR5700D, AR8200, AR8600", AorDriver.DefaultBaudRate, Network: false, TwoStopBits: true),
        new(Whistler, "Whistler", "TRX-1, TRX-2, WS1080, WS1088, WS1095, WS1098, RadioShack Pro-18, Pro-668", WhistlerDriver.DefaultBaudRate, Network: false),
        new(GrePsr, "GRE / RadioShack PSR", "GRE PSR-500, PSR-600, RadioShack Pro-106, Pro-197, Pro-651, Pro-652, Whistler WS1040, WS1065", WhistlerDriver.DefaultBaudRate, Network: false),
        new(Kenwood, "Kenwood", "TS-480, TS-590S/SG, TS-890S, TS-990S, TS-2000, TH-D74, TH-D75…", KenwoodDriver.DefaultBaudRate, Network: false, Transceiver: true),
        new(YaesuCat, "Yaesu (CAT)", "FT-991/991A, FT-710, FT-891, FT-450D, FTDX10, FTDX101, FTDX3000…", YaesuCatDriver.DefaultBaudRate, Network: false, Transceiver: true),
        new(YaesuBinary, "Yaesu (5-byte CAT)", "FT-817/818, FT-857, FT-897, VR-5000", YaesuBinaryDriver.DefaultBaudRate, Network: false, TwoStopBits: true, Transceiver: true),
        new(Alinco, "Alinco", "DJ-X100, DX-R8 (frequency and mode only)", AlincoDriver.DefaultBaudRate, Network: false, TwoStopBits: true),
        new(Rigctl, "Hamlib rigctld / SDR (network)", "Any radio through hamlib rigctld; gqrx; SDR++", 0, Network: false, TcpPort: RigctlDriver.DefaultPort),
    ];

    public static Info Get(string? key) => All.FirstOrDefault(f => f.Key == key) ?? All[0];

    /// <summary>A bridged connection for a non-SDS family; null for <see cref="UnidenSds"/>.</summary>
    /// <summary>The connection for a TCP-only family, from "host" or "host:port".</summary>
    public static TcpTransport OpenTcp(string? family, string server)
    {
        var (host, port) = TcpTransport.Parse(server, Get(family).TcpPort ?? 4532);
        return new TcpTransport(host, port);
    }

    public static ITransport? CreateBridge(string? family, ITransport raw) => family switch
    {
        UnidenLegacy => new BridgeTransport(new UnidenLegacyDriver(raw)),
        Icom => new BridgeTransport(new IcomCivDriver(raw)),
        Aor => new BridgeTransport(new AorDriver(raw)),
        Whistler => new BridgeTransport(new WhistlerDriver(raw)),
        Kenwood => new BridgeTransport(new KenwoodDriver(raw)),
        YaesuCat => new BridgeTransport(new YaesuCatDriver(raw)),
        YaesuBinary => new BridgeTransport(new YaesuBinaryDriver(raw)),
        HomePatrol1 => new BridgeTransport(new HomePatrolDriver(raw)),
        GrePsr => new BridgeTransport(new WhistlerDriver(raw, psr: true)),
        Alinco => new BridgeTransport(new AlincoDriver(raw)),
        Rigctl => new BridgeTransport(new RigctlDriver(raw)),
        _ => null,
    };

    /// <summary>The serial port with the line settings this family needs.</summary>
    public static SerialTransport OpenSerial(string? family, string port, int baud)
    {
        var info = Get(family);
        return new SerialTransport(port, baud, info.TwoStopBits, dtr: !info.Transceiver);
    }
}
