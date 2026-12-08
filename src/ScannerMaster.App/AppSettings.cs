using System.IO;
using System.Text.Json;

namespace ScannerMaster.App;

/// <summary>One scanner's connection and audio preferences.</summary>
public sealed class ScannerSettings
{
    /// <summary>Stable identifier (web remote URLs, selection); never shown.</summary>
    public string Id { get; set; } = NewId();

    internal static string NewId() => Guid.NewGuid().ToString("N")[..10];

    /// <summary>Tab title, and the scanner name stored with each logged call.</summary>
    public string Name { get; set; } = "Scanner";
    public string? SerialPort { get; set; }
    public bool UseNetwork { get; set; }
    public string Host { get; set; } = "";
    public int PushIntervalMs { get; set; } = 500;

    /// <summary>"none", "network", or "linein:&lt;device name&gt;".</summary>
    public string AudioSource { get; set; } = "none";
    public bool RecordCalls { get; set; } = true;
    public bool MonitorAudio { get; set; }

    /// <summary>Protocol family (ScannerMaster.Drivers.ScannerFamily key); null = Uniden SDS / HomePatrol.</summary>
    public string? Family { get; set; }

    /// <summary>Serial speed for non-SDS families; null = the family's default.</summary>
    public int? BaudRate { get; set; }

    /// <summary>"host:port" of a network-only type's server (rigctld, gqrx, SDR++).</summary>
    public string? Server { get; set; }

    /// <summary>Model name of a simulated scanner (no hardware), e.g. "SDS200" or "IC-R8600"; null for a real one.</summary>
    public string? Simulator { get; set; }

    /// <summary>Decode APRS / 1200-baud packet from this scanner's audio.</summary>
    public bool DecodeAprs { get; set; }

    /// <summary>
    /// Sticky call log: a transmission on the same system and talkgroup or channel within
    /// <see cref="StickyHangSeconds"/> of the last one continues its line (and its recording).
    /// </summary>
    public bool StickyCallLog { get; set; }

    /// <summary>The scanner's delay time, which the status doesn't report: how long a line stays open after a transmission.</summary>
    public double StickyHangSeconds { get; set; } = 2;

    /// <summary>Sticky display: keep the last call on the display mirror while scanning, marked "Scanning".</summary>
    public bool StickyDisplay { get; set; }
}

/// <summary>Web remote access. Off by default; the access code is generated on first use.</summary>
public sealed class RemoteSettings
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = ScannerMaster.Remote.RemoteServer.DefaultPort;
    public string AccessCode { get; set; } = "";

    /// <summary>A second code that can watch and listen but not control; empty = none.</summary>
    public string ListenCode { get; set; } = "";
}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
}

/// <summary>Preferences, stored in settings.json (see <see cref="ScannerMaster.Core.AppPaths"/>).</summary>
/// <summary>The Signal finder tab's choices and the frequencies the user ignores.</summary>
public sealed class SignalFinderSettings
{
    public string Source { get; set; } = "sim";
    public double StartMHz { get; set; } = 136;
    public double StopMHz { get; set; } = 174;
    public double BinKHz { get; set; } = 5;
    public int LnaDb { get; set; } = 16;
    public int VgaDb { get; set; } = 20;
    public bool Amp { get; set; }
    public double ThresholdDb { get; set; } = 10;
    public string ToolsFolder { get; set; } = "";
    public string CsvFile { get; set; } = "";
    public string HackRfSerial { get; set; } = "";
    public string BladeRfSerial { get; set; } = "";
    public string RtlSdrSerial { get; set; } = "";

    /// <summary>The RTL-SDR's frequency correction in ppm (native and rtl_power / rtl_sdr).</summary>
    public int RtlPpm { get; set; }
    public List<long> IgnoredHz { get; set; } = [];

    /// <summary>The band plan file name (without .json), or empty for the built-in United States plan.</summary>
    public string BandPlan { get; set; } = "";

    /// <summary>The scanner last used for Listen on scanner (by name).</summary>
    public string ListenScanner { get; set; } = "";
    public int ListenSeconds { get; set; } = 20;

    /// <summary>Identify all keeps waiting for new signals while the sweep runs.</summary>
    public bool KeepIdentifying { get; set; }

    /// <summary>Repeat: how long each run lasts and how often one starts (start to start), in minutes.</summary>
    public int RepeatRunMinutes { get; set; } = 15;
    public int RepeatEveryMinutes { get; set; } = 60;

    /// <summary>Repeat only between these times of day ("22:00", "06:00"); empty for any time.</summary>
    public string RepeatFrom { get; set; } = "";
    public string RepeatTo { get; set; } = "";

    /// <summary>Alerts: a Windows notification for new signals and for continuous ones that go quiet.</summary>
    public bool AlertNew { get; set; }
    public bool AlertGone { get; set; }
    public bool AlertSound { get; set; }
    public double AlertMinSnrDb { get; set; } = 15;

    /// <summary>Band names to alert on, comma separated; empty for all.</summary>
    public string AlertBands { get; set; } = "";

    /// <summary>Listen with the SDR: mode ("Auto", "FM", "AM", "Wide FM"), squelch in dB, volume 0-100, and recording.</summary>
    public string SdrListenMode { get; set; } = "Auto";
    public double SdrSquelchDb { get; set; } = 6;
    public double SdrVolume { get; set; } = 70;
    public bool SdrRecord { get; set; }

    /// <summary>Listen with the SDR: the filter width ("Auto" or e.g. "2.4 kHz") and broadcast FM's 50 µs de-emphasis.</summary>
    public string SdrFilter { get; set; } = "Auto";
    public bool SdrDeemphasis50 { get; set; }

    /// <summary>Which group of tools under the spectrum is shown: saved sweeps, the SDR, or identify.</summary>
    public int ToolsTab { get; set; }
}

/// <summary>
/// The RadioReference account used to look found signals up. The password and API key are kept encrypted for
/// this Windows user (<see cref="Secret"/>); on another PC or account they can't be read and must be entered again.
/// </summary>
/// <summary>The APRS tab's iGate: passes packets heard on the air to APRS-IS.</summary>
/// <summary>Speech to text (Whisper, on this PC) for recorded calls.</summary>
public sealed class SpeechToTextSettings
{
    public bool Enabled { get; set; }

    /// <summary>Which Whisper model: tiny.en, base.en, small.en or base.</summary>
    public string Model { get; set; } = "base.en";
}

public sealed class AprsSettings
{
    public bool IGate { get; set; }
    public string Callsign { get; set; } = "";
    public string Server { get; set; } = ScannerMaster.Aprs.AprsIsGate.DefaultServer;
    public int Port { get; set; } = ScannerMaster.Aprs.AprsIsGate.DefaultPort;

    /// <summary>The iGate's position for its own beacon ("41.5, -72.75"); empty = no beacon.</summary>
    public string Position { get; set; } = "";

    /// <summary>Notify when a message to <see cref="Callsign"/> (any SSID) is heard.</summary>
    public bool AlertMessages { get; set; } = true;
}

/// <summary>One place finished calls are uploaded to; the API key is kept encrypted (see <see cref="Secret"/>).</summary>
public sealed class UploadTargetSettings
{
    public ScannerMaster.Core.UploadKind Kind { get; set; }
    public bool Enabled { get; set; } = true;
    public string Url { get; set; } = "";
    public string ProtectedApiKey { get; set; } = "";
    public string SystemId { get; set; } = "";
    public string Systems { get; set; } = "";
    public string Talkgroups { get; set; } = "";

    /// <summary>Conventional channels to send, "154.430=1, 155.100=2" (frequency in MHz = the number the service knows it by).</summary>
    public string Channels { get; set; } = "";
}

public sealed class RadioReferenceSettings
{
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public string ProtectedAppKey { get; set; } = "";

    /// <summary>Home ZIP code: its county is searched first.</summary>
    public string Zip { get; set; } = "";

    /// <summary>Also search the whole state when the county has nothing.</summary>
    public bool SearchState { get; set; } = true;

    /// <summary>Talkgroups from RadioReference go to the card with a matched system.</summary>
    public bool WriteTalkgroups { get; set; } = true;

    /// <summary>Skip encrypted talkgroups (they can't be heard) instead of writing them set to avoid.</summary>
    public bool SkipEncrypted { get; set; }
}

/// <summary>Alerts for watched talkgroups and units (the IDs themselves are in ids.json).</summary>
public sealed class IdAlertSettings
{
    public bool AlertSound { get; set; } = true;

    /// <summary>The same ID alerts again only after this many minutes.</summary>
    public int RepeatMinutes { get; set; } = 5;
}

/// <summary>Automatic deletion of old recordings; 0 switches a limit off.</summary>
public sealed class RecordingCleanupSettings
{
    public int MaxDays { get; set; }
    public double MaxGb { get; set; }

    /// <summary>
    /// The user confirmed these limits (with Clean up now), so the hourly clean-up may apply them. Changing a limit
    /// clears it. True when missing, for settings saved before this existed.
    /// </summary>
    public bool Confirmed { get; set; } = true;
}

public sealed class AppSettings
{
    public List<ScannerSettings> Scanners { get; set; } = [];

    public string RecordingFolder { get; set; } = ScannerMaster.Core.AppPaths.DefaultRecordingFolder;

    /// <summary>Last window position and size (restored only if still on a connected screen).</summary>
    public WindowPlacement? Window { get; set; }

    public RemoteSettings Remote { get; set; } = new();

    public SignalFinderSettings SignalFinder { get; set; } = new();

    public RadioReferenceSettings RadioReference { get; set; } = new();

    public IdAlertSettings Ids { get; set; } = new();

    public RecordingCleanupSettings Cleanup { get; set; } = new();

    public List<UploadTargetSettings> Uploads { get; set; } = [];

    public AprsSettings Aprs { get; set; } = new();

    public SpeechToTextSettings SpeechToText { get; set; } = new();

    // Phase 2/3 single-scanner fields, read once and moved into Scanners[0].
    public string? SerialPort { get; set; }
    public bool? UseNetwork { get; set; }
    public string? Host { get; set; }
    public int? PushIntervalMs { get; set; }
    public string? AudioSource { get; set; }
    public bool? RecordCalls { get; set; }
    public bool? MonitorAudio { get; set; }

    private static string FilePath => ScannerMaster.Core.AppPaths.SettingsFile;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _saveLock = new();

    /// <summary>Set by <see cref="Load"/> when settings.json couldn't be read: what happened, to show the user.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? LoadProblem { get; private set; }

    /// <summary>
    /// Reads settings.json. A file that can't be read is renamed to settings.json.bad-&lt;time&gt; (never overwritten)
    /// and the copy from the save before, settings.json.bak, is used instead; defaults only if neither can be read.
    /// </summary>
    public static AppSettings Load()
    {
        if (!File.Exists(FilePath))
        {
            var fresh = new AppSettings();
            fresh.Migrate();
            return fresh;
        }
        var s = TryRead(FilePath, out var error);
        string? problem = null;
        if (s is null)
        {
            var aside = ScannerMaster.Core.AtomicFile.SetAside(FilePath);
            var backup = ScannerMaster.Core.AtomicFile.BackupPath(FilePath);
            s = File.Exists(backup) ? TryRead(backup, out _) : null;
            problem = $"settings.json couldn't be read ({error}). " +
                      (s is not null ? "The settings from the save before it were used." : "Default settings were used.") +
                      (aside is not null ? $" The unreadable file was kept as {Path.GetFileName(aside)}." : "");
            ScannerMaster.Core.AppLog.Warn(problem);
            s ??= new AppSettings();
        }
        s.LoadProblem = problem;
        s.Migrate();
        return s;
    }

    private static AppSettings? TryRead(string path, out string? error)
    {
        error = null;
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                error = "the file is empty";
                return null;
            }
            return JsonSerializer.Deserialize<AppSettings>(text, Json) ?? throw new JsonException("the file holds null");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return null;
        }
    }

    private void Migrate()
    {
        if (Scanners.Count == 0)
        {
            Scanners.Add(new ScannerSettings
            {
                Name = "SDS200", // Phase 3 logged calls under the model name

                SerialPort = SerialPort,
                UseNetwork = UseNetwork ?? false,
                Host = Host ?? "",
                PushIntervalMs = PushIntervalMs ?? 500,
                AudioSource = AudioSource ?? "none",
                RecordCalls = RecordCalls ?? true,
                MonitorAudio = MonitorAudio ?? false,
            });
        }
        // Profiles saved before IDs existed, or hand-edited duplicates.
        var seen = new HashSet<string>();
        foreach (var s in Scanners)
            if (string.IsNullOrWhiteSpace(s.Id) || !seen.Add(s.Id)) { s.Id = ScannerSettings.NewId(); seen.Add(s.Id); }
        if (string.IsNullOrWhiteSpace(Remote.AccessCode)) Remote.AccessCode = ScannerMaster.Remote.RemoteAuth.NewAccessCode();
        if (Remote.Port is < 1 or > 65535) Remote.Port = ScannerMaster.Remote.RemoteServer.DefaultPort;

        SerialPort = Host = AudioSource = null;
        UseNetwork = RecordCalls = MonitorAudio = null;
        PushIntervalMs = null;
    }

    public void Save()
    {
        lock (_saveLock)
        {
            try
            {
                ScannerMaster.Core.AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not fatal: settings just won't persist.
            }
        }
    }
}
