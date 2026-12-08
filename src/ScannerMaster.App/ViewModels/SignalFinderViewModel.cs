using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ScannerMaster.Core;
using ScannerMaster.Core.RadioReference;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.BladeRf;
using ScannerMaster.Sdr.HackRf;
using Uniden.Protocol;
using Uniden.Session;
using Uniden.Simulator;

namespace ScannerMaster.App.ViewModels;

/// <summary>Where the Signal finder's sweeps come from.</summary>
public sealed record SpectrumSourceChoice(string Key, string Name, string Help)
{
    public override string ToString() => Name;
}

/// <summary>A radio to sweep with: a serial number, or null for the first one found.</summary>
public sealed record DeviceChoice(string? Serial, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One row of the found-signals grid (kept between refreshes so selection survives).</summary>
public sealed partial class CandidateRow : ObservableObject
{
    public CandidateRow(CandidateInfo info)
    {
        _info = info;
        _name = info.SuggestedName;
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Frequency), nameof(Offset), nameof(Bandwidth), nameof(Peak), nameof(Snr),
        nameof(Hits), nameof(Duty), nameof(OnTime), nameof(LastSeen), nameof(Band), nameof(Modulation), nameof(Hint), nameof(Status), nameof(IsOn),
        nameof(Periods), nameof(Revisit))]
    private CandidateInfo _info;

    public IReadOnlyList<OnPeriod> Periods => Info.Periods;
    public TimeSpan Revisit => Info.Revisit;

    /// <summary>The time the sweep watched, the same for every row so their activity bars line up.</summary>
    [ObservableProperty] private DateTime _activityFrom;
    [ObservableProperty] private DateTime _activityTo;

    /// <summary>The name used when the signal is added to a list (editable).</summary>
    [ObservableProperty] private string _name;

    public long ChannelHz => Info.ChannelHz;
    public string Frequency => (Info.ChannelHz / 1e6).ToString("0.00000", CultureInfo.InvariantCulture);
    public string Offset => Info.OffsetHz is var o && Math.Abs(o) < 500 ? "" : $"{o / 1000:+0.0;-0.0} kHz";
    public string Bandwidth => $"{Info.BandwidthHz / 1000:0.#} kHz";
    public string Peak => $"{Info.PeakDb:0}";
    public string Snr => $"{Info.SnrDb:0}";
    public int Hits => Info.Hits;
    public string Duty => $"{Info.Duty:P0}";
    public string OnTime => Info.OnTime.TotalHours >= 1 ? Info.OnTime.ToString(@"h\:mm\:ss") : Info.OnTime.ToString(@"m\:ss");
    public string LastSeen => Info.LastSeen.ToString("HH:mm:ss");
    public string Band => Info.Band;
    public string Modulation => Info.Modulation;
    public string Hint => Info.Hint;
    public string Status => Info.Status.ToString();
    public bool IsOn => Info.IsOn;

    /// <summary>CTCSS tone, DCS code or NAC, from a scanner (Listen on scanner) or typed in; goes into the list with the signal.</summary>
    [ObservableProperty] private string _tone = "";

    partial void OnToneChanged(string value)
    {
        var normal = FrequencyEntry.NormalizeTone(value);
        if (normal != value) Tone = normal;
    }

    /// <summary>What the scanner reported when it listened (Listen on scanner).</summary>
    [ObservableProperty] private string _heard = "";

    /// <summary>How it differs from the sweep it's compared with ("New", "Gone", "Busier: …"), or "".</summary>
    [ObservableProperty] private string _change = "";

    /// <summary>The possible trunked system it belongs to ("System 1 control", "System 1"), or "".</summary>
    [ObservableProperty] private string _system = "";

    /// <summary>What RadioReference lists on it ("Sheriff Dispatch · Law Enforcement / Sheriff · FMN"), "Not listed", or "" before a lookup.</summary>
    [ObservableProperty] private string _reference = "";

    /// <summary>What the SDR made of it (Classify): "P25 control channel", "Analog FM", "DMR repeater · colour code 1", or "".</summary>
    [ObservableProperty] private string _classified = "";

    /// <summary>A signal of the earlier sweep that this one doesn't have (shown greyed while comparing).</summary>
    public bool IsGhost { get; init; }

    /// <summary>The scanner decoded digital (P25) on it.</summary>
    public bool Digital { get; set; }

    /// <summary>A scanner has listened to it, so its recorded calls are linked to it.</summary>
    public bool Listened { get; set; }

    /// <summary>The latest recording of a call on it, made while the scanner was held there.</summary>
    [ObservableProperty] private string? _clipPath;
}

/// <summary>
/// The "Signal finder" tab: sweeps a range with an SDR (libhackrf, libbladeRF, hackrf_sweep, rtl_power, soapy_power), a recorded
/// sweep CSV or a simulation; shows the spectrum and waterfall; lists the signals in use with how busy
/// they are; and adds the chosen ones to a frequency list, from where they go to the scanner's SD card.
/// Each sweep's signals are kept in signals.db, so they can be opened again later.
/// </summary>
public sealed partial class SignalFinderViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private readonly AppSettings _app;
    private readonly SignalFinderSettings _s;
    private readonly DispatcherTimer _refresh;
    private CancellationTokenSource? _cts;
    private long[] _known = [];

    public SignalFinderViewModel(MainViewModel main, AppSettings app)
    {
        _main = main;
        _app = app;
        _s = app.SignalFinder;
        _source = Sources.FirstOrDefault(x => x.Key == _s.Source) ?? Sources[^1];
        _startMHz = _s.StartMHz;
        _stopMHz = _s.StopMHz;
        _binKHz = _s.BinKHz;
        _lnaDb = _s.LnaDb;
        _ppm = Math.Clamp(_s.RtlPpm, -500, 500);
        _vgaDb = _s.VgaDb;
        _amp = _s.Amp;
        _thresholdDb = _s.ThresholdDb;
        _toolsFolder = _s.ToolsFolder;
        _csvFile = _s.CsvFile;
        _listenSeconds = _s.ListenSeconds is >= 3 and <= 300 ? _s.ListenSeconds : 20;
        _keepIdentifying = _s.KeepIdentifying;
        _runMinutes = _s.RepeatRunMinutes;
        _everyMinutes = _s.RepeatEveryMinutes;
        _repeatFrom = _s.RepeatFrom;
        _repeatTo = _s.RepeatTo;
        _sdrMode = SdrModeNames.Contains(_s.SdrListenMode) ? _s.SdrListenMode : "Auto";
        _sdrSquelchDb = Math.Clamp(_s.SdrSquelchDb, 0, 30);
        _sdrVolume = Math.Clamp(_s.SdrVolume, 0, 100);
        _sdrRecord = _s.SdrRecord;
        _sdrFilter = SdrFilterNames.Contains(_s.SdrFilter) ? _s.SdrFilter : "Auto";
        _sdrDeemphasis = SdrDeemphasisNames[_s.SdrDeemphasis50 ? 1 : 0];
        _sdrSquelch = (float)_sdrSquelchDb;
        _sdrGain = (float)(_sdrVolume / 100);
        _sdrRecording = _sdrRecord;
        _toolsTab = Math.Clamp(_s.ToolsTab, 0, 2);
        _alertNew = _s.AlertNew;
        _alertGone = _s.AlertGone;
        _alertSound = _s.AlertSound;
        _alertMinSnrDb = _s.AlertMinSnrDb;
        _alertBands = _s.AlertBands;
        _notifier = main.Notifier;
        _notifier.Want(nameof(SignalFinderViewModel), _alertNew || _alertGone);
        _alerts.Rules = AlertRulesNow();
        ResetDevices();
        _bandPlan = BandPlan.UnitedStates;
        var problems = LoadBandPlans();
        if (problems.Length > 0) _status = problems;
        _preset = MatchingPreset();
        RefreshSavedSweeps();
        UpdateRadioReferenceStatus();
        _refresh = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshCandidates(), Dispatcher.CurrentDispatcher);
        _scheduleTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ScheduleTick(), Dispatcher.CurrentDispatcher);
        _scheduleTimer.Stop();
    }

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "Signal finder";

    public IReadOnlyList<SpectrumSourceChoice> Sources { get; } =
    [
        new("hackrf-native", "HackRF", "Sweeps 1 MHz-6 GHz very fast through libhackrf (hackrf.dll from the HackRF tools, PothosSDR or radioconda). Receive only."),
        new("hackrf", "HackRF (hackrf_sweep)", "Runs hackrf_sweep from the HackRF tools and reads its output."),
        new("bladerf", "bladeRF", "Steps a bladeRF (2.0 micro: about 63 MHz-6 GHz; original: about 293 MHz-3.8 GHz) through libbladeRF (bladeRF.dll from the bladeRF software, PothosSDR or radioconda). Receive only."),
        new("rtl-native", "RTL-SDR", "Sweeps 24-1766 MHz through librtlsdr (rtlsdr.dll from the rtl-sdr tools, PothosSDR or radioconda), and listens and scans retuning in milliseconds. Below 24 MHz it uses direct sampling (RTL-SDR Blog V3 and V4). Set the PPM correction for your dongle."),
        new("rtl", "RTL-SDR (rtl_power)", "Slower sweeps, 24-1766 MHz. Needs rtl_power from the rtl-sdr tools; listening restarts rtl_sdr on every retune."),
        new("soapy", "SoapySDR (soapy_power)", "Any SoapySDR radio, such as a bladeRF, Airspy or SDRplay. Needs soapy_power."),
        new("csv", "Recorded sweep (CSV file)", "Replays a hackrf_sweep or rtl_power CSV recording."),
        new("sim", "Simulated", "A made-up sweep following the simulated SDS200's activity. No hardware needed."),
    ];

    // ------------------------------------------------------------------ band plans

    /// <summary>The built-in United States plan, then any JSON plans in the program's and the user's band plan folders.</summary>
    public ObservableCollection<BandPlan> BandPlans { get; } = [];

    /// <summary>The plan that snaps found signals to channels, names them and offers the band presets.</summary>
    [ObservableProperty] private BandPlan _bandPlan;

    private readonly Dictionary<BandPlan, string> _planFiles = [];

    public ObservableCollection<BandPreset> Presets { get; } = [];

    partial void OnBandPlanChanged(BandPlan value)
    {
        if (value is null) return;
        Presets.Clear();
        foreach (var p in value.Presets) Presets.Add(p);
        Preset = MatchingPreset();
        var key = _planFiles.GetValueOrDefault(value, "");
        if (_s.BandPlan != key)
        {
            _s.BandPlan = key;
            _app.Save();
        }
    }

    private BandPreset? MatchingPreset() =>
        Presets.FirstOrDefault(p => p.StartHz == (long)Math.Round(StartMHz * 1e6) && p.StopHz == (long)Math.Round(StopMHz * 1e6));

    /// <summary>(Re)reads the band plan files and keeps the chosen one. Returns what couldn't be read, or "".</summary>
    private string LoadBandPlans()
    {
        var wanted = _planFiles.GetValueOrDefault(BandPlan, BandPlans.Count == 0 ? _s.BandPlan : "");
        var problems = new List<string>();
        var plans = new List<BandPlan>(ScannerMaster.Sdr.BandPlan.BuiltIn);
        _planFiles.Clear();
        // The United States plan is saved as "" (as before other plans were built in); the others by name.
        foreach (var p in plans.Skip(1)) _planFiles[p] = "builtin:" + p.Name;
        foreach (var folder in new[] { AppPaths.BundledBandPlanFolder, AppPaths.BandPlanFolder }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.GetFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var plan = ScannerMaster.Sdr.BandPlan.Load(file);
                    plans.Add(plan);
                    _planFiles[plan] = Path.GetFileNameWithoutExtension(file);
                }
                catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
                {
                    problems.Add(ex.Message);
                }
            }
        }
        BandPlans.Clear();
        foreach (var p in plans) BandPlans.Add(p);
        var chosen = plans.FirstOrDefault(p => wanted.Length > 0 && _planFiles.GetValueOrDefault(p) == wanted) ?? plans[0];
        if (chosen == BandPlan) OnBandPlanChanged(chosen);
        else BandPlan = chosen;
        return problems.Count == 0 ? "" : "Band plan not loaded: " + string.Join(" ", problems);
    }

    /// <summary>Opens the band plan folder (with a copy of the chosen plan to start from, the first time).</summary>
    [RelayCommand]
    private void EditBandPlans()
    {
        var folder = AppPaths.BandPlanFolder;
        string? created = null;
        try
        {
            Directory.CreateDirectory(folder);
            if (!Directory.EnumerateFiles(folder, "*.json").Any())
            {
                created = Path.Combine(folder, "My band plan.json");
                var from = BandPlan ?? ScannerMaster.Sdr.BandPlan.UnitedStates;
                File.WriteAllText(created, new BandPlan("My band plan", from.Segments, from.Presets, from.Channels).ToJson());
            }
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Status = $"Can't open {folder}: {ex.Message}";
            return;
        }
        var problems = LoadBandPlans();
        Status = (created is not null
            ? $"Wrote '{Path.GetFileName(created)}', a copy of the {(BandPlan ?? ScannerMaster.Sdr.BandPlan.UnitedStates).Name} plan, to {folder}. Edit it or add your own, then come back to this tab to load them."
            : $"Band plans are JSON files in {folder}. Changes load when you come back to this tab.") + (problems.Length > 0 ? " " + problems : "");
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTool), nameof(IsHackrf), nameof(IsRtl), nameof(HasDevicePicker), nameof(IsCsv), nameof(SourceHelp))]
    private SpectrumSourceChoice _source;

    public bool IsTool => Source.Key is "hackrf-native" or "hackrf" or "bladerf" or "rtl" or "rtl-native" or "soapy";
    public bool IsHackrf => Source.Key is "hackrf-native" or "hackrf";
    public bool IsRtl => Source.Key is "rtl" or "rtl-native";

    /// <summary>The RTL-SDR's frequency correction in parts per million.</summary>
    [ObservableProperty] private int _ppm;

    partial void OnPpmChanged(int value)
    {
        if (value is < -500 or > 500)
        {
            Ppm = Math.Clamp(value, -500, 500);
            return;
        }
        _s.RtlPpm = value;
        _app.Save();
    }

    // ------------------------------------------------------------------ device (HackRF, bladeRF)

    public static readonly DeviceChoice AnyDevice = new(null, "First one found");

    /// <summary>"First one found" and each radio of the chosen kind plugged in (from the last Refresh).</summary>
    public ObservableCollection<DeviceChoice> Devices { get; } = [];

    [ObservableProperty] private DeviceChoice? _device;

    public bool HasDevicePicker => Source.Key is "hackrf-native" or "bladerf" or "rtl-native";

    private string RadioName => Source.Key switch { "bladerf" => "bladeRF", "rtl-native" => "RTL-SDR", _ => "HackRF" };

    partial void OnSourceChanged(SpectrumSourceChoice value) => ResetDevices();

    /// <summary>Offers "First one found" plus the radio last used with this source.</summary>
    private void ResetDevices()
    {
        Devices.Clear();
        Devices.Add(AnyDevice);
        var saved = Source.Key switch { "hackrf-native" => _s.HackRfSerial, "bladerf" => _s.BladeRfSerial, "rtl-native" => _s.RtlSdrSerial, _ => "" };
        if (!string.IsNullOrWhiteSpace(saved)) Devices.Add(new DeviceChoice(saved, $"{RadioName} {saved.TrimStart('0')}"));
        Device = Devices[^1];
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        try
        {
            var folder = NullIfEmpty(ToolsFolder);
            var found = Source.Key switch
            {
                "bladerf" => BladeRfSweepSource.ListDevices(folder).Select(d => new DeviceChoice(d.Serial, d.ToString())).ToList(),
                "rtl-native" => ScannerMaster.Sdr.RtlSdr.RtlSdrDevice.ListDevices(folder).Select(d => new DeviceChoice(d.Serial.Length > 0 ? d.Serial : null, d.ToString())).ToList(),
                _ => HackRfSweepSource.ListDevices(folder).Select(d => new DeviceChoice(d.Serial, d.ToString())).ToList(),
            };
            var current = Device?.Serial;
            Devices.Clear();
            Devices.Add(AnyDevice);
            foreach (var d in found) Devices.Add(d);
            // The radio picked before stays chosen while it's unplugged, so a Refresh doesn't forget it.
            var missing = current is not null && !found.Any(d => d.Serial == current);
            if (missing) Devices.Add(new DeviceChoice(current, $"{RadioName} {current!.TrimStart('0')} (not plugged in)"));
            Device = Devices.FirstOrDefault(d => d.Serial is not null && d.Serial == current) ?? AnyDevice;
            Status = missing
                ? $"The {RadioName} you chose ({current!.TrimStart('0')}) isn't plugged in; it stays chosen. Plug it in, or choose another."
                : found.Count switch
            {
                0 => Source.Key == "bladerf"
                    ? "No bladeRF found. Plug it in and check its USB driver is installed (it comes with the bladeRF software)."
                    : $"No {RadioName} found. Plug it in and check its USB driver is installed (WinUSB, for example with Zadig).",
                1 => $"Found {found[0]}.",
                _ => $"Found {found.Count} {RadioName}s. Choose one, or leave \"{AnyDevice}\".",
            };
        }
        catch (Exception ex) when (ex is IOException)
        {
            Status = ex.Message;
        }
    }

    public bool IsCsv => Source.Key == "csv";
    public string SourceHelp => Source.Help;

    [ObservableProperty] private BandPreset? _preset;

    partial void OnPresetChanged(BandPreset? value)
    {
        if (value is null) return;
        SpectrumView = null;
        StartMHz = value.StartHz / 1e6;
        StopMHz = value.StopHz / 1e6;
    }

    [ObservableProperty] private double _startMHz;
    [ObservableProperty] private double _stopMHz;
    [ObservableProperty] private double _binKHz;
    [ObservableProperty] private int _lnaDb;
    [ObservableProperty] private int _vgaDb;
    [ObservableProperty] private bool _amp;
    [ObservableProperty] private double _thresholdDb;
    [ObservableProperty] private string _toolsFolder;
    [ObservableProperty] private string _csvFile;

    partial void OnThresholdDbChanged(double value)
    {
        if (Finder is { } f) f.Settings = f.Settings with { ThresholdDb = (float)value };
        if (_s.ThresholdDb != value)
        {
            _s.ThresholdDb = value;
            _app.Save();
        }
        // The list follows at once: signals whose peak isn't that far above the floor are hidden.
        ApplyFilter();
    }

    /// <summary>Signals found that the threshold now hides (their peak is less than it above the noise floor).</summary>
    [ObservableProperty] private int _belowThreshold;

    public string BelowThresholdText => BelowThreshold == 0 ? "" : $"{BelowThreshold} below threshold";

    partial void OnBelowThresholdChanged(int value) => OnPropertyChanged(nameof(BelowThresholdText));

    private bool HasNoise() => Finder is not null;

    /// <summary>Sets the threshold from the noise seen so far (about four times how far the noise wanders, 6 dB at least).</summary>
    [RelayCommand(CanExecute = nameof(HasNoise))]
    private void AutoThreshold()
    {
        if (Finder?.SuggestThreshold() is not { } t)
        {
            Status = "Sweep for a few seconds first, so there is noise to measure.";
            return;
        }
        ThresholdDb = t;
        Status = $"Threshold set to {t:0} dB from the noise seen so far.";
    }

    public IReadOnlyList<double> BinChoices { get; } = [2.5, 5, 6.25, 10, 12.5, 25, 50, 100, 250, 1000];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(RepeatCommand), nameof(OpenSweepCommand), nameof(DeleteSweepCommand)),
     NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isRunning;

    /// <summary>Neither sweeping nor repeating: the source and range can be changed.</summary>
    public bool IsIdle => !IsRunning && !IsRepeating;

    /// <summary>The running finder; the spectrum view draws from its grid.</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(AutoThresholdCommand))] private SignalFinder? _finder;

    [ObservableProperty] private string _status = "Choose a source and a range, then Start.";
    [ObservableProperty] private string _summary = "";

    /// <summary>Shown while the sweep looks like an overloaded receiver; empty otherwise.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasOverload))] private string _overloadWarning = "";
    public bool HasOverload => OverloadWarning.Length > 0;

    /// <summary>The user's own channels, ticked on the spectrum's frequency axis.</summary>
    [ObservableProperty] private IReadOnlyList<NamedChannel> _knownChannels = [];

    /// <summary>The zoomed part of the spectrum (null for the whole sweep).</summary>
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SweepViewCommand))] private FrequencyWindow? _spectrumView;

    private bool _restartAfterStop;

    /// <summary>Makes the zoomed part of the spectrum the new sweep range, restarting the sweep if one is running.</summary>
    [RelayCommand(CanExecute = nameof(CanSweepView))]
    private void SweepView()
    {
        if (SpectrumView is not { } v) return;
        StartMHz = Math.Round(v.StartHz / 1e6, 4);
        StopMHz = Math.Round(v.StopHz / 1e6, 4);
        Preset = MatchingPreset();
        SpectrumView = null;
        if (IsRunning)
        {
            _restartAfterStop = true;
            _cts?.Cancel();
        }
        else Start();
    }

    private bool CanSweepView() => SpectrumView is not null && !IsRepeating;

    // ------------------------------------------------------------------ found signals

    private readonly List<CandidateRow> _all = [];
    public ObservableCollection<CandidateRow> Candidates { get; } = [];

    [ObservableProperty] private bool _newOnly;
    [ObservableProperty] private bool _hideIgnored = true;
    partial void OnNewOnlyChanged(bool value) => ApplyFilter();

    // ------------------------------------------------------------------ continuous signals and trunked systems

    public const string ShowAll = "All signals";
    public const string ShowContinuous = "Continuous only";
    public const string ShowControl = "Likely control channels";

    /// <summary>What the grid shows: everything, the continuous signals, the likely control channels, or one possible system.</summary>
    public ObservableCollection<string> ShowChoices { get; } = [ShowAll, ShowContinuous, ShowControl];
    [ObservableProperty] private string? _show = ShowAll;
    private bool _updatingShow;
    partial void OnShowChanged(string? value)
    {
        if (!_updatingShow) ApplyFilter();
    }

    /// <summary>The possible trunked systems found ("System 1 (800 MHz): control 851.0125, 3 other channels · …"), or "".</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSystems))] private string _systemsSummary = "";
    public bool HasSystems => SystemsSummary.Length > 0;

    private IReadOnlyList<TrunkedSystem> _systems = [];

    /// <summary>Works out the likely control channels and the systems around them for the rows shown now.</summary>
    private void UpdateSystems()
    {
        var binHz = CurrentRange?.BinHz ?? 5_000;
        _systems = ContinuousSignals.FindSystems(_all.Select(r => r.Info).ToList(), binHz);
        var byHz = new Dictionary<long, string>();
        foreach (var sys in _systems)
        {
            // Matched in RadioReference: "System 1 = County P25".
            var label = MatchOf(sys) is { } m ? $"{sys.Name} = {m.System.Name}" : sys.Name;
            foreach (var hz in sys.VoiceHz) byHz[hz] = label;
            foreach (var hz in sys.ControlHz) byHz[hz] = $"{label} control";
        }
        foreach (var r in _all) r.System = byHz.GetValueOrDefault(r.ChannelHz, "");
        SystemsSummary = _systems.Count == 0 ? ""
            : $"Possible trunked system{(_systems.Count == 1 ? "" : "s")}: {string.Join(" · ", _systems.Select(x => x.Describe() + (MatchOf(x) is { } m ? $" = {m.System.Name} ({m.TypeName}), {m.SiteName}" : "")))}";

        // Offer each system under Show; rebuild only when they change, so an open list isn't disturbed every second.
        var names = _systems.Select(x => x.ToString()).ToList();
        if (!ShowChoices.Skip(3).SequenceEqual(names))
        {
            var keep = Show ?? ShowAll;
            _updatingShow = true;
            try
            {
                while (ShowChoices.Count > 3) ShowChoices.RemoveAt(3);
                foreach (var n in names) ShowChoices.Add(n);
                // A system renumbered or gone: keep showing its number if there is one, else everything.
                var number = keep.StartsWith("System ", StringComparison.Ordinal) ? keep.Split(':')[0] : null;
                Show = ShowChoices.FirstOrDefault(c => c == keep) ?? ShowChoices.FirstOrDefault(c => number is not null && c.Split(':')[0] == number) ?? ShowAll;
            }
            finally
            {
                _updatingShow = false;
            }
        }
    }

    /// <summary>The system to act on: the one chosen under Show, else the selected signal's.</summary>
    private TrunkedSystem? ChosenSystem() =>
        _systems.FirstOrDefault(x => x.ToString() == Show)
        ?? (SelectedCandidate is { System.Length: > 0 } r ? _systems.FirstOrDefault(x => x.Contains(r.ChannelHz)) : null);

    /// <summary>The system's rows, its control channel(s) first.</summary>
    private List<CandidateRow> SystemRows(TrunkedSystem sys) =>
        [.. sys.ControlHz.Concat(sys.VoiceHz).Select(hz => _all.FirstOrDefault(r => r.ChannelHz == hz)).OfType<CandidateRow>()];

    /// <summary>
    /// Adds a possible trunked system to the chosen frequency list as conventional channels: its control channel(s)
    /// marked Avoid (data, nothing to listen to) and the channels that come and go, so a scanner without trunking
    /// can still hear the traffic.
    /// </summary>
    [RelayCommand]
    private void AddSystemToList()
    {
        if (ChosenSystem() is not { } sys)
        {
            Status = "Choose a system under Show, or select one of its signals, first.";
            return;
        }
        var department = MatchOf(sys) is { } match ? Clip(match.System.Name, 32) : $"{sys.Name} ({sys.Band})";
        var entries = SystemRows(sys).Select(r =>
        {
            var control = sys.ControlHz.Contains(r.ChannelHz);
            return new FrequencyEntry
            {
                System = "Signal finder",
                Department = department,
                Name = control ? $"{sys.Name} control {r.Frequency}" : string.IsNullOrWhiteSpace(r.Name) ? r.Info.SuggestedName : r.Name.Trim(),
                Kind = EntryKind.Conventional,
                FrequencyHz = r.ChannelHz,
                Modulation = "AUTO",
                Service = r.Info.Service,
                Tone = r.Tone,
                Avoid = control,
                Notes = (control ? "Likely trunking control channel" : $"Possible voice channel of {sys.Name}") +
                        $"; found {r.Info.FirstSeen:yyyy-MM-dd HH:mm}, {r.Info.Duty:P0} busy" + (r.Heard.Length > 0 ? $"; scanner: {r.Heard}" : ""),
            };
        }).ToList();
        var list = _main.FrequencyLists.AddEntries(AddTarget as SavedList, $"Signal finder {sys.Name} {DateTime.Now:yyyy-MM-dd HH-mm}", entries);
        RefreshTargets();
        AddTarget = list;
        RefreshCandidates();
        Status = $"Added {sys.Name} to '{list.Name}': {sys.ControlHz.Count} control channel{(sys.ControlHz.Count == 1 ? "" : "s")} (set to avoid) and " +
                 $"{sys.VoiceHz.Count} other channel{(sys.VoiceHz.Count == 1 ? "" : "s")}, as conventional channels. To follow the system itself, use Write system to card.";
    }

    /// <summary>
    /// Writes a possible trunked system to a scanner's SD card as a new favorites list (one site, ID Search on). When it
    /// matches a RadioReference system (looked up now if the account is set up), the real name, type, all the site's
    /// frequencies and, if wanted, the talkgroups are written.
    /// </summary>
    [RelayCommand]
    private async Task WriteSystemToCard()
    {
        if (ChosenSystem() is not { } sys)
        {
            Status = "Choose a system under Show, or select one of its signals, first.";
            return;
        }
        var cards = ScannerCard.FindAll();
        if (cards.Count == 0)
        {
            Status = "No scanner card found. Set the scanner's USB mode to Mass Storage (or put its microSD card in a card reader), then try again.";
            return;
        }
        var rows = SystemRows(sys);
        var match = MatchOf(sys);
        var lookupNote = "";
        if (match is null && RadioReferenceReady && !IsLookingUp)
        {
            Status = $"Looking {sys.Name} up in RadioReference...";
            (match, lookupNote) = await MatchOneSystemAsync(sys);
        }

        var heardDigital = rows.Any(r => r.Digital || r.Heard.Contains("P25", StringComparison.OrdinalIgnoreCase) || r.Tone.StartsWith("NAC", StringComparison.Ordinal)
                                         || r.Classified.StartsWith("P25", StringComparison.Ordinal));
        var heardMotorola = rows.Any(r => r.Classified.Contains("Motorola", StringComparison.Ordinal));
        var frequencies = match?.SiteHz.ToList() ?? rows.Select(r => r.ChannelHz).ToList();
        var mhz = TrunkedSystem.Mhz(sys.ControlHz[0]);
        var guessedType = heardMotorola ? "Motorola" : heardDigital ? "P25Standard" : sys.ControlHz[0] >= 806_000_000 ? "Motorola" : "P25Standard";
        var typesOnCards = cards.SelectMany(TypesOn).ToList();
        var writeTalkgroups = match is not null && _app.RadioReference.WriteTalkgroups;
        var dialog = match is { } m
            ? new Views.WriteSystemDialog(cards, RadioReferenceLookup.CardType(m.TypeName, ScannerCard.CommonTrunkTypes.Concat(typesOnCards)),
                Clip(m.System.Name, 32), Clip(m.System.Name, 32),
                $"{sys.Name} is {m.System.Name} ({m.TypeName}) in RadioReference: {m.SiteName}. {m.Matched} of the {m.Found} frequencies found are the site's. " +
                $"All {m.SiteHz.Count} of its frequencies{(writeTalkgroups ? " and the system's talkgroups" : "")} go into a new favorites list.")
            : new Views.WriteSystemDialog(cards, guessedType, $"Found {mhz}", $"{sys.Band} {mhz}",
                $"{sys.Name}: control channel {string.Join(", ", sys.ControlHz.Select(TrunkedSystem.Mhz))} MHz and {sys.VoiceHz.Count} other " +
                $"channel{(sys.VoiceHz.Count == 1 ? "" : "s")} become one site's frequencies in a new favorites list." + lookupNote);
        Status = lookupNote.Length > 0 ? lookupNote.Trim() : Status;
        if (dialog.ShowDialog() != true || dialog.Card is not { } card) return;

        IReadOnlyList<TrunkTalkgroup>? talkgroups = null;
        var talkgroupNote = "";
        if (writeTalkgroups && match is not null)
        {
            Status = $"Getting the talkgroups of {match.System.Name} from RadioReference...";
            (talkgroups, talkgroupNote) = await TalkgroupsForCardAsync(match.System.Sid);
        }
        try
        {
            var siteName = match?.SiteName ?? "Found by Signal finder";
            var (file, backup, written) = card.WriteTrunkedSystem(dialog.ListName, dialog.SystemName, dialog.SystemType, siteName, frequencies, talkgroups);
            var bandPlanNote = dialog.SystemType == "Motorola" && sys.ControlHz[0] < 806_000_000
                ? " A Motorola system below 800 MHz also needs its band plan, which isn't written: add it on the scanner or in Sentinel."
                : "";
            if (talkgroups is { Count: > 0 } && written == 0)
                talkgroupNote = " The talkgroups weren't written: the card has no talkgroup to copy the layout from.";
            Status = $"Wrote {dialog.SystemName} ({frequencies.Count} frequencies{(written > 0 ? $", {written} talkgroups" : "")}, {dialog.SystemType}) to {card.Root} as {file}. " +
                     $"Backup: {backup}. Switch the scanner out of Mass Storage mode; it loads the new list on restart." + bandPlanNote + talkgroupNote;
            AppLog.Info($"Signal finder: wrote {dialog.SystemName} ({dialog.SystemType}, {string.Join(",", frequencies)}, {written} talkgroups" +
                        $"{(match is not null ? $", RadioReference sid {match.System.Sid} site {match.Site.SiteId}" : "")}) to card {card.Root} as {file}; backup {backup}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Status = $"Not written: {ex.Message}";
        }

        static IReadOnlyList<string> TypesOn(ScannerCard c)
        {
            try
            {
                return c.TrunkTypesOnCard();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd();

    private bool Wanted(CandidateRow r) => Show switch
    {
        null or ShowAll => true,
        ShowContinuous => ContinuousSignals.IsContinuous(r.Info),
        ShowControl => r.System.EndsWith(" control", StringComparison.Ordinal),
        _ => _systems.FirstOrDefault(x => x.ToString() == Show) is { } sys && sys.Contains(r.ChannelHz),
    };
    partial void OnHideIgnoredChanged(bool value) => ApplyFilter();

    [ObservableProperty] private CandidateRow? _selectedCandidate;

    /// <summary>Where Add to list puts signals: a saved list, or null for a new one.</summary>
    public ObservableCollection<object> AddTargets { get; } = [];
    public const string NewListChoice = "(a new list)";
    [ObservableProperty] private object? _addTarget;

    /// <summary>Called when the tab is shown: refreshes the lists offered by Add to list.</summary>
    public void RefreshTargets()
    {
        var current = AddTarget;
        AddTargets.Clear();
        AddTargets.Add(NewListChoice);
        foreach (var l in _main.FrequencyLists.Lists) AddTargets.Add(l);
        AddTarget = current is not null && AddTargets.Contains(current) ? current : NewListChoice;
        if (ListenScanner is null || !Scanners.Contains(ListenScanner))
            ListenScanner = Scanners.FirstOrDefault(s => s.Name == _s.ListenScanner) ?? Scanners.FirstOrDefault(s => s.IsConnected) ?? Scanners.FirstOrDefault();
        _known = _main.FrequencyLists.KnownFrequencies();
        KnownChannels = _main.FrequencyLists.KnownChannels();
        if (!IsRunning)
        {
            var problems = LoadBandPlans();
            if (problems.Length > 0) Status = problems;
        }
    }

    private CandidateStatus StatusOf(long hz) => IsIgnored(hz) ? CandidateStatus.Ignored : IsKnown(hz) ? CandidateStatus.Known : CandidateStatus.New;

    private bool IsKnown(long hz)
    {
        var known = _known;
        var i = Array.BinarySearch(known, hz - 3_000);
        if (i < 0) i = ~i;
        return i < known.Length && known[i] <= hz + 3_000;
    }

    private bool IsIgnored(long hz) => _ignored.Any(x => Math.Abs(x - hz) <= 3_000);
    private long[] _ignored = [];

    // ------------------------------------------------------------------ start / stop

    private bool CanStart() => !IsRunning && !IsRepeating && !IsSdrListening;

    /// <summary>Set by the view: the first box whose text isn't a valid value, or null.</summary>
    public Func<string?>? FindInputError { get; set; }

    private static readonly HashSet<string> SavedFields =
        [nameof(Source), nameof(StartMHz), nameof(StopMHz), nameof(BinKHz), nameof(LnaDb), nameof(VgaDb), nameof(Amp), nameof(ToolsFolder), nameof(CsvFile), nameof(Device)];
    private DispatcherTimer? _saveSoon;

    /// <summary>The source, range, bin and gains are saved a moment after they change, not only on Start.</summary>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is null || !SavedFields.Contains(e.PropertyName) || _refresh is null || !_refresh.Dispatcher.CheckAccess()) return;
        _saveSoon ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _saveSoon!.Stop();
            SaveSettings();
        }, _refresh.Dispatcher);
        _saveSoon.Stop();
        _saveSoon.Start();
    }

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (FindInputError?.Invoke() is { } inputError)
        {
            Status = inputError;
            return;
        }
        if (IsSdrListening)
        {
            // A repeat run is due: the sweep needs the SDR, so listening stops first.
            _ = StopListeningThenStartAsync();
            return;
        }
        if (!TryBuildSweep(out var sweep, out var error))
        {
            Status = error;
            return;
        }
        ISpectrumSource source;
        try
        {
            source = CreateSource();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            Status = ex.Message;
            return;
        }
        SaveSettings();
        RefreshTargets();
        _ignored = [.. _s.IgnoredHz];

        // Keep what was edited in a sweep being looked at, then start a new one in the store.
        SaveRows(null);
        Reviewing = null;
        _sweepId = null;
        _running = (source.Name, sweep);
        BeginSavedSweep();

        var finder = new SignalFinder(sweep, new FinderSettings((float)ThresholdDb), BandPlan) { IsKnown = IsKnown, IsIgnored = IsIgnored };
        Finder = finder;
        (_rateAt, _rateHz, _mhzPerSecond) = (default, 0, 0);
        _all.Clear();
        Candidates.Clear();
        ResetComparison();
        _alerts.NewSweep();
        OverloadWarning = "";
        IsRunning = true;
        RefreshCompareTargets();
        Status = $"Sweeping {sweep.StartHz / 1e6:0.###}-{sweep.StopHz / 1e6:0.###} MHz with {source.Name}…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var ui = Dispatcher.CurrentDispatcher;
        _refresh.Start();
        _ = Task.Run(async () =>
        {
            string? failure = null;
            try
            {
                // Classify can pause the sweep to borrow the SDR: the source is stopped (closing the radio),
                // and started again with the same finder when the capture is done.
                while (true)
                {
                    using var pass = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _passCts = pass;
                    try
                    {
                        await foreach (var row in source.ReadAsync(sweep, pass.Token).ConfigureAwait(false)) finder.Process(row);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    if (ct.IsCancellationRequested || _pause is not { } pause) break;
                    pause.Released.TrySetResult();
                    await pause.Resume.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                failure = ex.Message;
                AppLog.Warn($"Signal finder: {ex.Message}");
            }
            await ui.InvokeAsync(() =>
            {
                if (Finder != finder) return;
                IsRunning = false;
                _refresh.Stop();
                RefreshCandidates();
                FinishSweep();
                Status = failure ?? (ct.IsCancellationRequested ? "Stopped." : "The sweep ended.");
                if (_inScheduledRun)
                {
                    _inScheduledRun = false;
                    RunEnded(failure);
                }
                if (_restartAfterStop)
                {
                    _restartAfterStop = false;
                    Start();
                }
            });
        }, CancellationToken.None);
    }

    private async Task StopListeningThenStartAsync()
    {
        await _sdrGate.WaitAsync();
        try { await EndSdrListeningAsync(); }
        finally { _sdrGate.Release(); }
        Start();
    }

    private bool CanStop() => IsRunning || IsRepeating;

    /// <summary>Stops the sweep, and the repeating if it's on.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (IsRepeating) EndRepeating();
        _cts?.Cancel();
    }

    private bool TryBuildSweep(out SweepSettings sweep, out string error)
    {
        sweep = null!;
        var start = (long)Math.Round(StartMHz * 1e6);
        var stop = (long)Math.Round(StopMHz * 1e6);
        var bin = BinKHz * 1000;
        if (stop <= start) { error = "The stop frequency must be above the start."; return false; }
        if (bin < 1_000 || bin > 5_000_000) { error = "Choose a bin width between 1 kHz and 5 MHz."; return false; }
        if (IsHackrf && (start < 1_000_000 || stop > 6_000_000_000)) { error = "A HackRF sweeps 1 MHz to 6 GHz."; return false; }
        if (Source.Key == "rtl" && (start < 24_000_000 || stop > 1_766_000_000)) { error = "rtl_power covers about 24 to 1766 MHz."; return false; }
        if (Source.Key == "rtl-native" && (start < 500_000 || stop > 1_766_000_000)) { error = "An RTL-SDR covers about 24 to 1766 MHz, and 0.5 to 24 MHz with direct sampling."; return false; }
        if (Source.Key == "rtl-native" && bin > 300_000) { error = "An RTL-SDR makes bins up to 300 kHz wide."; return false; }
        var bins = (stop - start) / bin;
        if (bins > SpectrumGrid.MaxBins && Source.Key != "csv")
        {
            error = $"That's {bins:N0} bins; the finder holds up to {SpectrumGrid.MaxBins:N0}. Use a wider bin or a narrower range.";
            return false;
        }
        sweep = new SweepSettings(start, stop, bin, LnaDb, VgaDb, Amp, IsRtl ? Ppm : 0);
        error = "";
        return true;
    }

    private ISpectrumSource CreateSource() => Source.Key switch
    {
        "hackrf-native" => new HackRfSweepSource(Device?.Serial, NullIfEmpty(ToolsFolder)),
        "bladerf" => new BladeRfSweepSource(Device?.Serial, NullIfEmpty(ToolsFolder)),
        "hackrf" => new SweepToolSource(SweepTool.HackrfSweep, NullIfEmpty(ToolsFolder)),
        "rtl" => new SweepToolSource(SweepTool.RtlPower, NullIfEmpty(ToolsFolder)),
        "rtl-native" => new ScannerMaster.Sdr.RtlSdr.RtlSdrSweepSource(Device?.Serial, NullIfEmpty(ToolsFolder)),
        "soapy" => new SweepToolSource(SweepTool.SoapyPower, NullIfEmpty(ToolsFolder)),
        "csv" => File.Exists(CsvFile) ? new CsvFileSource(CsvFile) : throw new IOException("Choose a sweep CSV file first."),
        _ => Simulated(),
    };

    private SimulatedSpectrumSource Simulated()
    {
        _simulated = NewSimulatedScanner();
        return new SimulatedSpectrumSource(_simulated);
    }

    /// <summary>The simulated scanner behind the latest simulated sweep, so a simulated capture hears the same timetable.</summary>
    private SimulatedScanner? _simulated;

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private void SaveSettings()
    {
        _s.Source = Source.Key;
        _s.StartMHz = StartMHz;
        _s.StopMHz = StopMHz;
        _s.BinKHz = BinKHz;
        _s.LnaDb = LnaDb;
        _s.VgaDb = VgaDb;
        _s.Amp = Amp;
        _s.ThresholdDb = ThresholdDb;
        _s.ToolsFolder = ToolsFolder;
        _s.CsvFile = CsvFile;
        if (Source.Key == "hackrf-native") _s.HackRfSerial = Device?.Serial ?? "";
        if (Source.Key == "bladerf") _s.BladeRfSerial = Device?.Serial ?? "";
        if (Source.Key == "rtl-native") _s.RtlSdrSerial = Device?.Serial ?? "";
        _app.Save();
    }

    // ------------------------------------------------------------------ repeat (scheduled sweeps)

    /// <summary>Repeat: minutes each run lasts, and minutes from one run's start to the next.</summary>
    [ObservableProperty] private int _runMinutes;
    [ObservableProperty] private int _everyMinutes;

    /// <summary>Repeat only between these times of day; both empty for any time.</summary>
    [ObservableProperty] private string _repeatFrom;
    [ObservableProperty] private string _repeatTo;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsIdle)),
     NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand), nameof(RepeatCommand), nameof(SweepViewCommand))]
    private bool _isRepeating;

    /// <summary>When the current run ends or the next one starts.</summary>
    [ObservableProperty] private string _nextRunText = "";

    /// <summary>One line per run, newest first: when, how many signals, and what changed since the run before.</summary>
    public ObservableCollection<string> RepeatRuns { get; } = [];
    [ObservableProperty] private string? _selectedRun;

    private readonly DispatcherTimer _scheduleTimer;
    private SweepSchedule? _schedule;
    private bool _inScheduledRun;
    private int _runNumber;
    private DateTime _nextRun, _runStarted, _runStopAt;
    private long? _previousRunId;

    private bool TryBuildSchedule(out SweepSchedule schedule, out string error)
    {
        schedule = null!;
        if (!SweepSchedule.TryParseTime(RepeatFrom, out var from) || !SweepSchedule.TryParseTime(RepeatTo, out var to))
        {
            error = "Write the times of day like 22:00, or leave them empty.";
            return false;
        }
        var s = new SweepSchedule(TimeSpan.FromMinutes(RunMinutes), TimeSpan.FromMinutes(EveryMinutes), from, to);
        if (s.Problem() is { } problem)
        {
            error = problem;
            return false;
        }
        schedule = s;
        error = "";
        return true;
    }

    /// <summary>Sweeps the range again and again on the schedule, comparing each run with the one before.</summary>
    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Repeat()
    {
        if (FindInputError?.Invoke() is { } inputError)
        {
            Status = inputError;
            return;
        }
        if (!TryBuildSchedule(out var schedule, out var error) || !TryBuildSweep(out _, out error))
        {
            Status = error;
            return;
        }
        _s.RepeatRunMinutes = RunMinutes;
        _s.RepeatEveryMinutes = EveryMinutes;
        _s.RepeatFrom = RepeatFrom.Trim();
        _s.RepeatTo = RepeatTo.Trim();
        _app.Save();
        _schedule = schedule;
        _runNumber = 0;
        _previousRunId = null;
        _inScheduledRun = false;
        RepeatRuns.Clear();
        SelectedRun = null;
        _nextRun = schedule.NextStart(null, DateTime.Now);
        IsRepeating = true;
        _scheduleTimer.Start();
        ScheduleTick();
        if (!IsRunning) Status = $"Repeating: the first run starts {When(_nextRun)}.";
    }

    private void EndRepeating()
    {
        IsRepeating = false;
        _scheduleTimer.Stop();
        NextRunText = "";
        Status = $"Stopped repeating after {_runNumber} run{(_runNumber == 1 ? "" : "s")}.";
    }

    private void ScheduleTick()
    {
        if (!IsRepeating || _schedule is not { } schedule) return;
        var now = DateTime.Now;
        if (_inScheduledRun)
        {
            if (IsRunning && now >= _runStopAt)
            {
                NextRunText = $"Run {_runNumber}: saving…";
                _cts?.Cancel();
            }
            else NextRunText = $"Run {_runNumber} sweeps until {_runStopAt:HH:mm:ss}";
            return;
        }
        if (IsRunning) return;
        if (now >= _nextRun) StartRun(schedule, now);
        else NextRunText = $"Next run {When(_nextRun)}";
    }

    private static string When(DateTime t) =>
        t <= DateTime.Now.AddSeconds(1) ? "now" : t.Date == DateTime.Today ? $"at {t:HH:mm:ss}" : $"at {t:ddd HH:mm}";

    private void StartRun(SweepSchedule schedule, DateTime now)
    {
        _runNumber++;
        Start();
        _runStarted = now;
        if (!IsRunning)
        {
            AddRunLine($"{now:HH:mm} run {_runNumber}: didn't start ({Status})");
            _nextRun = schedule.NextStart(now, now);
            NextRunText = $"Next run {When(_nextRun)}";
            return;
        }
        _inScheduledRun = true;
        _runStopAt = schedule.StopAt(now);

        // Show the changes as they come: against the run before, or for the first run the latest saved sweep of this range.
        var range = CurrentRange;
        var against = _previousRunId is { } id
            ? CompareTargets.FirstOrDefault(x => x.Id == id)
            : CompareTargets.FirstOrDefault(x => range is { } r && x.StartHz == r.StartHz && x.StopHz == r.StopHz);
        if (against is not null)
        {
            CompareWith = against;
            Compare();
        }
        NextRunText = $"Run {_runNumber} sweeps until {_runStopAt:HH:mm:ss}";
        Status = $"Repeating: run {_runNumber} sweeps until {_runStopAt:HH:mm}" +
                 (against is not null ? $", marking what changed since the sweep of {against.Started:yyyy-MM-dd HH:mm}." : ".");
    }

    /// <summary>After a scheduled run: logs what it found and changed, and works out when the next one starts.</summary>
    private void RunEnded(string? failure)
    {
        var ended = DateTime.Now;
        var line = $"{_runStarted:HH:mm}-{ended:HH:mm} run {_runNumber}: {_all.Count} signal{(_all.Count == 1 ? "" : "s")}";
        if (_all.Count == 0) line += " (nothing found, not saved)";
        else if (Comparing is { } c && _lastComparison is { } r)
            line += $" · {r.Count(ChangeKind.New)} new, {r.Count(ChangeKind.Gone)} gone, {r.Count(ChangeKind.Changed)} changed since {c.Started:HH:mm}";
        if (failure is not null) line += $" · {failure}";
        AddRunLine(line);
        RunChangeAlert();
        if (_sweepId is { } id) _previousRunId = id;
        if (!IsRepeating || _schedule is not { } schedule) return;
        _nextRun = schedule.NextStart(_runStarted, ended);
        NextRunText = $"Next run {When(_nextRun)}";
        Status = $"Repeating: {line}. Next run {When(_nextRun)}.";
    }

    private void AddRunLine(string line)
    {
        RepeatRuns.Insert(0, line);
        while (RepeatRuns.Count > 500) RepeatRuns.RemoveAt(RepeatRuns.Count - 1);
        SelectedRun = line;
    }

    // ------------------------------------------------------------------ alerts

    /// <summary>Alert on new signals (not in a list, not ignored) and on continuous ones that go quiet.</summary>
    [ObservableProperty] private bool _alertNew;
    [ObservableProperty] private bool _alertGone;
    [ObservableProperty] private bool _alertSound;
    [ObservableProperty] private double _alertMinSnrDb;

    /// <summary>Band names to alert on, comma separated; empty for all.</summary>
    [ObservableProperty] private string _alertBands;

    /// <summary>Every alert, newest first.</summary>
    public ObservableCollection<string> AlertLog { get; } = [];
    [ObservableProperty] private string? _selectedAlert;

    private readonly AlertNotifier _notifier;
    private readonly SignalAlerts _alerts = new();
    private readonly List<SignalAlert> _pendingAlerts = [];
    private DateTime _lastNotified;

    /// <summary>The shortest time between two notifications; alerts in between are gathered into the next one.</summary>
    private static readonly TimeSpan NotifyEvery = TimeSpan.FromSeconds(15);

    partial void OnAlertNewChanged(bool value) => AlertSettingsChanged(value);
    partial void OnAlertGoneChanged(bool value) => AlertSettingsChanged(value);
    partial void OnAlertSoundChanged(bool value) => AlertSettingsChanged(false);
    partial void OnAlertMinSnrDbChanged(double value) => AlertSettingsChanged(false);
    partial void OnAlertBandsChanged(string value) => AlertSettingsChanged(false);

    private AlertRules AlertRulesNow() =>
        new(AlertNew, AlertGone, AlertMinSnrDb, AlertRules.ParseBands(AlertBands));

    private void AlertSettingsChanged(bool switchedOn)
    {
        _s.AlertNew = AlertNew;
        _s.AlertGone = AlertGone;
        _s.AlertSound = AlertSound;
        _s.AlertMinSnrDb = AlertMinSnrDb;
        _s.AlertBands = AlertBands;
        _app.Save();
        _notifier.Want(nameof(SignalFinderViewModel), AlertNew || AlertGone);
        _alerts.Rules = AlertRulesNow();
        // Switched on mid-sweep: what's already found isn't news.
        if (switchedOn && Finder is { } f && IsRunning)
        {
            DateTime? last;
            lock (f.SyncRoot) last = f.LastRowTime;
            _alerts.Check(f.Snapshot(), last ?? DateTime.Now);
        }
    }

    private void CheckAlerts(IReadOnlyList<CandidateInfo> snapshot, DateTime now)
    {
        foreach (var a in _alerts.Check(snapshot, now))
        {
            _pendingAlerts.Add(a);
            AddAlertLine(a.ToString());
        }
        if (_pendingAlerts.Count > 0 && DateTime.UtcNow - _lastNotified >= NotifyEvery)
        {
            var (title, text) = SignalAlerts.Describe(_pendingAlerts);
            _pendingAlerts.Clear();
            Notify(title, text);
        }
    }

    /// <summary>After a scheduled run: one alert for what's new or gone since the run before (within the alert rules).</summary>
    private void RunChangeAlert()
    {
        if (!(AlertNew || AlertGone) || Comparing is not { } other || _lastComparison is not { } result) return;
        var rules = _alerts.Rules;
        var news = AlertNew ? result.Changes.Where(c => c.Kind == ChangeKind.New && c.After is { } x && rules.Watches(x.Info)).ToList() : [];
        var gone = AlertGone ? result.Changes.Where(c => c.Kind == ChangeKind.Gone && c.Before is { } x && rules.Watches(x.Info)).ToList() : [];
        if (news.Count + gone.Count == 0) return;
        string List(List<SignalChange> l) => string.Join(", ", l.Take(5).Select(c => TrunkedSystem.Mhz(c.ChannelHz))) + (l.Count > 5 ? $" and {l.Count - 5} more" : "") + " MHz";
        var parts = new List<string>();
        if (news.Count > 0) parts.Add($"{news.Count} new: {List(news)}");
        if (gone.Count > 0) parts.Add($"{gone.Count} gone: {List(gone)}");
        var text = $"Since the sweep of {other.Started:HH:mm}: {string.Join(". ", parts)}.";
        AddAlertLine($"{DateTime.Now:HH:mm:ss} run {_runNumber}: {string.Join(", ", parts)}");
        _pendingAlerts.Clear();
        Notify($"Repeat run {_runNumber}: signals changed", text);
    }

    private void Notify(string title, string text)
    {
        _lastNotified = DateTime.UtcNow;
        _notifier.Show(title, text, AlertSound, ShowTab);
    }

    private void AddAlertLine(string line)
    {
        AlertLog.Insert(0, line);
        while (AlertLog.Count > 500) AlertLog.RemoveAt(AlertLog.Count - 1);
        SelectedAlert = line;
    }

    /// <summary>Forgets which signals were already announced, so they can alert again.</summary>
    [RelayCommand]
    private void ResetAlerts()
    {
        _alerts.Forget();
        _pendingAlerts.Clear();
        AlertLog.Clear();
        SelectedAlert = null;
        Status = "Alerts reset: every new signal can alert again.";
    }

    /// <summary>Brings the window to the front on this tab (a notification was clicked).</summary>
    private void ShowTab()
    {
        if (Application.Current?.MainWindow is { } w)
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }
        _main.SelectedTab = this;
    }

    // ------------------------------------------------------------------ the grid

    private void RefreshCandidates()
    {
        if (Finder is not { } f)
        {
            // A saved sweep: only the Known/New/Ignored marks can change.
            foreach (var r in _all) r.Info = r.Info with { Status = StatusOf(r.ChannelHz) };
            ApplyFilter();
            UpdateSelectedActivity();
            return;
        }
        var snapshot = f.Snapshot();
        var byHz = _all.ToDictionary(r => r.ChannelHz);
        var fresh = new List<CandidateRow>(snapshot.Count);
        foreach (var info in snapshot)
        {
            if (byHz.TryGetValue(info.ChannelHz, out var row)) row.Info = info;
            else row = new CandidateRow(info);
            fresh.Add(row);
        }
        _all.Clear();
        _all.AddRange(fresh);
        DateTime? first, last;
        lock (f.SyncRoot) (first, last) = (f.FirstRowTime, f.LastRowTime);
        SetActivityRange(first ?? DateTime.Now, last ?? DateTime.Now);
        ApplyFilter();
        var span = f.Sweep.SpanHz / 1e6;
        var now = DateTime.UtcNow;
        double hz;
        lock (f.SyncRoot) hz = f.HzProcessed;
        if (_rateAt != default && now > _rateAt) _mhzPerSecond = 0.7 * _mhzPerSecond + 0.3 * ((hz - _rateHz) / 1e6 / (now - _rateAt).TotalSeconds);
        (_rateAt, _rateHz) = (now, hz);
        var rate = !IsRunning ? "" : _mhzPerSecond >= 1000 ? $" · {_mhzPerSecond / 1000:0.0} GHz/s" : $" · {_mhzPerSecond:0} MHz/s";
        Summary = $"{snapshot.Count} signals ({snapshot.Count(c => c.Status == CandidateStatus.New)} new, {snapshot.Count(c => c.IsOn)} on now) · " +
                  $"{f.RowsProcessed:N0} rows over {span:0.###} MHz{rate}";
        UpdateSelectedActivity();
        if (IsRunning)
        {
            OverloadWarning = f.Overload?.Message ?? "";
            if (++_saveTick % 10 == 0) SaveRows(null);
            if (AlertNew || AlertGone) CheckAlerts(snapshot, last ?? DateTime.Now);
        }
    }

    // ------------------------------------------------------------------ saved sweeps (signals.db)

    private SignalStore? _store;
    private bool _storeFailed;
    private long? _sweepId;   // the sweep the rows in the grid belong to
    private (string Source, SweepSettings Range)? _running;   // what the running sweep is, to start a new saved one on Clear

    /// <summary>Starts a new sweep in the store for what is running now; the grid's rows are saved to it from here on.</summary>
    private void BeginSavedSweep()
    {
        _sweepId = null;
        _saveTick = 0;
        if (_running is not { } run) return;
        try
        {
            _sweepId = Store?.BeginSweep(DateTime.Now, run.Source, run.Range, BandPlan.Name);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            StoreProblem("save the sweep", ex);
        }
    }
    private int _saveTick;

    /// <summary>Why sweeps can't be saved (signals.db), shown as a banner; empty when all is well.</summary>
    [ObservableProperty] private string _storeWarning = "";

    private void StoreProblem(string what, Exception ex)
    {
        AppLog.Warn($"Signal finder: can't {what}: {ex.Message}");
        StoreWarning = $"Can't {what} ({ex.Message}). Saved sweeps, Compare and Repeat won't work until this is fixed; signals are still found and shown.";
    }

    private SignalStore? Store
    {
        get
        {
            if (_store is not null || _storeFailed) return _store;
            try
            {
                _store = new SignalStore(AppPaths.SignalsFile);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
            {
                _storeFailed = true;
                StoreProblem($"open {AppPaths.SignalsFile}", ex);
            }
            return _store;
        }
    }

    /// <summary>Sweeps kept in signals.db, newest first.</summary>
    public ObservableCollection<SavedSweep> SavedSweeps { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(OpenSweepCommand), nameof(DeleteSweepCommand))] private SavedSweep? _savedSweep;

    /// <summary>The saved sweep shown in the grid (not a live one), or null.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsReviewing))] private SavedSweep? _reviewing;
    public bool IsReviewing => Reviewing is not null;

    private void RefreshSavedSweeps()
    {
        var chosen = SavedSweep?.Id;
        IReadOnlyList<SavedSweep> sweeps;
        try
        {
            sweeps = Store?.ListSweeps() ?? [];
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            StoreProblem("list saved sweeps", ex);
            return;
        }
        SavedSweeps.Clear();
        foreach (var sw in sweeps) SavedSweeps.Add(sw);
        SavedSweep = SavedSweeps.FirstOrDefault(x => x.Id == chosen) ?? SavedSweeps.FirstOrDefault();
        RefreshCompareTargets();
    }

    // ------------------------------------------------------------------ compare with an earlier sweep

    /// <summary>Saved sweeps that overlap the range shown now (not the one shown itself).</summary>
    public ObservableCollection<SavedSweep> CompareTargets { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CompareCommand))] private SavedSweep? _compareWith;

    /// <summary>The sweep being compared with, or null.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsComparing)), NotifyCanExecuteChangedFor(nameof(StopComparingCommand))]
    private SavedSweep? _comparing;
    public bool IsComparing => Comparing is not null;

    /// <summary>While comparing, show only signals that are new, gone or changed.</summary>
    [ObservableProperty] private bool _changesOnly;
    partial void OnChangesOnlyChanged(bool value) => ApplyFilter();

    [ObservableProperty] private string _comparisonSummary = "";

    private IReadOnlyList<SavedSignal> _baseline = [];
    private SweepComparisonResult? _lastComparison;
    private readonly List<CandidateRow> _ghosts = [];

    /// <summary>The range and bin of what the grid shows: the running sweep, or the saved one opened.</summary>
    private (long StartHz, long StopHz, double BinHz)? CurrentRange =>
        Finder is { } f ? (f.Sweep.StartHz, f.Sweep.StopHz, f.Sweep.BinHz)
        : Reviewing is { } r ? (r.StartHz, r.StopHz, r.BinHz)
        : null;

    private void RefreshCompareTargets()
    {
        var keep = CompareWith?.Id;
        CompareTargets.Clear();
        if (CurrentRange is { } range)
            foreach (var sw in SavedSweeps.Where(x => x.Id != _sweepId && x.StartHz < range.StopHz && x.StopHz > range.StartHz))
                CompareTargets.Add(sw);
        CompareWith = CompareTargets.FirstOrDefault(x => x.Id == keep) ?? CompareTargets.FirstOrDefault();
    }

    private bool CanCompare() => CompareWith is not null;

    /// <summary>Marks each signal new, gone or changed against the chosen earlier sweep (over the range both covered).</summary>
    [RelayCommand(CanExecute = nameof(CanCompare))]
    private void Compare()
    {
        if (CompareWith is not { } other || Store is not { } store) return;
        try
        {
            _baseline = store.LoadSignals(other.Id);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            Status = $"Can't read that sweep: {ex.Message}";
            return;
        }
        _ghosts.Clear();
        Comparing = other;
        ApplyFilter();
        Status = $"Comparing with the sweep of {other.Started:yyyy-MM-dd HH:mm}. Signals only in that sweep are shown greyed; tick Changes only to hide the ones that are the same.";
    }

    [RelayCommand(CanExecute = nameof(IsComparing))]
    private void StopComparing()
    {
        ResetComparison();
        ApplyFilter();
    }

    private void ResetComparison()
    {
        Comparing = null;
        _lastComparison = null;
        _baseline = [];
        _ghosts.Clear();
        foreach (var r in _all) r.Change = "";
        ComparisonSummary = "";
    }

    /// <summary>Works the comparison out again for the rows shown now (the live sweep keeps changing).</summary>
    private void UpdateComparison()
    {
        if (Comparing is not { } other || CurrentRange is not { } range) return;
        var current = _all.Select(r => new ComparedSignal(r.Info, r.Tone)).ToList();
        var before = _baseline.Select(x => new ComparedSignal(x.Info, x.Tone)).ToList();
        var result = SweepComparison.Compare(before, (other.StartHz, other.StopHz, other.BinHz), current, range);
        _lastComparison = result;
        var byHz = _all.ToDictionary(r => r.ChannelHz);
        var ghosts = _ghosts.ToDictionary(g => g.ChannelHz);
        // Comparing an opened sweep with a later one: "new" and "gone" would read backwards.
        var otherIsLater = Finder is null && Reviewing is { } shown && other.Started > shown.Started;
        _ghosts.Clear();
        foreach (var c in result.Changes)
        {
            if (c.Kind == ChangeKind.Gone && c.Before is { } b)
            {
                var saved = _baseline.First(x => x.Info.ChannelHz == b.Info.ChannelHz);
                var ghost = ghosts.GetValueOrDefault(b.Info.ChannelHz) ?? new CandidateRow(b.Info with { IsOn = false })
                {
                    IsGhost = true, Name = saved.Name, Tone = saved.Tone, Heard = saved.Heard, Digital = saved.Digital, Classified = saved.Classified,
                };
                ghost.Info = ghost.Info with { Status = StatusOf(ghost.ChannelHz) };
                ghost.ActivityFrom = ActivityFrom;
                ghost.ActivityTo = ActivityTo;
                ghost.Change = otherIsLater
                    ? $"Only in the later sweep (seen {b.Info.LastSeen:yyyy-MM-dd HH:mm})"
                    : $"Gone (last seen {b.Info.LastSeen:yyyy-MM-dd HH:mm})";
                _ghosts.Add(ghost);
            }
            else if (byHz.TryGetValue(c.ChannelHz, out var row))
                row.Change = otherIsLater && c.Kind == ChangeKind.New ? "Not in the later sweep" : c.Label;
        }
        var counts = otherIsLater
            ? $"{result.Count(ChangeKind.New)} not in the later sweep, {result.Count(ChangeKind.Gone)} only in the later sweep, " +
              $"{result.Count(ChangeKind.Changed)} changed, {result.Count(ChangeKind.Same)} the same"
            : result.Summary;
        ComparisonSummary = $"Against {other.Started:yyyy-MM-dd HH:mm} ({other.StartHz / 1e6:0.###}-{other.StopHz / 1e6:0.###} MHz): {counts}" +
                            (range.StartHz < other.StartHz || range.StopHz > other.StopHz ? " · only the range both swept is compared" : "");
    }

    /// <summary>Writes the grid's signals (with names, tones and what a scanner heard) to the sweep they belong to.</summary>
    private void SaveRows(DateTime? ended)
    {
        if (_sweepId is not { } id || Store is not { } store) return;
        try
        {
            (DateTime, DateTime)? watched = null;
            if (Finder is { } f)
                lock (f.SyncRoot)
                    if (f.FirstRowTime is { } a && f.LastRowTime is { } b) watched = (a, b);
            store.SaveSignals(id, _all.Select(r => new SavedSignal(r.Info, r.Name, r.Tone, r.Heard, r.Digital, r.ClipPath, r.Classified)).ToList(), ended, watched);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            StoreProblem("save signals", ex);
        }
    }

    /// <summary>At the end of a sweep: saves it, or drops it from the store if it found nothing.</summary>
    private void FinishSweep()
    {
        if (_sweepId is not { } id) return;
        if (_all.Count == 0)
        {
            try { Store?.DeleteSweep(id); }
            catch (Microsoft.Data.Sqlite.SqliteException ex) { AppLog.Warn($"Signal finder: {ex.Message}"); }
            _sweepId = null;
        }
        else SaveRows(DateTime.Now);
        RefreshSavedSweeps();
    }

    private bool CanOpenSweep() => SavedSweep is not null && !IsRunning;

    /// <summary>Shows a saved sweep's signals in the grid, to review, add to a list, export or listen to again.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenSweep))]
    private void OpenSweep()
    {
        if (SavedSweep is not { } sweep || Store is not { } store) return;
        SaveRows(null);
        IReadOnlyList<SavedSignal> saved;
        try
        {
            saved = store.LoadSignals(sweep.Id);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            Status = $"Can't open that sweep: {ex.Message}";
            return;
        }
        RefreshTargets();
        _ignored = [.. _s.IgnoredHz];
        Finder = null;
        OverloadWarning = "";
        SpectrumView = null;
        _all.Clear();
        Candidates.Clear();
        foreach (var x in saved)
        {
            // Sweeps saved before the continuous signals were sorted out keep their old hint until worked out again here.
            var hint = ContinuousSignals.Hint(ContinuousSignals.Classify(x.Info, sweep.BinHz)) ?? x.Info.Hint;
            _all.Add(new CandidateRow(x.Info with { Status = StatusOf(x.Info.ChannelHz), Hint = hint })
            {
                Name = x.Name, Tone = x.Tone, Heard = x.Heard, Digital = x.Digital, Listened = x.ClipPath is not null, ClipPath = x.ClipPath, Classified = x.Classified,
            });
        }
        var lastSeen = saved.Count > 0 ? saved.Max(x => x.Info.LastSeen) : sweep.Started;
        SetActivityRange(sweep.FirstRow ?? sweep.Started, sweep.LastRow ?? (sweep.Ended is { } e && e > lastSeen ? e : lastSeen));
        ApplyFilter();
        _sweepId = sweep.Id;
        Reviewing = sweep;
        ResetComparison();
        RefreshCompareTargets();
        var length = (sweep.Ended ?? sweep.Started) - sweep.Started;
        Summary = $"Saved sweep: {saved.Count} signals ({_all.Count(r => r.Info.Status == CandidateStatus.New)} new) over " +
                  $"{sweep.StartHz / 1e6:0.###}-{sweep.StopHz / 1e6:0.###} MHz, {sweep.Started:yyyy-MM-dd HH:mm}" +
                  (length > TimeSpan.Zero ? $" for {(length.TotalHours >= 1 ? length.ToString(@"h\:mm\:ss") : length.ToString(@"m\:ss"))}" : "") + $", {sweep.BandPlan} band plan";
        Status = $"Showing the sweep of {sweep.Started:yyyy-MM-dd HH:mm}. Names and tones you change are kept with it. Start sweeps again from scratch.";
    }

    private bool CanDeleteSweep() => SavedSweep is not null && !IsRunning;

    [RelayCommand(CanExecute = nameof(CanDeleteSweep))]
    private void DeleteSweep()
    {
        if (SavedSweep is not { } sweep || Store is not { } store) return;
        if (MessageBox.Show($"Delete the saved sweep of {sweep.Started:yyyy-MM-dd HH:mm} ({sweep.Signals} signals)? This can't be undone.",
                "Signal finder", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            store.DeleteSweep(sweep.Id);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            Status = $"Can't delete that sweep: {ex.Message}";
            return;
        }
        if (Comparing?.Id == sweep.Id)
        {
            ResetComparison();
            ApplyFilter();
        }
        if (_sweepId == sweep.Id)
        {
            _sweepId = null;
            Reviewing = null;
            _all.Clear();
            Candidates.Clear();
            Summary = "";
            ResetComparison();
            ApplyFilter();
        }
        RefreshSavedSweeps();
        Status = $"Deleted the sweep of {sweep.Started:yyyy-MM-dd HH:mm}.";
    }

    private DateTime _rateAt;
    private double _rateHz, _mhzPerSecond;

    private void ApplyFilter()
    {
        UpdateComparison();
        UpdateSystems();
        HasLookups = _all.Any(r => r.Reference.Length > 0);
        HasClassified = _all.Any(r => r.Classified.Length > 0);
        var rows = Comparing is null ? _all : _all.Concat(_ghosts).OrderBy(r => r.ChannelHz).ToList();
        // Signals from this sweep whose peak isn't the threshold above the floor are hidden (not "gone" ones from a comparison).
        var ghosts = _ghosts.Count == 0 ? null : _ghosts.ToHashSet();   // sets: this runs every second over thousands of rows
        bool Strong(CandidateRow r) => ghosts?.Contains(r) == true || r.Info.SnrDb <= 0 || r.Info.SnrDb >= ThresholdDb;
        BelowThreshold = rows.Count(r => !Strong(r));
        var wanted = rows.Where(r => Strong(r)
                                  && (!NewOnly || r.Info.Status == CandidateStatus.New)
                                  && (!HideIgnored || r.Info.Status != CandidateStatus.Ignored)
                                  && (!ChangesOnly || Comparing is null || r.Change.Length > 0)
                                  && Wanted(r)).ToList();
        // Update in place so the selection and scroll position survive.
        var keep = wanted.ToHashSet();
        for (var i = Candidates.Count - 1; i >= 0; i--)
            if (!keep.Contains(Candidates[i])) Candidates.RemoveAt(i);
        for (var i = 0; i < wanted.Count; i++)
        {
            if (i < Candidates.Count && Candidates[i] == wanted[i]) continue;
            var at = Candidates.IndexOf(wanted[i]);
            if (at >= 0) Candidates.Move(at, i);
            else Candidates.Insert(i, wanted[i]);
        }
    }

    // ------------------------------------------------------------------ actions

    private static List<CandidateRow> Rows(System.Collections.IList? selected) => selected?.OfType<CandidateRow>().ToList() ?? [];

    [RelayCommand]
    private void AddToList(System.Collections.IList? selected)
    {
        var rows = Rows(selected);
        if (rows.Count == 0)
        {
            Status = "Select one or more signals first.";
            return;
        }
        var entries = rows.Select(r => new FrequencyEntry
        {
            System = "Signal finder",
            Department = r.Band,
            Name = string.IsNullOrWhiteSpace(r.Name) ? r.Info.SuggestedName : r.Name.Trim(),
            Kind = EntryKind.Conventional,
            FrequencyHz = r.ChannelHz,
            // Digital conventional: let the scanner detect it.
            Modulation = r.Digital ? "AUTO" : r.Modulation,
            Service = r.Info.Service,
            Tone = r.Tone,
            Notes = $"Found {r.Info.FirstSeen:yyyy-MM-dd HH:mm}; {r.Info.PeakDb:0} dB peak, {r.Info.SnrDb:0} dB SNR, " +
                    $"{r.Info.BandwidthHz / 1000:0.#} kHz wide, {r.Info.Duty:P0} busy" + (r.Hint.Length > 0 ? $"; {r.Hint}" : "") +
                    (r.Heard.Length > 0 ? $"; scanner: {r.Heard}" : ""),
        }).ToList();
        var target = AddTarget as SavedList;
        var list = _main.FrequencyLists.AddEntries(target, $"Signal finder {DateTime.Now:yyyy-MM-dd HH-mm}", entries);
        RefreshTargets();
        AddTarget = list;
        RefreshCandidates();
        Status = $"Added {entries.Count} to '{list.Name}'. Open Frequency lists to edit them or write the list to the scanner's SD card.";
    }

    [RelayCommand]
    private void Ignore(System.Collections.IList? selected)
    {
        var rows = Rows(selected);
        foreach (var r in rows.Where(r => !IsIgnored(r.ChannelHz))) _s.IgnoredHz.Add(r.ChannelHz);
        _ignored = [.. _s.IgnoredHz];
        _app.Save();
        RefreshCandidates();
        Status = rows.Count == 0 ? "Select signals to ignore." : $"Ignoring {rows.Count} (kept for later sweeps). Untick Hide ignored to see them.";
    }

    [RelayCommand]
    private void Unignore(System.Collections.IList? selected)
    {
        var rows = Rows(selected);
        _s.IgnoredHz.RemoveAll(x => rows.Any(r => Math.Abs(r.ChannelHz - x) <= 3_000));
        _ignored = [.. _s.IgnoredHz];
        _app.Save();
        RefreshCandidates();
    }

    [RelayCommand]
    private void Clear()
    {
        if (Finder is null)
        {
            // Closing a saved sweep: it stays in the store.
            SaveRows(null);
            _sweepId = null;
            Reviewing = null;
            _all.Clear();
            Candidates.Clear();
            Summary = "";
            ResetComparison();
            RefreshCompareTargets();
            Status = "Closed the saved sweep (it's still under Saved sweeps).";
            return;
        }
        if (IsRunning && IsRepeating)
        {
            // Each Repeat run is compared with the one before, so it has to be saved whole.
            Status = "Repeat is in the middle of a run, which is compared with the last one as a whole. Wait for the run to end, or stop repeating, then clear.";
            return;
        }
        // A finished sweep was saved when it ended; clearing it here leaves the saved copy alone. A running one is
        // saved as it stands (names, tones, lookups and all) and what is found from now on goes to a new saved sweep.
        if (IsRunning)
        {
            FinishSweep();
            BeginSavedSweep();
        }
        else _sweepId = null;
        Finder.ClearCandidates();
        _all.Clear();
        Candidates.Clear();
        Status = IsRunning
            ? "Found signals cleared; what was found so far is under Saved sweeps, and the sweep carries on."
            : "Found signals cleared (the sweep is still under Saved sweeps).";
    }

    [RelayCommand]
    private void ResetMaxHold()
    {
        if (Finder is { } f) lock (f.SyncRoot) f.Grid.ResetMaxHold();
    }

    [RelayCommand]
    private void ExportReport()
    {
        if (_all.Count == 0 || CurrentRange is not { } range)
        {
            Status = "Nothing to report yet: run a sweep or open a saved one.";
            return;
        }
        var saved = Reviewing ?? SavedSweeps.FirstOrDefault(x => x.Id == _sweepId);
        var started = saved?.Started ?? ActivityFrom;
        var dlg = new SaveFileDialog
        {
            Title = "Save sweep report",
            Filter = "Web page (*.html)|*.html",
            FileName = $"sweep {started:yyyy-MM-dd HH-mm} {range.StartHz / 1e6:0.###}-{range.StopHz / 1e6:0.###} MHz.html",
        };
        if (dlg.ShowDialog() != true) return;

        ReportSpectrum? spectrum = null;
        if (Finder is { } f)
            lock (f.SyncRoot)
                spectrum = new ReportSpectrum(f.Grid.StartHz, f.Grid.BinHz, [.. f.Grid.Average], [.. f.Grid.MaxHold]);
        var rows = _all.Concat(Comparing is null ? [] : _ghosts)
            .Where(r => !HideIgnored || r.Info.Status != CandidateStatus.Ignored)
            .Select(r => new ReportSignal(r.Info, r.Name, r.Tone, r.Heard, r.System, r.Change, r.IsGhost, r.Reference, r.Classified))
            .ToList();
        var data = new SweepReportData(
            $"Sweep of {range.StartHz / 1e6:0.###}-{range.StopHz / 1e6:0.###} MHz, {started:yyyy-MM-dd HH:mm}",
            started, saved?.Ended, saved?.Source ?? Source.Name, range.StartHz, range.StopHz, range.BinHz,
            saved?.BandPlan ?? BandPlan.Name, ActivityFrom, ActivityTo, rows)
        {
            Spectrum = spectrum,
            Systems = _systems,
            ComparisonSummary = IsComparing ? ComparisonSummary : "",
            RunLog = [.. RepeatRuns],
            Program = $"Scanner Master Control {typeof(SignalFinderViewModel).Assembly.GetName().Version?.ToString(3)}",
        };
        try
        {
            File.WriteAllText(dlg.FileName, SweepReport.ToHtml(data), new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Report not saved: {ex.Message}";
            return;
        }
        Status = $"Saved the report to {dlg.FileName}" + (HideIgnored ? " (ignored signals left out, as in the grid)." : ".");
        try
        {
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            AppLog.Warn($"Signal finder: can't open the report: {ex.Message}");
        }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        if (_all.Count == 0)
        {
            Status = "Nothing found yet.";
            return;
        }
        var dlg = new SaveFileDialog { Title = "Export found signals", Filter = "CSV (*.csv)|*.csv", FileName = $"signals {DateTime.Now:yyyy-MM-dd HH-mm}.csv" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            using var w = new StreamWriter(dlg.FileName);
            w.WriteLine("Frequency MHz,Measured MHz,Bandwidth kHz,Peak dB,SNR dB,Hits,Duty %,On time s,Times on,First seen,Last seen,Band,Service,Modulation,Name,Hint,System,Status,Tone,Scanner heard,RadioReference,SDR heard");
            foreach (var r in _all)
            {
                var c = r.Info;
                string[] cells =
                [
                    (c.ChannelHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture), (c.MeasuredHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture),
                    (c.BandwidthHz / 1000).ToString("0.0", CultureInfo.InvariantCulture), c.PeakDb.ToString("0.0", CultureInfo.InvariantCulture),
                    c.SnrDb.ToString("0.0", CultureInfo.InvariantCulture), c.Hits.ToString(CultureInfo.InvariantCulture),
                    (c.Duty * 100).ToString("0", CultureInfo.InvariantCulture), c.OnTime.TotalSeconds.ToString("0", CultureInfo.InvariantCulture),
                    c.Periods.Count.ToString(CultureInfo.InvariantCulture),
                    c.FirstSeen.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), c.LastSeen.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    c.Band, c.Service, c.Modulation, r.Name, c.Hint, r.System, c.Status.ToString(), r.Tone, r.Heard, r.Reference, r.Classified,
                ];
                w.WriteLine(string.Join(",", cells.Select(Csv)));
            }
            Status = $"Exported {_all.Count} signals to {dlg.FileName}.";
        }
        catch (IOException ex)
        {
            Status = $"Export failed: {ex.Message}";
        }
    }

    private static string Csv(string s) => s.IndexOfAny([',', '"', '\n']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;

    [RelayCommand]
    private void BrowseTools()
    {
        var dlg = new OpenFolderDialog { Title = "Folder with hackrf.dll, bladeRF.dll, hackrf_sweep, rtl_power or soapy_power" };
        if (dlg.ShowDialog() == true) ToolsFolder = dlg.FolderName;
    }

    [RelayCommand]
    private void BrowseCsv()
    {
        var dlg = new OpenFileDialog { Title = "Recorded sweep", Filter = "Sweep CSV (*.csv)|*.csv|All files (*.*)|*.*" };
        if (dlg.ShowDialog() == true) CsvFile = dlg.FileName;
    }

    [RelayCommand]
    private void ShowLists() => _main.SelectedTab = _main.FrequencyLists;

    // ------------------------------------------------------------------ listen on scanner

    /// <summary>The scanners the user has set up (only connected ones can listen).</summary>
    public ObservableCollection<ScannerViewModel> Scanners => _main.Scanners;

    [ObservableProperty] private ScannerViewModel? _listenScanner;

    [ObservableProperty] private int _listenSeconds;

    partial void OnListenSecondsChanged(int value)
    {
        var clamped = Math.Clamp(value, 3, 300);
        if (clamped != value)
        {
            ListenSeconds = clamped;
            return;
        }
        _s.ListenSeconds = value;
        _app.Save();
    }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StopListeningCommand), nameof(ListenOnScannerCommand), nameof(IdentifyAllCommand)),
     NotifyPropertyChangedFor(nameof(IsNotListening))]
    private bool _isListening;

    private CancellationTokenSource? _listenCts;
    private readonly HashSet<ScannerViewModel> _watched = [];

    /// <summary>
    /// Tunes a connected scanner to the selected signal (QSH) and fills in what it hears there: the tone,
    /// DCS code or NAC, digital or not, and a recording if the scanner records calls.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsNotListening))]
    private async Task ListenOnScannerAsync(System.Collections.IList? selected)
    {
        var row = Rows(selected).FirstOrDefault() ?? SelectedCandidate;
        if (row is null)
        {
            Status = "Select a found signal to listen to.";
            return;
        }
        if (PickScanner() is not { } scanner) return;

        using var cts = new CancellationTokenSource();
        _listenCts = cts;
        IsListening = true;
        try
        {
            var result = await ListenRowAsync(row, scanner, cts.Token);
            Status = $"{scanner.Name} on {row.Frequency} MHz: {result.Summary}. The scanner stays there until you set it scanning again.";
        }
        catch (OperationCanceledException)
        {
            row.Heard = "Stopped";
            Status = $"Stopped listening. {scanner.Name} is still held on {row.Frequency} MHz.";
        }
        catch (Exception ex) when (IsListenFailure(ex))
        {
            row.Heard = "";
            Status = ListenFailure(scanner, ex);
        }
        finally
        {
            _listenCts = null;
            IsListening = false;
            SaveRows(null);
        }
    }

    public bool IsNotListening => !IsListening;

    /// <summary>Keep identifying new signals as the sweep finds them, instead of stopping when the list is done.</summary>
    [ObservableProperty] private bool _keepIdentifying;

    partial void OnKeepIdentifyingChanged(bool value)
    {
        _s.KeepIdentifying = value;
        _app.Save();
    }

    /// <summary>
    /// Listens to every new signal not yet identified (or the selected ones, when several are selected), one
    /// after another: signals on the air now first, then the busiest. Where nothing was heard it tries again
    /// later, up to three times. With Keep going ticked it waits for more while the sweep runs.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsNotListening))]
    private async Task IdentifyAllAsync(System.Collections.IList? selected)
    {
        var chosen = Rows(selected);
        var queue = new IdentifyQueue(chosen.Count > 1 ? chosen.Select(r => r.ChannelHz).ToList() : null);
        var what = chosen.Count > 1 ? "the selected signals" : "the new signals";
        if (queue.Next(_all) is null && !(KeepIdentifying && IsRunning))
        {
            Status = _all.Any(queue.Wants)
                ? $"All {what} have been identified or tried {IdentifyQueue.MaxAttempts} times."
                : chosen.Count > 1 ? "None of the selected signals can be identified (ignored or broadcast)." : "No new signals to identify yet.";
            return;
        }
        if (PickScanner() is not { } scanner) return;

        using var cts = new CancellationTokenSource();
        _listenCts = cts;
        IsListening = true;
        var ct = cts.Token;
        int heard = 0, tones = 0, nacs = 0, digital = 0;
        string? stopped = null;
        try
        {
            while (true)
            {
                var row = queue.Next(_all);
                if (row is null)
                {
                    if (!(KeepIdentifying && IsRunning)) break;
                    Status = $"{scanner.Name}: identified {heard} so far; waiting for new signals (Keep going is on)…";
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    continue;
                }
                var waiting = queue.Remaining(_all) - 1;   // not counting this one
                queue.Attempted(row);
                var attempt = queue.AttemptsAt(row.ChannelHz);
                Status = $"{scanner.Name}: identifying {row.Frequency} MHz{(attempt > 1 ? $" (try {attempt} of {IdentifyQueue.MaxAttempts})" : "")}, " +
                         $"{waiting} more waiting, {heard} identified so far…";
                var result = await ListenRowAsync(row, scanner, ct);
                if (IdentifyQueue.WasHeard(row))
                {
                    heard++;
                    if (result.SubAudio?.Kind == SubAudioKind.Nac) nacs++;
                    else if (result.SubAudio is not null) tones++;
                    else if (result.Digital) digital++;
                }
                else if (attempt < IdentifyQueue.MaxAttempts) row.Heard = $"{result.Summary} (will try again)";
                SaveRows(null);
            }
        }
        catch (OperationCanceledException)
        {
            stopped = "Stopped.";
        }
        catch (Exception ex) when (IsListenFailure(ex))
        {
            stopped = ListenFailure(scanner, ex);
        }
        finally
        {
            foreach (var r in _all.Where(r => r.Heard.StartsWith("Listening", StringComparison.Ordinal))) r.Heard = "Stopped";
            _listenCts = null;
            IsListening = false;
            SaveRows(null);
        }
        var notHeard = _all.Count(r => queue.Wants(r) && !IdentifyQueue.WasHeard(r) && queue.AttemptsAt(r.ChannelHz) >= IdentifyQueue.MaxAttempts);
        var found = new List<string>();
        if (tones > 0) found.Add($"{tones} tone{(tones == 1 ? "" : "s")}");
        if (nacs > 0) found.Add($"{nacs} NAC{(nacs == 1 ? "" : "s")}");
        if (digital > 0) found.Add($"{digital} other digital");
        Status = $"{(stopped is null ? "Done. " : stopped + " ")}Listened to {queue.Tried} signal{(queue.Tried == 1 ? "" : "s")} with {scanner.Name}: " +
                 $"heard {heard}{(found.Count > 0 ? $" ({string.Join(", ", found)})" : "")}" +
                 (notHeard > 0 ? $"; nothing heard on {notHeard} after {IdentifyQueue.MaxAttempts} tries" : "") +
                 ". The scanner stays on the last one until you set it scanning again.";
    }

    /// <summary>The scanner chosen under Identify with, or the first connected one; says what to do if there's none.</summary>
    private ScannerViewModel? PickScanner()
    {
        var scanner = ListenScanner is { IsConnected: true } chosen ? chosen : Scanners.FirstOrDefault(s => s.IsConnected);
        if (scanner is null)
        {
            Status = "Connect a scanner first (on its tab). Listen on scanner holds it on the selected signal and reads the tone or NAC.";
            return null;
        }
        ListenScanner = scanner;
        _s.ListenScanner = scanner.Name;
        _app.Save();
        if (_watched.Add(scanner)) scanner.CallLogged += OnCallLogged;
        return scanner;
    }

    /// <summary>Holds <paramref name="scanner"/> on the row's signal and fills in what it hears.</summary>
    private async Task<ListenResult> ListenRowAsync(CandidateRow row, ScannerViewModel scanner, CancellationToken ct)
    {
        row.Listened = true;
        row.Heard = "Listening…";
        if (!IsIdentifyingMany()) Status = $"{scanner.Name}: listening on {row.Frequency} MHz for up to {ListenSeconds} s…";
        var progress = new Progress<ListenResult>(r => { if (IsListening && row.Heard.StartsWith("Listening", StringComparison.Ordinal)) row.Heard = "Listening… " + r.Summary; });
        var result = await scanner.ListenAsync(row.ChannelHz, row.Modulation, TimeSpan.FromSeconds(ListenSeconds), progress, ct);
        if (result.SubAudio is { } sub) row.Tone = sub.ToString();
        row.Digital = result.Digital;
        row.Heard = result.Summary;
        return result;
    }

    private bool IsIdentifyingMany() => IdentifyAllCommand.IsRunning;

    private static bool IsListenFailure(Exception ex) =>
        ex is ScannerCommandException or TimeoutException or ScannerNotConnectedException or IOException or FormatException;

    private static string ListenFailure(ScannerViewModel scanner, Exception ex) => ex is ScannerCommandException
        ? $"{scanner.Name} can't be tuned from the PC (it refused QSH), so it can't listen for the signal finder."
        : $"Listen on scanner failed: {ex.Message}";

    [RelayCommand(CanExecute = nameof(IsListening))]
    private void StopListening() => _listenCts?.Cancel();

    /// <summary>A call recorded while a scanner was held on a found signal becomes that signal's clip.</summary>
    private void OnCallLogged(ScannerViewModel scanner, CallRecord call, string? path, long id)
    {
        if (path is null || call.FrequencyHz is not { } hz) return;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var row = _all.FirstOrDefault(r => r.Listened && Math.Abs(r.ChannelHz - hz) <= 3_000);
            if (row is null) return;
            row.ClipPath = path;
            PlayClipCommand.NotifyCanExecuteChanged();
        });
    }

    partial void OnSelectedCandidateChanged(CandidateRow? value)
    {
        PlayClipCommand.NotifyCanExecuteChanged();
        UpdateSelectedActivity();
    }

    // ------------------------------------------------------------------ activity history

    /// <summary>The time the sweep watched (the rows' first to latest time).</summary>
    [ObservableProperty] private DateTime _activityFrom;
    [ObservableProperty] private DateTime _activityTo;

    private void SetActivityRange(DateTime from, DateTime to)
    {
        if (to < from) to = from;
        ActivityFrom = from;
        ActivityTo = to;
        foreach (var r in _all)
        {
            r.ActivityFrom = from;
            r.ActivityTo = to;
        }
    }

    public bool HasSelectedCandidate => SelectedCandidate is not null;

    /// <summary>The selected signal's busy share per hour of the day (NaN: not watched).</summary>
    [ObservableProperty] private double[]? _selectedByHour;

    [ObservableProperty] private string _selectedActivity = "";

    private void UpdateSelectedActivity()
    {
        OnPropertyChanged(nameof(HasSelectedCandidate));
        if (SelectedCandidate is not { } row)
        {
            SelectedByHour = null;
            SelectedActivity = "";
            return;
        }
        var periods = row.Periods;
        var minimum = row.Revisit > TimeSpan.Zero ? row.Revisit : TimeSpan.FromSeconds(1);
        var (busy, calls) = ActivityProfile.ByHour(periods, ActivityFrom, ActivityTo, minimum);
        SelectedByHour = busy;
        var head = $"{row.Frequency} MHz {row.Name}";
        if (periods.Count == 0)
        {
            SelectedActivity = $"{head}: no on-air times recorded (sweeps saved before 1.14 don't have them).";
            return;
        }
        var lengths = periods.Select(p => ActivityProfile.Span(p, minimum)).Select(x => x.End - x.Start).ToList();
        var total = lengths.Aggregate(TimeSpan.Zero, (a, b) => a + b);
        var text = $"{head}: on {periods.Count} time{(periods.Count == 1 ? "" : "s")}, {Length(total)} in all, longest {Length(lengths.Max())}, " +
                   $"last {periods[^1].Start:HH:mm:ss}";
        var watchedHours = busy.Count(b => !double.IsNaN(b));
        if (watchedHours >= 2 && Enumerable.Range(0, 24).Where(h => !double.IsNaN(busy[h])).MaxBy(h => busy[h]) is var top && busy[top] > 0)
            text += $" · busiest {top:00}:00-{(top + 1) % 24:00}:00 ({busy[top]:P0}, {calls[top]} on)";
        SelectedActivity = text + ".";
    }

    private static string Length(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.TotalMinutes >= 1 ? t.ToString(@"m\:ss") : $"{t.TotalSeconds:0} s";

    private static bool CanPlayClip(CandidateRow? row) => row?.ClipPath is { } p && File.Exists(p);

    [RelayCommand(CanExecute = nameof(CanPlayClip))]
    private void PlayClip(CandidateRow? row)
    {
        if (row?.ClipPath is not { } path || !File.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Status = $"Can't play {path}: {ex.Message}"; }
    }

    public void Dispose()
    {
        if (_saveSoon is { IsEnabled: true } pending)
        {
            pending.Stop();
            SaveSettings();
        }
        SaveRows(IsRunning ? DateTime.Now : null);
        _store?.Dispose();
        foreach (var s in _watched) s.CallLogged -= OnCallLogged;
        _listenCts?.Cancel();
        _sdrCts?.Cancel();
        _refresh.Stop();
        _scheduleTimer.Stop();
        _notifier.Want(nameof(SignalFinderViewModel), false);
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
