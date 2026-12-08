using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows.Threading;
using ScannerMaster.App.ViewModels;
using ScannerMaster.Core;
using ScannerMaster.Remote;
using Uniden.Session;

namespace ScannerMaster.App;

/// <summary>
/// Implements the web server's backend on top of the app's view models. Reads and commands
/// run on the UI thread; change notifications fire from it and the server coalesces them.
/// </summary>
public sealed class RemoteBridge : IRemoteBackend, IDisposable
{
    private readonly MainViewModel _main;
    private readonly CallLog _log;
    private readonly Dispatcher _ui;
    private readonly HashSet<ScannerViewModel> _hooked = [];

    public RemoteBridge(MainViewModel main, CallLog log, Dispatcher ui)
    {
        _main = main;
        _log = log;
        _ui = ui;
        _main.Scanners.CollectionChanged += OnScannersCollectionChanged;
        foreach (var s in _main.Scanners) Hook(s);
        _main.Notifier.Shown += OnAlertShown;
    }

    public event Action? ScannersChanged;
    public event Action<RemoteCall>? CallLogged;
    public event Action<RemoteCall>? CallUpdated;
    public event Action<RemoteAlert>? Alert;

    private void OnAlertShown(string title, string text) => Alert?.Invoke(new RemoteAlert(DateTimeOffset.Now, title, text));

    /// <summary>A logged call's upload results or transcript changed: passes the new row on to the web remote.</summary>
    public void NotifyCallUpdated(long id)
    {
        if (CallUpdated is null) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (_log.Get(id) is { } lc) CallUpdated?.Invoke(ToRemote(lc));
            }
            catch (Exception ex)
            {
                AppLog.Warn($"Web remote: could not read call {id} to update it ({ex.Message})");
            }
        });
    }

    public Task<IReadOnlyList<RemoteScanner>> GetScannersAsync() =>
        _ui.InvokeAsync<IReadOnlyList<RemoteScanner>>(() => _main.Scanners.Select(ToRemote).ToList()).Task;

    public Task<RemoteResult> PressKeyAsync(string scannerId, string key, bool longPress) =>
        RunAsync(scannerId, vm => vm.RemoteKeyAsync(key, longPress));

    public Task<RemoteResult> SetLevelAsync(string scannerId, string kind, int value) =>
        RunAsync(scannerId, vm => vm.RemoteLevelAsync(kind, value));

    public Task<RemoteResult> TuneAsync(string scannerId, long hz, string? modulation) =>
        RunAsync(scannerId, vm => vm.RemoteTuneAsync(hz, modulation));

    public IDisposable? ListenToAudio(string scannerId, Action<ReadOnlyMemory<byte>, int> onAudio) =>
        _ui.Invoke(() => _main.Scanners.FirstOrDefault(s => s.Settings.Id == scannerId)?.TapAudio(onAudio));

    public IReadOnlyList<RemoteCall> GetCalls(string? scanner, string? filter, int limit) =>
        _log.Query(filter, limit, scanner: scanner).Select(ToRemote).ToList();

    public string? GetRecordingPath(long callId) => _log.Get(callId)?.AudioPath;

    private async Task<RemoteResult> RunAsync(string scannerId, Func<ScannerViewModel, Task<(bool Ok, string Message)>> action)
    {
        var task = await _ui.InvokeAsync(() =>
        {
            var vm = _main.Scanners.FirstOrDefault(s => s.Settings.Id == scannerId);
            return vm is null ? Task.FromResult((false, "No such scanner.")) : action(vm);
        });
        var (ok, message) = await task;
        return ok ? RemoteResult.Success(message) : RemoteResult.Fail(message);
    }

    private static RemoteScanner ToRemote(ScannerViewModel s) => new(
        s.Settings.Id, s.Name, s.StateText, s.IdentityText, s.IsConnected, s.IsReceiving,
        s.Mode, s.SystemName, s.DepartmentName, s.ChannelName, s.TalkgroupText, s.UnitText, s.ServiceType,
        s.FrequencyText, s.SiteText, s.RssiText, s.SignalText.Count(c => c == '▮'), s.P25Status,
        // The sticky display's "Scanning" mark rides in the overlay line, so the web remote shows it too.
        string.Join("  ", new[] { s.DisplayHeldText, s.OverlayText }.Where(t => t.Length > 0)),
        s.Volume, s.Squelch, s.SystemHold, s.DepartmentHold, s.ChannelHold, s.ChannelAvoided, s.Recording, s.AudioStatus);

    private static RemoteCall ToRemote(LoggedCall lc) =>
        ToRemote(lc.Id, lc.Scanner, lc.Call, lc.AudioPath) with { Upload = UploadText.Describe(lc.Upload), Transcript = lc.Transcript ?? "" };

    private static RemoteCall ToRemote(long id, string scanner, CallRecord c, string? audio) => new(
        id, scanner, c.Start, c.Duration?.TotalSeconds is { } secs ? Math.Round(secs, 1) : null,
        c.Channel ?? "", IdBook.Default.Label(IdKind.Talkgroup, c.TalkgroupId, c.System), IdBook.Default.Label(IdKind.Unit, c.UnitId, c.System), c.Department ?? "", c.ServiceType ?? "", c.MaxRssi,
        audio is not null && File.Exists(audio));

    private void OnScannersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var s in _main.Scanners) Hook(s);
        foreach (var gone in _hooked.Where(h => !_main.Scanners.Contains(h)).ToList()) Unhook(gone);
        ScannersChanged?.Invoke();
    }

    private void Hook(ScannerViewModel s)
    {
        if (!_hooked.Add(s)) return;
        s.PropertyChanged += OnScannerPropertyChanged;
        s.CallLogged += OnCallLogged;
    }

    private void Unhook(ScannerViewModel s)
    {
        s.PropertyChanged -= OnScannerPropertyChanged;
        s.CallLogged -= OnCallLogged;
        _hooked.Remove(s);
    }

    private void OnScannerPropertyChanged(object? sender, PropertyChangedEventArgs e) => ScannersChanged?.Invoke();

    private void OnCallLogged(ScannerViewModel s, CallRecord call, string? path, long id) =>
        CallLogged?.Invoke(ToRemote(id, s.LogName, call, path));

    public void Dispose()
    {
        _main.Scanners.CollectionChanged -= OnScannersCollectionChanged;
        _main.Notifier.Shown -= OnAlertShown;
        foreach (var s in _hooked.ToList()) Unhook(s);
    }
}
