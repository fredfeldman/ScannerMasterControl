namespace Uniden.Simulator;

/// <param name="Model">As the scanner reports it (MDL, CI-V model, …).</param>
/// <param name="Family">The protocol family key, as in ScannerMaster.Drivers.ScannerFamily.</param>
/// <param name="Handheld">Uses the handheld scene (else the base station one).</param>
/// <param name="Trunking">Can follow trunked systems; if not, the scene is conventional only.</param>
public sealed record SimModel(string Model, string Family, string Maker, bool Handheld, bool Trunking, string Version, string Description)
{
    public override string ToString() => $"{Maker} {Model}";
}

/// <summary>Every scanner model that can be simulated.</summary>
public static class SimModels
{
    public static IReadOnlyList<SimModel> All { get; } =
    [
        new("SDS100", "uniden-sds", "Uniden", true, true, "1.00.00", "handheld: P25 trunked, marine, APRS"),
        new("SDS200", "uniden-sds", "Uniden", false, true, "1.00.00", "base station: conventional, P25 trunked, APRS"),
        new("BCD436HP", "uniden-sds", "Uniden", true, true, "1.00.00", "HomePatrol-2 handheld: same protocol as the SDS"),
        new("BCD536HP", "uniden-sds", "Uniden", false, true, "1.00.00", "HomePatrol-2 base: same protocol as the SDS"),
        new("BCD996P2", "uniden-legacy", "Uniden", false, true, "1.00.00", "older base/mobile: GLG/STS protocol, trunking"),
        new("BCD325P2", "uniden-legacy", "Uniden", true, true, "1.00.00", "older handheld: GLG/STS protocol, trunking"),
        new("BC125AT", "uniden-legacy", "Uniden", true, false, "1.00.00", "analog handheld: conventional only"),
        new("IC-R8600", "icom-civ", "Icom", false, false, "CI-V 96h", "wideband receiver over CI-V"),
        new("IC-R30", "icom-civ", "Icom", true, false, "CI-V 9Ch", "handheld receiver over CI-V"),
        new("AR-DV1", "aor", "AOR", false, false, "1512A", "digital voice receiver: conventional"),
        new("TRX-1", "whistler", "Whistler", true, true, "5.0", "handheld: trunking, RCIP protocol"),
        new("TRX-2", "whistler", "Whistler", false, true, "5.0", "base/mobile: trunking, RCIP protocol"),
        new("TS-590SG", "kenwood", "Kenwood", false, false, "ID 023", "HF/6 m transceiver: semicolon CAT"),
        new("TH-D74", "kenwood", "Kenwood", true, false, "1.10", "handheld: wideband receive, CR-terminated commands"),
        new("FT-991A", "yaesu", "Yaesu", false, false, "ID 0670", "HF/VHF/UHF transceiver: semicolon CAT"),
        new("FT-817", "yaesu-5byte", "Yaesu", true, false, "binary CAT", "portable transceiver: 5-byte binary CAT"),
        new("VR-5000", "yaesu-5byte", "Yaesu", false, false, "binary CAT", "communications receiver: signal and squelch only"),
    ];

    public static SimModel? Find(string? model) =>
        All.FirstOrDefault(m => string.Equals(m.Model, model?.Trim(), StringComparison.OrdinalIgnoreCase));
}
