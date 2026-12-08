using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;
using Uniden.Audio;
using Uniden.Session;

namespace ScannerMaster.App.ViewModels;

/// <summary>The Overview tab: a tile per scanner and the combined call log.</summary>
public sealed partial class OverviewViewModel : ObservableObject, IDisposable
{
    private const int MaxCalls = 300;
    private readonly MainViewModel _main;
    private readonly ClipPlayer _player = new();
    private RecentCall? _playing;
    private CallLog? _log;
    private int _reloadGeneration;

    public OverviewViewModel(MainViewModel main)
    {
        _main = main;
        _player.Finished += () => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_playing is not null) _playing.IsPlaying = false;
            _playing = null;
        });
    }

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "Overview";

    public ObservableCollection<ScannerViewModel> Scanners => _main.Scanners;

    /// <summary>Newest calls from every scanner (those matching <see cref="CallFilter"/>).</summary>
    public ObservableCollection<RecentCall> Calls { get; } = [];

    /// <summary>Shows only calls whose channel, department, system, talkgroup, unit, service or transcript has this.</summary>
    [ObservableProperty] private string _callFilter = "";

    /// <summary>"300 latest calls" or "12 calls match".</summary>
    [ObservableProperty] private string _callSummary = "";

    partial void OnCallFilterChanged(string value) => Reload();

    public IRelayCommand AddScannerCommand => _main.AddScannerCommand;

    public IRelayCommand<string> AddSimulatorCommand => _main.AddSimulatorCommand;

    /// <summary>Every model that can be simulated, for the picker beside Add simulator.</summary>
    public IReadOnlyList<Uniden.Simulator.SimModel> SimulatorModels => Uniden.Simulator.SimModels.All;

    [ObservableProperty]
    private Uniden.Simulator.SimModel _selectedSimulator = Uniden.Simulator.SimModels.All[1];

    public RemoteAccessViewModel Remote => _main.Remote;

    public RecordingCleanupViewModel Cleanup => _main.Cleanup;

    public SpeechToTextViewModel Speech => _main.Speech;

    public IRelayCommand ExportProfilesCommand => _main.ExportProfilesCommand;
    public IRelayCommand ImportProfilesCommand => _main.ImportProfilesCommand;
    public IRelayCommand BackupSettingsCommand => _main.BackupSettingsCommand;
    public IRelayCommand RestoreSettingsCommand => _main.RestoreSettingsCommand;

    /// <summary>Result of the last profile export/import.</summary>
    [ObservableProperty] private string _status = "";

    [RelayCommand]
    private void Open(ScannerViewModel? scanner)
    {
        if (scanner is not null) _main.SelectedTab = scanner;
    }

    internal void Load(CallLog log)
    {
        _log = log;
        Reload();
    }

    /// <summary>Reads the list again in the background (a big log mustn't freeze the window while typing a filter).</summary>
    private async void Reload()
    {
        if (_log is not { } log) return;
        var generation = ++_reloadGeneration;
        var filter = CallFilter.Trim();
        IReadOnlyList<LoggedCall> rows;
        try
        {
            rows = await Task.Run(() => log.Query(filter.Length == 0 ? null : filter, MaxCalls));
        }
        catch (Exception ex)
        {
            CallSummary = $"Could not read the call log: {ex.Message}";
            return;
        }
        if (generation != _reloadGeneration) return;
        Calls.Clear();
        foreach (var lc in rows) Calls.Add(RecentCall.FromLog(lc));
        UpdateSummary();
    }

    private void UpdateSummary() => CallSummary = CallFilter.Trim().Length == 0
        ? Calls.Count == 1 ? "1 latest call" : $"{Calls.Count:N0} latest calls"
        : Calls.Count == 1 ? "1 call matches" : $"{Calls.Count:N0}{(Calls.Count == MaxCalls ? "+" : "")} calls match";

    internal void Add(string scanner, CallRecord call, string? audioPath, long id)
    {
        var row = new RecentCall(call, audioPath) { Id = id, Scanner = scanner };
        if (CallFilter.Trim().Length > 0)
        {
            Reload();   // only the log knows whether it matches (the filter also searches transcripts)
            return;
        }
        Calls.Insert(0, row);
        while (Calls.Count > MaxCalls) Calls.RemoveAt(Calls.Count - 1);
        UpdateSummary();
    }

    /// <summary>A logged call's upload results or transcript changed.</summary>
    internal void ShowCallUpdate(long id, string? upload, string? transcript)
    {
        foreach (var c in Calls)
        {
            if (c.Id != id) continue;
            if (upload is not null) c.Upload = upload;
            if (transcript is not null) c.Transcript = transcript;
            return;
        }
    }

    [RelayCommand]
    private void PlayCall(RecentCall? call)
    {
        if (call?.AudioPath is null) return;
        if (_playing == call)
        {
            _player.Stop();
            return;
        }
        try
        {
            _player.Play(call.AudioPath);
            if (_playing is not null) _playing.IsPlaying = false;
            _playing = call;
            call.IsPlaying = true;
        }
        catch (Exception ex)
        {
            Status = $"Cannot play {System.IO.Path.GetFileName(call.AudioPath)}: {ex.Message}";
        }
    }

    public void Dispose() => _player.Dispose();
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
        Aprs = new AprsViewModel(ui, app, notifier: Notifier);
        Tabs.Add(Aprs);
        Ids = new IdsViewModel(this, app, Notifier);
        Tabs.Add(Ids);
        Uploads = new UploadsViewModel(app, ui, log);
        Uploads.CallUploadChanged += (id, text) => ShowCallUpdate(id, text, null);
        Tabs.Add(Uploads);
        Cleanup = new RecordingCleanupViewModel(app);
        Speech = new SpeechToTextViewModel(app, log, ui);
        Speech.Transcribed += (id, text) => ShowCallUpdate(id, null, text);
        foreach (var s in app.Scanners) AddTab(s);
        Overview.Load(log);
        _selectedTab = Scanners.Count == 1 ? Scanners[0] : Overview;

        _bridge = new RemoteBridge(this, log, ui);
        Remote = new RemoteAccessViewModel(app, _bridge);
    }

    private readonly RemoteBridge _bridge;

    /// <summary>
    /// A logged call's upload results or transcript changed (null = unchanged): shows it in the scanner's call log,
    /// the Overview and the web remote. UI thread.
    /// </summary>
    internal void ShowCallUpdate(long id, string? upload, string? transcript)
    {
        foreach (var s in Scanners) s.ShowCallUpdate(id, upload, transcript);
        Overview.ShowCallUpdate(id, upload, transcript);
        _bridge.NotifyCallUpdated(id);
    }

    /// <summary>Web remote access panel (shown on the Overview tab).</summary>
    public RemoteAccessViewModel Remote { get; }

    public OverviewViewModel Overview { get; }

    public FrequencyListsViewModel FrequencyLists { get; }

    public SignalFinderViewModel SignalFinder { get; }

    public AprsViewModel Aprs { get; }

    public IdsViewModel Ids { get; }

    public UploadsViewModel Uploads { get; }

    public RecordingCleanupViewModel Cleanup { get; }

    /// <summary>Speech to text for recorded calls (shown on the Overview tab).</summary>
    public SpeechToTextViewModel Speech { get; }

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

    /// <summary>Saves every setting (not passwords or API keys), the talkgroup and unit names and the band plans to one file.</summary>
    [RelayCommand]
    private void BackupSettings()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Back up settings",
            Filter = "Settings backup (*.smcbackup.zip)|*.smcbackup.zip",
            FileName = $"scanner-master-{DateTime.Now:yyyyMMdd}{SettingsBackup.Extension}",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            _app.Save();
            var what = SettingsBackup.Create(dlg.FileName, _app);
            Overview.Status = $"Backed up {what} to {dlg.FileName}. API keys and passwords aren't included.";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Overview.Status = $"Backup failed: {ex.Message}";
        }
    }

    /// <summary>Replaces every setting with a backup's; the app restarts to do it.</summary>
    [RelayCommand]
    private void RestoreSettings()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Restore settings",
            Filter = "Settings backup (*.smcbackup.zip)|*.smcbackup.zip;*.zip",
        };
        if (dlg.ShowDialog() != true) return;
        IReadOnlyList<string> scanners;
        try
        {
            scanners = SettingsBackup.Stage(dlg.FileName);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            Overview.Status = $"Can't restore that file: {ex.Message}";
            return;
        }
        if (MessageBox.Show($"Replace all settings with the backup's?\n\nScanners in it: {(scanners.Count == 0 ? "none" : string.Join(", ", scanners))}.\n\n" +
                "The app closes and opens again to do it (scanners disconnect for a moment). Logged calls and recordings stay as they are; " +
                "the settings from now are kept as settings.json.before-restore.", "Restore settings",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            try { System.IO.File.Delete(System.IO.Path.Combine(AppPaths.DataFolder, "restore-pending" + SettingsBackup.Extension)); }
            catch (System.IO.IOException) { }
            return;
        }
        SettingsBackup.RestartToRestore();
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
        vm.CallLogged += (s, call, path, id) =>
        {
            Overview.Add(s.LogName, call, path, id);
            Uploads.Heard(s.LogName, call, path, id);
            Speech.Heard(id, path);
        };
        vm.AprsReceived += (s, decoded, channel) => Aprs.Add(s.LogName, decoded, channel);
        vm.WatchHeard += (s, call, hits) => Ids.Heard(s.LogName, call, hits);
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
        await Speech.DisposeAsync();
        Cleanup.Dispose();
        Overview.Dispose();
        Notifier.Dispose();
    }
}
