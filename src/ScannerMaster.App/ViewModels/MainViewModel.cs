using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;
using Uniden.Session;

namespace ScannerMaster.App.ViewModels;

/// <summary>The Overview tab: a tile per scanner and the combined call log.</summary>
public sealed partial class OverviewViewModel : ObservableObject
{
    private const int MaxCalls = 300;
    private readonly MainViewModel _main;

    public OverviewViewModel(MainViewModel main) => _main = main;

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "Overview";

    public ObservableCollection<ScannerViewModel> Scanners => _main.Scanners;

    /// <summary>Newest calls from every scanner.</summary>
    public ObservableCollection<OverviewCall> Calls { get; } = [];

    public IRelayCommand AddScannerCommand => _main.AddScannerCommand;

    public IRelayCommand<string> AddSimulatorCommand => _main.AddSimulatorCommand;

    /// <summary>Every model that can be simulated, for the picker beside Add simulator.</summary>
    public IReadOnlyList<Uniden.Simulator.SimModel> SimulatorModels => Uniden.Simulator.SimModels.All;

    [ObservableProperty]
    private Uniden.Simulator.SimModel _selectedSimulator = Uniden.Simulator.SimModels.All[1];

    public RemoteAccessViewModel Remote => _main.Remote;

    public RecordingCleanupViewModel Cleanup => _main.Cleanup;

    public IRelayCommand ExportProfilesCommand => _main.ExportProfilesCommand;
    public IRelayCommand ImportProfilesCommand => _main.ImportProfilesCommand;

    /// <summary>Result of the last profile export/import.</summary>
    [ObservableProperty] private string _status = "";

    [RelayCommand]
    private void Open(ScannerViewModel? scanner)
    {
        if (scanner is not null) _main.SelectedTab = scanner;
    }

    internal void Load(CallLog log)
    {
        Calls.Clear();
        foreach (var lc in log.Query(limit: MaxCalls)) Calls.Add(new OverviewCall(lc.Scanner, lc.Call));
    }

    internal void Add(string scanner, CallRecord call)
    {
        Calls.Insert(0, new OverviewCall(scanner, call));
        while (Calls.Count > MaxCalls) Calls.RemoveAt(Calls.Count - 1);
    }
}

public sealed record OverviewCall(string Scanner, CallRecord Call)
{
    public string Time => Call.Start.ToLocalTime() is var t && t.Date == DateTime.Today ? t.ToString("HH:mm:ss") : t.ToString("MM-dd HH:mm:ss");
    public string Channel => Call.Channel ?? "(unknown)";
    public string Talkgroup => IdBook.Default.Label(IdKind.Talkgroup, Call.TalkgroupId, Call.System);
    public string Unit => IdBook.Default.Label(IdKind.Unit, Call.UnitId, Call.System);
    public string Duration => Call.Duration is { } d ? $"{d.TotalSeconds:F1}s" : "";
    public string Department => Call.Department ?? "";
    public string Service => Call.ServiceType ?? "";
}

/// <summary>Window-level state: the scanners, the Overview tab and the selected tab.</summary>
public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _app;
    private readonly CallLog _log;
    private readonly Dispatcher _ui;

    public MainViewModel(AppSettings app, CallLog log, Dispatcher ui)
    {
        _app = app;
        _log = log;
        _ui = ui;
        Overview = new OverviewViewModel(this);
        Tabs.Add(Overview);
        FrequencyLists = new FrequencyListsViewModel(this);
        Tabs.Add(FrequencyLists);
        SignalFinder = new SignalFinderViewModel(this, app);
        Tabs.Add(SignalFinder);
        Aprs = new AprsViewModel(ui, app);
        Tabs.Add(Aprs);
        Ids = new IdsViewModel(this, app, Notifier);
        Tabs.Add(Ids);
        Uploads = new UploadsViewModel(app, ui);
        Tabs.Add(Uploads);
        Cleanup = new RecordingCleanupViewModel(app);
        foreach (var s in app.Scanners) AddTab(s);
        Overview.Load(log);
        _selectedTab = Scanners.Count == 1 ? Scanners[0] : Overview;

        _bridge = new RemoteBridge(this, log, ui);
        Remote = new RemoteAccessViewModel(app, _bridge);
    }

    private readonly RemoteBridge _bridge;

    /// <summary>Web remote access panel (shown on the Overview tab).</summary>
    public RemoteAccessViewModel Remote { get; }

    public OverviewViewModel Overview { get; }

    public FrequencyListsViewModel FrequencyLists { get; }

    public SignalFinderViewModel SignalFinder { get; }

    public AprsViewModel Aprs { get; }

    public IdsViewModel Ids { get; }

    public UploadsViewModel Uploads { get; }

    public RecordingCleanupViewModel Cleanup { get; }

    /// <summary>The tray icon and Windows notifications, shared by every tab that raises alerts.</summary>
    public AlertNotifier Notifier { get; } = new();

    public ObservableCollection<ScannerViewModel> Scanners { get; } = [];

    partial void OnSelectedTabChanged(object? value)
    {
        if (value == FrequencyLists) FrequencyLists.RefreshScannersCommand.Execute(null);
        if (value == SignalFinder) SignalFinder.RefreshTargets();
    }

    [RelayCommand]
    private void ExportProfiles()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export scanner profiles",
            Filter = "Scanner profiles (*.smcprofiles.json)|*.smcprofiles.json",
            FileName = "scanners" + ProfileFile.Extension,
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            ProfileFile.Save(dlg.FileName, _app.Scanners);
            Overview.Status = $"Exported {_app.Scanners.Count} scanner profile(s) to {dlg.FileName}.";
        }
        catch (System.IO.IOException ex)
        {
            Overview.Status = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ImportProfiles()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import scanner profiles",
            Filter = "Scanner profiles (*.smcprofiles.json)|*.smcprofiles.json;*.json",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var imported = ProfileFile.Load(dlg.FileName, _app.Scanners.Select(s => s.Name));
            foreach (var s in imported)
            {
                _app.Scanners.Add(s);
                AddTab(s);
            }
            _app.Save();
            Overview.Status = imported.Count == 0
                ? "The file has no scanner profiles."
                : $"Imported {imported.Count} scanner profile(s): {string.Join(", ", imported.Select(s => s.Name))}.";
        }
        catch (Exception ex) when (ex is System.IO.IOException or FormatException)
        {
            Overview.Status = $"Import failed: {ex.Message}";
        }
    }

    /// <summary>Overview first, then one tab per scanner.</summary>
    public ObservableCollection<object> Tabs { get; } = [];

    [ObservableProperty] private object? _selectedTab;

    [RelayCommand]
    private void AddScanner()
    {
        var n = 1;
        while (_app.Scanners.Any(s => s.Name == $"Scanner {n}")) n++;
        var settings = new ScannerSettings { Name = $"Scanner {n}" };
        _app.Scanners.Add(settings);
        _app.Save();
        SelectedTab = AddTab(settings);
    }

    /// <summary>Adds a made-up SDS100 or SDS200 that runs inside the app, with simulated audio.</summary>
    [RelayCommand]
    private void AddSimulator(string? model)
    {
        model = model ?? Uniden.Simulator.SimulatedScanner.Sds200;
        var name = $"Sim {model}";
        for (var n = 2; _app.Scanners.Any(s => s.Name == name); n++) name = $"Sim {model} {n}";
        var family = Uniden.Simulator.SimModels.Find(model)?.Family;
        var settings = new ScannerSettings
        {
            Name = name, Simulator = model, AudioSource = "sim", RecordCalls = false,
            Family = family == ScannerMaster.Drivers.ScannerFamily.UnidenSds ? null : family,
        };
        _app.Scanners.Add(settings);
        _app.Save();
        SelectedTab = AddTab(settings);
    }

    private bool CanRemoveScanner(ScannerViewModel? scanner) => Scanners.Count > 1;

    [RelayCommand(CanExecute = nameof(CanRemoveScanner))]
    private async Task RemoveScannerAsync(ScannerViewModel? scanner)
    {
        if (scanner is null || Scanners.Count <= 1) return;
        if (MessageBox.Show($"Remove {scanner.Name}?\n\nIt is disconnected and its connection, audio and recording settings are " +
                "forgotten. Its logged calls and recordings are kept.", "Remove scanner",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await scanner.DisposeAsync();
        Scanners.Remove(scanner);
        Tabs.Remove(scanner);
        _app.Scanners.Remove(scanner.Settings);
        _app.Save();
        RemoveScannerCommand.NotifyCanExecuteChanged();
        SelectedTab = Overview;
    }

    private ScannerViewModel AddTab(ScannerSettings settings)
    {
        var vm = new ScannerViewModel(settings, _app, _log, _ui);
        vm.CallLogged += (s, call, path, _) =>
        {
            Overview.Add(s.Name, call);
            Uploads.Heard(s.Name, call, path);
        };
        vm.AprsReceived += (s, decoded, channel) => Aprs.Add(s.Name, decoded, channel);
        vm.WatchHeard += (s, call, hits) => Ids.Heard(s.Name, call, hits);
        vm.AddId += (kind, id, system, alert) => Ids.AddFromCall(kind, id, system, alert);
        Scanners.Add(vm);
        Tabs.Add(vm);
        RemoveScannerCommand.NotifyCanExecuteChanged();
        return vm;
    }

    public async ValueTask DisposeAsync()
    {
        FrequencyLists.SaveAll();
        await Remote.DisposeAsync();   // stop serving browsers before the scanners go away
        _bridge.Dispose();
        foreach (var s in Scanners.ToList()) await s.DisposeAsync();
        Aprs.Dispose();
        SignalFinder.Dispose();
        Ids.Dispose();
        await Uploads.DisposeAsync();
        Cleanup.Dispose();
        Notifier.Dispose();
    }
}
