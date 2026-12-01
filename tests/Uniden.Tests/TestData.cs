namespace Uniden.Tests;

/// <summary>Golden captures from a real SDS200 (firmware 1.23.01), recorded with smc-probe on 2026-12-01.</summary>
internal static class TestData
{
    private static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", name);

    /// <summary>GSI reply while trunk-scanning, no call active.</summary>
    public static string GsiIdleTrunk => File.ReadAllText(PathOf("gsi-idle-trunk.xml"));

    /// <summary>PSI push during a P25 voice call.</summary>
    public static string PsiP25Call => File.ReadAllText(PathOf("psi-p25-call.xml"));

    /// <summary>GLT,FL reply.</summary>
    public static string GltFavorites => File.ReadAllText(PathOf("glt-fl.xml"));

    /// <summary>All pages of a multi-page GLT capture, in order (e.g. "glt-dept-93": 9 pages).</summary>
    public static IReadOnlyList<string> GltPages(string folder) =>
        Directory.GetFiles(PathOf(folder), "*.xml").Order(StringComparer.Ordinal).Select(File.ReadAllText).ToList();

    /// <summary>Raw USB bytes of the reply to one GLT,DEPT,93 request: 9 pages streamed back to back.</summary>
    public static byte[] GltDeptStream => File.ReadAllBytes(PathOf("glt-dept-93-stream.bin"));

    /// <summary>Raw USB bytes of a 2-minute PSI,500 session: PSI,OK + 220 pushes + PSI,OK.</summary>
    public static byte[] PsiStream => File.ReadAllBytes(PathOf("psi-stream-sds200.bin"));
}
