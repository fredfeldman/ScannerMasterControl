using System.Collections.ObjectModel;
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

    public RemoteAccessViewModel Remote => _main.Remote;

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
    public string Talkgroup => Call.TalkgroupId ?? "";
    public string Unit => Call.UnitId ?? "";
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

    public ObservableCollection<ScannerViewModel> Scanners { get; } = [];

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

    [RelayCommand]
    private async Task RemoveScannerAsync(ScannerViewModel? scanner)
    {
        if (scanner is null || Scanners.Count <= 1) return;
        await scanner.DisposeAsync();
        Scanners.Remove(scanner);
        Tabs.Remove(scanner);
        _app.Scanners.Remove(scanner.Settings);
        _app.Save();
        SelectedTab = Overview;
    }

    private ScannerViewModel AddTab(ScannerSettings settings)
    {
        var vm = new ScannerViewModel(settings, _app, _log, _ui);
        vm.CallLogged += (s, call, _, _) => Overview.Add(s.Name, call);
        Scanners.Add(vm);
        Tabs.Add(vm);
        RemoveScannerCommand.NotifyCanExecuteChanged();
        return vm;
    }

    public async ValueTask DisposeAsync()
    {
        await Remote.DisposeAsync();   // stop serving browsers before the scanners go away
        _bridge.Dispose();
        foreach (var s in Scanners.ToList()) await s.DisposeAsync();
    }
}
