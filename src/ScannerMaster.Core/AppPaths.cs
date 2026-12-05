namespace ScannerMaster.Core;

/// <summary>
/// Where the app keeps its files. Normal install: settings in %AppData%, call log and logs in
/// %LocalAppData%, recordings in Music. Portable: a file named "portable.txt" next to the exe puts
/// everything under a "data" folder beside it (for USB sticks and shared tool folders).
/// </summary>
public static class AppPaths
{
    private const string AppFolder = "ScannerMasterControl";

    public static string ExeFolder { get; } = AppContext.BaseDirectory;

    public static bool IsPortable { get; } = File.Exists(Path.Combine(ExeFolder, "portable.txt"));

    private static string PortableRoot => Path.Combine(ExeFolder, "data");

    /// <summary>Call log database and logs.</summary>
    public static string DataFolder => IsPortable
        ? PortableRoot
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolder);

    public static string SettingsFile => IsPortable
        ? Path.Combine(PortableRoot, "settings.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolder, "settings.json");

    public static string CallLogFile => Path.Combine(DataFolder, "calls.db");

    /// <summary>Talkgroup and unit ID names and watch alerts.</summary>
    public static string IdBookFile => Path.Combine(DataFolder, "ids.json");

    public static string AprsLogFile => Path.Combine(DataFolder, "aprs.db");

    /// <summary>The Signal finder's saved sweeps.</summary>
    public static string SignalsFile => Path.Combine(DataFolder, "signals.db");

    /// <summary>The user's band plans (JSON) for the Signal finder.</summary>
    public static string BandPlanFolder => Path.Combine(DataFolder, "bandplans");

    /// <summary>Band plans shipped next to the program, if any.</summary>
    public static string BundledBandPlanFolder => Path.Combine(ExeFolder, "bandplans");

    public static string LogFolder => Path.Combine(DataFolder, "logs");

    public static string DefaultRecordingFolder => IsPortable
        ? Path.Combine(PortableRoot, "recordings")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), AppFolder);
}
