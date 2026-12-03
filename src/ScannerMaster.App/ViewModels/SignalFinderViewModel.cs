using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ScannerMaster.Core;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.HackRf;
using Uniden.Simulator;

namespace ScannerMaster.App.ViewModels;

/// <summary>Where the Signal finder's sweeps come from.</summary>
public sealed record SpectrumSourceChoice(string Key, string Name, string Help)
{
    public override string ToString() => Name;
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
        nameof(Hits), nameof(Duty), nameof(OnTime), nameof(LastSeen), nameof(Band), nameof(Modulation), nameof(Hint), nameof(Status), nameof(IsOn))]
    private CandidateInfo _info;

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
}

/// <summary>
/// The "Signal finder" tab: sweeps a range with an SDR (libhackrf, hackrf_sweep, rtl_power, soapy_power), a recorded
/// sweep CSV or a simulation; shows the spectrum and waterfall; lists the signals in use with how busy
/// they are; and adds the chosen ones to a frequency list, from where they go to the scanner's SD card.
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
        _vgaDb = _s.VgaDb;
        _amp = _s.Amp;
        _thresholdDb = _s.ThresholdDb;
        _toolsFolder = _s.ToolsFolder;
        _csvFile = _s.CsvFile;
        if (!string.IsNullOrWhiteSpace(_s.HackRfSerial)) Devices.Add(new HackRfDeviceInfo(_s.HackRfSerial, "HackRF"));
        _device = Devices.FirstOrDefault(d => d is HackRfDeviceInfo) ?? AnyHackRf;
        _preset = Presets.FirstOrDefault(p => p.StartHz == (long)Math.Round(_startMHz * 1e6) && p.StopHz == (long)Math.Round(_stopMHz * 1e6));
        _refresh = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshCandidates(), Dispatcher.CurrentDispatcher);
    }

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "Signal finder";

    public IReadOnlyList<SpectrumSourceChoice> Sources { get; } =
    [
        new("hackrf-native", "HackRF", "Sweeps 1 MHz-6 GHz very fast through libhackrf (hackrf.dll from the HackRF tools, PothosSDR or radioconda). Receive only."),
        new("hackrf", "HackRF (hackrf_sweep)", "Runs hackrf_sweep from the HackRF tools and reads its output."),
        new("rtl", "RTL-SDR (rtl_power)", "Slower sweeps, 24-1766 MHz. Needs rtl_power from the rtl-sdr tools."),
        new("soapy", "SoapySDR (soapy_power)", "Any SoapySDR radio, such as a bladeRF, Airspy or SDRplay. Needs soapy_power."),
        new("csv", "Recorded sweep (CSV file)", "Replays a hackrf_sweep or rtl_power CSV recording."),
        new("sim", "Simulated", "A made-up sweep following the simulated SDS200's activity. No hardware needed."),
    ];

    public IReadOnlyList<BandPreset> Presets { get; } = BandPlan.UnitedStates.Presets;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTool), nameof(IsHackrf), nameof(IsHackrfNative), nameof(IsCsv), nameof(SourceHelp))]
    private SpectrumSourceChoice _source;

    public bool IsTool => Source.Key is "hackrf-native" or "hackrf" or "rtl" or "soapy";
    public bool IsHackrf => Source.Key is "hackrf-native" or "hackrf";
    public bool IsHackrfNative => Source.Key == "hackrf-native";

    // ------------------------------------------------------------------ HackRF device

    public const string AnyHackRf = "First HackRF found";

    /// <summary>"First HackRF found" and each HackRF plugged in (from the last Refresh).</summary>
    public ObservableCollection<object> Devices { get; } = [AnyHackRf];

    [ObservableProperty] private object? _device;

    [RelayCommand]
    private void RefreshDevices()
    {
        try
        {
            var found = HackRfSweepSource.ListDevices(NullIfEmpty(ToolsFolder));
            var current = (Device as HackRfDeviceInfo)?.Serial;
            Devices.Clear();
            Devices.Add(AnyHackRf);
            foreach (var d in found) Devices.Add(d);
            Device = Devices.OfType<HackRfDeviceInfo>().FirstOrDefault(d => d.Serial == current) ?? (object)AnyHackRf;
            Status = found.Count switch
            {
                0 => "No HackRF found. Plug it in and check its USB driver is installed (WinUSB, for example with Zadig).",
                1 => $"Found {found[0]}.",
                _ => $"Found {found.Count} HackRFs. Choose one, or leave \"{AnyHackRf}\".",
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
    }

    public IReadOnlyList<double> BinChoices { get; } = [2.5, 5, 6.25, 10, 12.5, 25, 50, 100, 250, 1000];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand)), NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isRunning;

    public bool IsIdle => !IsRunning;

    /// <summary>The running finder; the spectrum view draws from its grid.</summary>
    [ObservableProperty] private SignalFinder? _finder;

    [ObservableProperty] private string _status = "Choose a source and a range, then Start.";
    [ObservableProperty] private string _summary = "";

    // ------------------------------------------------------------------ found signals

    private readonly List<CandidateRow> _all = [];
    public ObservableCollection<CandidateRow> Candidates { get; } = [];

    [ObservableProperty] private bool _newOnly;
    [ObservableProperty] private bool _hideIgnored = true;
    partial void OnNewOnlyChanged(bool value) => ApplyFilter();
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
        _known = _main.FrequencyLists.KnownFrequencies();
    }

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

    private bool CanStart() => !IsRunning;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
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

        var finder = new SignalFinder(sweep, new FinderSettings((float)ThresholdDb)) { IsKnown = IsKnown, IsIgnored = IsIgnored };
        Finder = finder;
        _all.Clear();
        Candidates.Clear();
        IsRunning = true;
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
                await foreach (var row in source.ReadAsync(sweep, ct).ConfigureAwait(false)) finder.Process(row);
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
                Status = failure ?? (ct.IsCancellationRequested ? "Stopped." : "The sweep ended.");
            });
        }, CancellationToken.None);
    }

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Stop() => _cts?.Cancel();

    private bool TryBuildSweep(out SweepSettings sweep, out string error)
    {
        sweep = null!;
        var start = (long)Math.Round(StartMHz * 1e6);
        var stop = (long)Math.Round(StopMHz * 1e6);
        var bin = BinKHz * 1000;
        if (stop <= start) { error = "The stop frequency must be above the start."; return false; }
        if (bin < 1_000 || bin > 5_000_000) { error = "Choose a bin width between 1 kHz and 5 MHz."; return false; }
        if (IsHackrf && (start < 1_000_000 || stop > 6_000_000_000)) { error = "A HackRF sweeps 1 MHz to 6 GHz."; return false; }
        if (Source.Key == "rtl" && (start < 24_000_000 || stop > 1_766_000_000)) { error = "An RTL-SDR covers about 24 to 1766 MHz."; return false; }
        var bins = (stop - start) / bin;
        if (bins > SpectrumGrid.MaxBins && Source.Key != "csv")
        {
            error = $"That's {bins:N0} bins; the finder holds up to {SpectrumGrid.MaxBins:N0}. Use a wider bin or a narrower range.";
            return false;
        }
        sweep = new SweepSettings(start, stop, bin, LnaDb, VgaDb, Amp);
        error = "";
        return true;
    }

    private ISpectrumSource CreateSource() => Source.Key switch
    {
        "hackrf-native" => new HackRfSweepSource((Device as HackRfDeviceInfo)?.Serial, NullIfEmpty(ToolsFolder)),
        "hackrf" => new SweepToolSource(SweepTool.HackrfSweep, NullIfEmpty(ToolsFolder)),
        "rtl" => new SweepToolSource(SweepTool.RtlPower, NullIfEmpty(ToolsFolder)),
        "soapy" => new SweepToolSource(SweepTool.SoapyPower, NullIfEmpty(ToolsFolder)),
        "csv" => File.Exists(CsvFile) ? new CsvFileSource(CsvFile) : throw new IOException("Choose a sweep CSV file first."),
        _ => Simulated(),
    };

    private static SimulatedSpectrumSource Simulated()
    {
        var clock = Stopwatch.StartNew();
        return new SimulatedSpectrumSource(new SimulatedScanner(SimulatedScanner.Sds200, () => clock.Elapsed));
    }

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
        _s.HackRfSerial = (Device as HackRfDeviceInfo)?.Serial ?? "";
        _app.Save();
    }

    // ------------------------------------------------------------------ the grid

    private void RefreshCandidates()
    {
        if (Finder is not { } f) return;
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
        ApplyFilter();
        var span = f.Sweep.SpanHz / 1e6;
        Summary = $"{snapshot.Count} signals ({snapshot.Count(c => c.Status == CandidateStatus.New)} new, {snapshot.Count(c => c.IsOn)} on now) · " +
                  $"{f.RowsProcessed:N0} rows over {span:0.###} MHz";
    }

    private void ApplyFilter()
    {
        var wanted = _all.Where(r => (!NewOnly || r.Info.Status == CandidateStatus.New)
                                  && (!HideIgnored || r.Info.Status != CandidateStatus.Ignored)).ToList();
        // Update in place so the selection and scroll position survive.
        for (var i = Candidates.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Candidates[i])) Candidates.RemoveAt(i);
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
            Modulation = r.Modulation,
            Service = r.Info.Service,
            Notes = $"Found {r.Info.FirstSeen:yyyy-MM-dd HH:mm}; {r.Info.PeakDb:0} dB peak, {r.Info.SnrDb:0} dB SNR, " +
                    $"{r.Info.BandwidthHz / 1000:0.#} kHz wide, {r.Info.Duty:P0} busy" + (r.Hint.Length > 0 ? $"; {r.Hint}" : ""),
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
        Finder?.ClearCandidates();
        _all.Clear();
        Candidates.Clear();
        Status = "Found signals cleared; the sweep carries on.";
    }

    [RelayCommand]
    private void ResetMaxHold()
    {
        if (Finder is { } f) lock (f.SyncRoot) f.Grid.ResetMaxHold();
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
            w.WriteLine("Frequency MHz,Measured MHz,Bandwidth kHz,Peak dB,SNR dB,Hits,Duty %,On time s,First seen,Last seen,Band,Service,Modulation,Name,Hint,Status");
            foreach (var r in _all)
            {
                var c = r.Info;
                string[] cells =
                [
                    (c.ChannelHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture), (c.MeasuredHz / 1e6).ToString("0.000000", CultureInfo.InvariantCulture),
                    (c.BandwidthHz / 1000).ToString("0.0", CultureInfo.InvariantCulture), c.PeakDb.ToString("0.0", CultureInfo.InvariantCulture),
                    c.SnrDb.ToString("0.0", CultureInfo.InvariantCulture), c.Hits.ToString(CultureInfo.InvariantCulture),
                    (c.Duty * 100).ToString("0", CultureInfo.InvariantCulture), c.OnTime.TotalSeconds.ToString("0", CultureInfo.InvariantCulture),
                    c.FirstSeen.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), c.LastSeen.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    c.Band, c.Service, c.Modulation, r.Name, c.Hint, c.Status.ToString(),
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
        var dlg = new OpenFolderDialog { Title = "Folder with hackrf.dll, hackrf_sweep, rtl_power or soapy_power" };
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

    public void Dispose()
    {
        _refresh.Stop();
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
