using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using ScannerMaster.Core;
using Uniden.Audio;
using Uniden.Audio.Rtsp;
using Uniden.Protocol;
using Uniden.Session;
using ScannerMaster.Drivers;
using Uniden.Simulator;
using Uniden.Simulator.Devices;
using Uniden.Transport;

namespace ScannerMaster.App.ViewModels;

/// <summary>One entry in the audio source picker.</summary>
public sealed record AudioOption(string Key, string Label, CaptureDevice? Device = null)
{
    public override string ToString() => Label;
}

/// <summary>
/// One scanner panel: connection, live display mirror, remote keys, volume/squelch, call log
/// (SQLite) with per-call recordings, audio monitor and a raw command console. Session events
/// arrive on background threads and are marshalled to the UI dispatcher here.
/// </summary>
public sealed partial class ScannerViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxConsoleLines = 1000;
    private const int MaxListedCalls = 500;
    private static readonly TimeSpan UserEditGrace = TimeSpan.FromSeconds(2);

    private readonly Dispatcher _ui;
    private readonly AppSettings _app;
    private readonly ScannerSettings _settings;
    private readonly CallLog _log;
    private readonly CallTracker _tracker = new();
    private readonly AudioController _audio = new();
    private readonly ClipPlayer _player = new();
    private ScannerSession? _session;
    private readonly StickyCalls _sticky;
    private RecentCall? _liveCall;
    private string? _livePath;
    private ScannerInfo? _lastCallInfo;
    private RecentCall? _playing;
    private bool _applyingStatus;
    private DateTime _lastUserLevelChange = DateTime.MinValue;

    public ScannerViewModel(ScannerSettings settings, AppSettings app, CallLog log, Dispatcher ui)
    {
        _settings = settings;
        _app = app;
        _log = log;
        _ui = ui;
        _name = settings.Name;
        _selectedFamily = ScannerFamily.Get(settings.Family);
        _baudRate = settings.BaudRate ?? _selectedFamily.DefaultBaud;
        _useNetwork = settings.UseNetwork && _selectedFamily.Network;
        _host = settings.Host;
        _server = settings.Server ?? "";
        _pushIntervalMs = settings.PushIntervalMs;
        _recordCalls = settings.RecordCalls;
        _listenAudio = settings.MonitorAudio;
        _recordingFolder = app.RecordingFolder;
        _stickyCallLog = settings.StickyCallLog;
        _stickyHangSeconds = Math.Clamp(settings.StickyHangSeconds, 0.5, 30);
        _stickyDisplay = settings.StickyDisplay;
        _sticky = new StickyCalls(_stickyCallLog, TimeSpan.FromSeconds(_stickyHangSeconds));

        _tracker.CallStarted += OnCallStarted;
        _tracker.CallUpdated += c =>
        {
            _liveCall?.Apply(_sticky.Update(c));
            CheckWatch(c);
        };
        _tracker.CallEnded += OnCallEnded;
        _audio.StatusChanged += s => AudioStatus = s;
        _audio.AprsDecoded += d => _ui.BeginInvoke(() => OnAprsDecoded(d));
        _decodeAprs = settings.DecodeAprs;
        _player.Finished += () => Post(() =>
        {
            if (_playing is not null) _playing.IsPlaying = false;
            _playing = null;
        });

        // The opening hint suits the scanner type (the "Serial Port" USB mode is a Uniden SDS setting).
        if (!IsSdsFamily)
            _statusMessage = IsTcpFamily
                ? "Enter the server address, then press Connect."
                : "Choose the port and the baud rate the scanner is set to, then press Connect.";
        if (IsSimulated) _statusMessage = $"Simulated {settings.Simulator}: press Connect. No hardware is needed; calls, lists and audio are made up.";
        RefreshPorts();
        RefreshAudioOptions();
        ReloadCalls();
    }

    public ScannerSettings Settings => _settings;

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => Name;

    /// <summary>
    /// The name calls, packets and uploads are recorded under: the saved name, which changes only once a rename is
    /// accepted (Name already holds what was typed while the rename is being checked).
    /// </summary>
    public string LogName => _settings.Name;

    /// <summary>Tab title; also the scanner name stored with each logged call.</summary>
    [ObservableProperty] private string _name;

    partial void OnNameChanged(string value)
    {
        var trimmed = value.Trim();
        var old = _settings.Name;
        if (trimmed.Length == 0 || trimmed == old) return;
        // Calls are logged under the scanner's name, so two scanners can't share one, and a rename takes the calls along.
        if (_app.Scanners.Any(s => !ReferenceEquals(s, _settings) && string.Equals(s.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"Another scanner is already called \"{trimmed}\". Choose a different name.";
            _ui.BeginInvoke(() => Name = old);
            return;
        }
        // Calls from a scanner removed earlier may still be logged under the new name; renaming would mix them in.
        int already;
        try { already = _log.Count(trimmed); } catch (Exception ex) { AppLog.Error("Counting calls for the new name failed", ex); already = 0; }
        if (already > 0 && System.Windows.MessageBox.Show(
                $"The call log already has {already:N0} call(s) under \"{trimmed}\", from a scanner removed earlier.\n\nRename anyway? Those calls will show in this scanner's log together with its own.",
                "Rename scanner", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning) != System.Windows.MessageBoxResult.Yes)
        {
            _ui.BeginInvoke(() => Name = old);
            return;
        }
        _settings.Name = trimmed;
        _app.Save();
        try
        {
            var moved = _log.RenameScanner(old, trimmed);
            if (moved > 0) StatusMessage = $"Renamed to {trimmed}; its {moved:N0} logged call(s) moved with it.";
        }
        catch (Exception ex)
        {
            AppLog.Error("Renaming the scanner's calls failed", ex);
            StatusMessage = $"Renamed, but its earlier calls are still logged as \"{old}\" ({ex.Message}).";
        }
        ReloadCalls();
    }

    /// <summary>Raised after a finished call is written to the log.</summary>
    public event Action<ScannerViewModel, CallRecord, string?, long>? CallLogged;

    // ------------------------------------------------------------------ connection

    public ObservableCollection<SerialPortInfo> Ports { get; } = [];

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private SerialPortInfo? _selectedPort;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand)), NotifyPropertyChangedFor(nameof(UseUsb), nameof(ShowPorts))]
    private bool _useNetwork;

    public bool UseUsb
    {
        get => !UseNetwork;
        set => UseNetwork = !value;
    }

    /// <summary>Which remote-control protocol the scanner speaks.</summary>
    public IReadOnlyList<ScannerFamily.Info> Families => ScannerFamily.All;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSdsFamily), nameof(ShowBaud), nameof(IsTcpFamily), nameof(ShowPorts), nameof(ServerHint))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private ScannerFamily.Info _selectedFamily;

    partial void OnSelectedFamilyChanged(ScannerFamily.Info? oldValue, ScannerFamily.Info newValue)
    {
        if (!newValue.Network) UseNetwork = false;
        if (oldValue is null || BaudRate == oldValue.DefaultBaud) BaudRate = newValue.DefaultBaud;
        RefreshAudioOptions();
    }

    /// <summary>Uniden SDS / HomePatrol: network control, favorites lists and the RTSP stream are available.</summary>
    public bool IsSdsFamily => SelectedFamily.Key == ScannerFamily.UnidenSds;

    /// <summary>Reached over TCP (rigctld, SDR programs): a server address instead of a COM port.</summary>
    public bool IsTcpFamily => SelectedFamily.TcpPort is not null;

    public bool ShowBaud => !IsSdsFamily && !IsTcpFamily;

    public bool ShowPorts => !UseNetwork && !IsTcpFamily;

    public string ServerHint => $"Server address, e.g. 127.0.0.1:{SelectedFamily.TcpPort ?? 4532} (rigctld and SDR++: 4532, gqrx: 7356)";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    private string _server = "";

    public IReadOnlyList<int> BaudRates { get; } = [4800, 9600, 19200, 38400, 57600, 115200];

    [ObservableProperty] private int _baudRate;

    /// <summary>Connection fields are editable only while no session exists.</summary>
    public bool CanEditConnection => _session is null;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(FindScannerCommand))]
    private string _host = "";

    [ObservableProperty]
    private int _pushIntervalMs = 500;

    partial void OnPushIntervalMsChanged(int value)
    {
        var ok = Math.Clamp(value, 100, 5000);
        if (ok == value) return;
        StatusMessage = $"The update interval is 100 to 5000 ms; set to {ok} ms.";
        _ui.BeginInvoke(() => PushIntervalMs = ok);
    }

    private static readonly HashSet<string> ConnectionFields =
        [nameof(UseNetwork), nameof(SelectedFamily), nameof(BaudRate), nameof(Host), nameof(Server), nameof(SelectedPort), nameof(PushIntervalMs)];
    private DispatcherTimer? _saveConnection;

    /// <summary>Connection settings are saved a moment after they're changed, not only on Connect.</summary>
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not null && ConnectionFields.Contains(e.PropertyName)) ScheduleConnectionSave();
    }

    private void ScheduleConnectionSave()
    {
        if (!_ui.CheckAccess())
        {
            _ui.BeginInvoke(ScheduleConnectionSave);
            return;
        }
        _saveConnection ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) =>
        {
            _saveConnection!.Stop();
            SaveSettings();
        }, _ui);
        _saveConnection.Stop();
        _saveConnection.Start();
    }

    /// <summary>The Options panel (recording, listening, APRS, sticky call log and display, update interval) is open.</summary>
    [ObservableProperty] private bool _showOptions;

    /// <summary>What's switched on in the Options panel, shown beside its button: "Recording · Listening · Sticky calls".</summary>
    public string OptionsSummary => string.Join(" · ", new[]
    {
        RecordCalls ? "Recording" : null,
        ListenAudio ? "Listening" : null,
        DecodeAprs ? "APRS" : null,
        StickyCallLog ? "Sticky calls" : null,
        StickyDisplay ? "Sticky display" : null,
    }.Where(x => x is not null));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConnected), nameof(IsActive), nameof(StateText))]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(DisconnectCommand), nameof(SendConsoleCommand), nameof(KeyCommand), nameof(LongKeyCommand), nameof(LoadListsCommand), nameof(RefreshQuickKeysCommand),
        nameof(HoldNodeCommand), nameof(JumpToNodeCommand), nameof(AvoidNodeCommand), nameof(AvoidNodeForNowCommand), nameof(UnavoidNodeCommand))]
    private ConnectionState _state = ConnectionState.Disconnected;

    public bool IsConnected => State == ConnectionState.Connected;

    /// <summary>A session exists (connected or trying to).</summary>
    public bool IsActive => _session is not null;

    public string StateText => State switch
    {
        ConnectionState.Connected => "Connected",
        ConnectionState.Connecting => "Connecting…",
        ConnectionState.Reconnecting => "Reconnecting…",
        _ => "Disconnected",
    };

    [ObservableProperty] private string _identityText = "";
    [ObservableProperty] private string _statusMessage = "Choose a port and connect. Scanner USB mode must be \"Serial Port\".";

    [RelayCommand]
    private void RefreshPorts()
    {
        var current = SelectedPort?.PortName ?? _settings.SerialPort;
        Ports.Clear();
        foreach (var p in SerialPortDiscovery.List()) Ports.Add(p);
        SelectedPort = Ports.FirstOrDefault(p => p.PortName == current)
                       ?? Ports.FirstOrDefault(p => p.IsUniden)
                       ?? Ports.FirstOrDefault();
    }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(FindScannerCommand))]
    private bool _isSearching;

    private bool CanFindScanner() => !IsSearching && _session is null;

    /// <summary>Sweeps local subnets for an SDS200 and fills in its IP.</summary>
    [RelayCommand(CanExecute = nameof(CanFindScanner))]
    private async Task FindScannerAsync()
    {
        IsSearching = true;
        StatusMessage = "Searching the local network for SDS200s…";
        try
        {
            var found = await NetworkDiscovery.FindAsync(TimeSpan.FromSeconds(2));
            if (found.Count == 0)
            {
                StatusMessage = "No SDS200 answered. Check it is on the same subnet (scanner Menu > Settings > Network).";
                return;
            }
            Host = found[0].Address.ToString();
            StatusMessage = $"Found {string.Join(", ", found.Select(f => $"{f.Model} at {f.Address}"))}.";
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException)
        {
            StatusMessage = $"Search failed: {ex.Message}";
        }
        finally
        {
            IsSearching = false;
        }
    }

    private SimulatedScanner? _simulator;

    /// <summary>A made-up scanner run inside the app (see <see cref="ScannerSettings.Simulator"/>).</summary>
    public bool IsSimulated => _settings.Simulator is not null;

    public string SimulatorText => IsSimulated ? $"Simulated {_settings.Simulator} (no hardware)" : "";

    /// <summary>One simulated scanner per tab, shared by its connection and its audio so they stay in step.</summary>
    private SimulatedScanner Simulator => _simulator ??= new SimulatedScanner(_settings.Simulator ?? SimulatedScanner.Sds200) { KeyUpGaps = true };

    private string ConnectionTarget => IsSimulated ? $"sim://{_settings.Simulator}"
        : IsTcpFamily ? $"tcp://{Server.Trim()}"
        : UseNetwork ? $"udp://{Host.Trim()}" : SelectedPort?.PortName ?? "";

    private bool CanConnect() =>
        _session is null && (IsSimulated
            || (IsTcpFamily ? !string.IsNullOrWhiteSpace(Server)
                : UseNetwork ? !string.IsNullOrWhiteSpace(Host) : SelectedPort is not null));

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        var sim = IsSimulated ? Simulator : null;
        var family = SelectedFamily.Key;
        var port = SelectedPort?.PortName;
        var baud = BaudRate;
        ScannerSession session;
        if (sim is not null)
        {
            session = sim.Info.Family == ScannerFamily.UnidenSds
                ? new ScannerSession(() => new SimulatorTransport(sim))
                : new ScannerSession(() => ScannerFamily.CreateBridge(sim.Info.Family, SimulatedDevices.Create(sim)!)!);
        }
        else if (IsTcpFamily)
        {
            var server = Server.Trim();
            session = new ScannerSession(() => ScannerFamily.CreateBridge(family, ScannerFamily.OpenTcp(family, server))!);
        }
        else if (family != ScannerFamily.UnidenSds)
        {
            session = new ScannerSession(() => ScannerFamily.CreateBridge(family, ScannerFamily.OpenSerial(family, port!, baud))!);
        }
        else
        {
            session = UseNetwork ? ScannerSession.Network(Host.Trim()) : ScannerSession.Serial(port!);
        }

        session.StateChanged += s => Post(() => OnStateChanged(session, s));
        session.StatusReceived += info => Post(() => ApplyStatus(info));
        session.FrameReceived += f => Post(() => OnFrame(f));
        session.LineSent += (_, line) => Post(() => AppendConsole($">> {line}"));
        session.ConnectionFailed += ex => Post(() => OnConnectionFailed(session, ex));

        _session = session;
        NotifySessionChanged();
        SaveSettings();

        await session.SetPushIntervalAsync(_settings.PushIntervalMs);
        session.Start();
        StatusMessage = $"Connecting to {ConnectionTarget}…";
        StartAudio();
    }

    private bool CanDisconnect() => _session is not null;

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        var session = _session;
        if (session is null) return;
        _session = null;
        await session.StopAsync();
        await session.DisposeAsync();
        _tracker.Flush(DateTimeOffset.UtcNow);
        CloseStickyLine();
        await _audio.StopAsync();
        State = ConnectionState.Disconnected;
        IdentityText = "";
        ClearDisplay();
        NotifySessionChanged();
        StatusMessage = "Disconnected.";
        AppLog.Info($"[{Name}] Disconnected by user ({session.PushesReceived} status updates, {session.Reconnects} reconnects this session)");
    }

    private void NotifySessionChanged()
    {
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(CanEditConnection));
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
        FindScannerCommand.NotifyCanExecuteChanged();
    }

    private void SaveSettings()
    {
        _settings.UseNetwork = UseNetwork;
        _settings.Family = IsSdsFamily ? null : SelectedFamily.Key;
        _settings.BaudRate = IsSdsFamily || BaudRate == SelectedFamily.DefaultBaud ? null : BaudRate;
        _settings.Host = Host.Trim();
        _settings.Server = string.IsNullOrWhiteSpace(Server) ? null : Server.Trim();
        _settings.SerialPort = SelectedPort?.PortName ?? _settings.SerialPort;
        _settings.PushIntervalMs = Math.Clamp(PushIntervalMs, 100, 5000);
        _settings.AudioSource = SelectedAudio?.Key ?? "none";
        _settings.RecordCalls = RecordCalls;
        _settings.MonitorAudio = ListenAudio;
        _app.RecordingFolder = RecordingFolder;
        _app.Save();
    }

    private void OnStateChanged(ScannerSession session, ConnectionState s)
    {
        if (!ReferenceEquals(session, _session)) return; // late event from a stopped session
        State = s;
        var target = ConnectionTarget is { Length: > 0 } t ? t : session.Endpoint;
        AppLog.Info($"[{Name}] {s} {target}" +
                    (s == ConnectionState.Connected ? $" ({session.Identity})" : session.LastError is { } err ? $": {err.Message}" : ""));
        switch (s)
        {
            case ConnectionState.Connected:
                IdentityText = session.Identity?.ToString() ?? "";
                StatusMessage = $"Connected to {session.Identity} on {session.Endpoint}.";
                _lastFailure = null;
                _ = RefreshQuickKeysAsync();
                break;
            case ConnectionState.Reconnecting:
                _tracker.Flush(DateTimeOffset.UtcNow);
                CloseStickyLine();
                StatusMessage = $"Connection lost{Reason(session)}. Retrying…";
                break;
            case ConnectionState.Connecting when session.LastError is not null:
                StatusMessage = $"Cannot connect{Reason(session)}. Retrying…";
                break;
        }
    }

    private string? _lastFailure;

    /// <summary>Shows and logs why a connection attempt failed (once per distinct reason, not every retry).</summary>
    private void OnConnectionFailed(ScannerSession session, Exception ex)
    {
        if (!ReferenceEquals(session, _session)) return;
        StatusMessage = $"{(State == ConnectionState.Connected ? "Connection lost" : "Cannot connect")}: {ex.Message} Retrying…";
        if (ex.Message == _lastFailure) return;
        _lastFailure = ex.Message;
        AppLog.Warn($"[{Name}] connection attempt failed: {ex.Message}");
    }

    private static string Reason(ScannerSession s) => s.LastError is { } e ? $": {e.Message}" : "";

    // ------------------------------------------------------------------ audio

    public ObservableCollection<AudioOption> AudioOptions { get; } = [];

    [ObservableProperty] private AudioOption? _selectedAudio;

    /// <summary>Write a WAV per call (needs an audio source).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OptionsSummary))] private bool _recordCalls;

    /// <summary>Play the audio source through the PC speakers.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OptionsSummary))] private bool _listenAudio;

    [ObservableProperty] private string _recordingFolder = "";

    [ObservableProperty] private string _audioStatus = "Audio off";

    partial void OnAudioStatusChanged(string value) => AppLog.Info($"[{Name}] {value}");

    [RelayCommand]
    private void RefreshAudioOptions()
    {
        var current = SelectedAudio?.Key ?? _settings.AudioSource;
        AudioOptions.Clear();
        AudioOptions.Add(new AudioOption("none", "No audio"));
        if (IsSimulated)
        {
            AudioOptions.Add(new AudioOption("sim", "Simulated audio (voice and APRS)"));
            SelectedAudio = AudioOptions.FirstOrDefault(o => o.Key == current) ?? AudioOptions[^1];
            return;
        }
        if (IsSdsFamily) AudioOptions.Add(new AudioOption("network", "SDS200 network stream (RTSP)"));
        try
        {
            foreach (var d in LineInAudioSource.Devices())
                AudioOptions.Add(new AudioOption($"linein:{d.Name}", $"Line in: {d.Name}", d));
        }
        catch (Exception ex)
        {
            AudioStatus = $"Cannot list recording devices: {ex.Message}";
        }
        SelectedAudio = AudioOptions.FirstOrDefault(o => o.Key == current) ?? AudioOptions[0];
    }

    partial void OnSelectedAudioChanged(AudioOption? value)
    {
        if (_session is null) return;
        _ = RestartAudioAsync();
    }

    private async Task RestartAudioAsync()
    {
        await _audio.StopAsync();
        StartAudio();
        SaveSettings();
    }

    partial void OnRecordCallsChanged(bool value)
    {
        _audio.SetRecording(value, RecordingFolder);
        _settings.RecordCalls = value;
        _app.Save();
    }

    /// <summary>Decode APRS (1200-baud packet) from the audio source.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OptionsSummary))] private bool _decodeAprs;

    [ObservableProperty] private string _aprsStatus = "";

    private int _aprsCount;

    /// <summary>An APRS packet was decoded: the scanner, the packet and the channel it came in on.</summary>
    public event Action<ScannerViewModel, ScannerMaster.Aprs.AprsDecoded, string>? AprsReceived;

    partial void OnDecodeAprsChanged(bool value)
    {
        _audio.SetAprs(value);
        _settings.DecodeAprs = value;
        _app.Save();
        AprsStatus = value ? (_aprsCount == 0 ? "APRS: listening" : AprsStatus) : "";
    }

    private void OnAprsDecoded(ScannerMaster.Aprs.AprsDecoded d)
    {
        var channel = string.Join(" ", new[] { ChannelName, FrequencyText }.Where(s => s.Length > 0 && s != "Scanning…"));
        _aprsCount++;
        AprsStatus = $"APRS: {_aprsCount} packet{(_aprsCount == 1 ? "" : "s")}, last {d.Frame.Source} {DateTime.Now:HH:mm:ss}";
        AprsReceived?.Invoke(this, d, channel);
    }

    partial void OnListenAudioChanged(bool value)
    {
        _audio.SetListening(value);
        _settings.MonitorAudio = value;
        _app.Save();
    }

    private void StartAudio()
    {
        var option = SelectedAudio;
        if (option is null || option.Key == "none")
        {
            AudioStatus = "Audio off";
            return;
        }

        Func<IAudioSource> factory;
        if (option.Key == "sim")
        {
            var sim = Simulator;
            factory = () => new SimulatedAudioSource(sim);
        }
        else if (option.Key == "network")
        {
            if (string.IsNullOrWhiteSpace(Host))
            {
                AudioStatus = "Network audio needs the SDS200's IP address (Find or type it).";
                return;
            }
            var uri = RtspAudioSource.ScannerUri(Host.Trim());
            factory = () => new RtspAudioSource(uri);
        }
        else if (option.Device is { } device)
        {
            factory = () => new LineInAudioSource(device);
        }
        else
        {
            return;
        }
        _audio.Start(factory, RecordingFolder, RecordCalls, ListenAudio, DecodeAprs);
        if (DecodeAprs && _aprsCount == 0) AprsStatus = "APRS: listening";
    }

    [RelayCommand]
    private void ChooseRecordingFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Folder for call recordings", InitialDirectory = Directory.Exists(RecordingFolder) ? RecordingFolder : null };
        if (dlg.ShowDialog() != true) return;
        RecordingFolder = dlg.FolderName;
        _audio.SetRecording(RecordCalls, RecordingFolder);
        SaveSettings();
    }

    [RelayCommand]
    private void OpenRecordingFolder()
    {
        Directory.CreateDirectory(RecordingFolder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{RecordingFolder}\"") { UseShellExecute = true });
    }

    // ------------------------------------------------------------------ display mirror

    [ObservableProperty] private string _mode = "";
    [ObservableProperty] private string _systemName = "";
    [ObservableProperty] private string _departmentName = "";
    [ObservableProperty] private string _channelName = "";
    [ObservableProperty] private string _talkgroupText = "";
    [ObservableProperty] private string _unitText = "";
    [ObservableProperty] private string _serviceType = "";
    [ObservableProperty] private string _frequencyText = "";
    [ObservableProperty] private string _siteText = "";
    [ObservableProperty] private string _rssiText = "";
    [ObservableProperty] private string _overlayText = "";
    [ObservableProperty] private string _p25Status = "";
    [ObservableProperty] private string _signalText = "";
    [ObservableProperty] private bool _isReceiving;
    [ObservableProperty] private bool _systemHold;
    [ObservableProperty] private bool _departmentHold;
    [ObservableProperty] private bool _channelHold;
    [ObservableProperty] private bool _channelAvoided;
    [ObservableProperty] private bool _recording;
    [ObservableProperty] private bool _keyLock;
    [ObservableProperty] private bool _attenuator;
    [ObservableProperty] private int _volume;
    [ObservableProperty] private int _squelch;

    /// <summary>Sticky display: keep the last call on the display between calls, marked "Scanning".</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OptionsSummary))] private bool _stickyDisplay;

    partial void OnStickyDisplayChanged(bool value)
    {
        _settings.StickyDisplay = value;
        _app.Save();
        if (!value) DisplayHeldText = "";
    }

    /// <summary>
    /// "SCANNING · last call 12:03:05" while the sticky display shows the last call instead of what the scanner
    /// shows now; empty otherwise.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDisplayHeld))]
    private string _displayHeldText = "";

    public bool IsDisplayHeld => DisplayHeldText.Length > 0;

    private void ApplyStatus(ScannerInfo info)
    {
        if (_session is null) return;
        _tracker.Observe(info);
        if (_sticky.Expire(info.Received, info) is { } line) LogLine(line);

        // Sticky display: the call fields come from the last snapshot that was receiving, until a new call opens the squelch.
        var call = info;
        if (info.IsReceiving) _lastCallInfo = info;
        else if (StickyDisplay && _lastCallInfo is { } last && !StillOn(info, last)) call = last;
        DisplayHeldText = ReferenceEquals(call, info) ? "" : $"SCANNING · last call {_lastCallInfo!.Received.ToLocalTime():HH:mm:ss}";

        Mode = info.Mode ?? "";
        SystemName = call.System?.Name ?? "";
        DepartmentName = call.Department?.Index is null ? "" : call.Department?.Name ?? "";
        ChannelName = call.ChannelName ?? (call.IsReceiving ? "(unknown channel)" : "Scanning…");
        TalkgroupText = call.TalkgroupId is { } tg ? $"TGID {IdBook.Default.Label(IdKind.Talkgroup, tg, call.System?.Name)}" : "";
        UnitText = call.UnitIdValue is { } uid ? $"UID {IdBook.Default.Label(IdKind.Unit, uid, call.System?.Name)}" : "";
        ServiceType = call.ServiceType ?? "";
        FrequencyText = call.FrequencyHz is { } hz ? $"{hz / 1e6:F5} MHz {call.Modulation}".TrimEnd() : "";
        SiteText = call.Site?.Name is { } site ? $"Site: {site}" : "";
        RssiText = info.Rssi is { } r ? $"{r} dBm" : "";
        P25Status = info.P25Status ?? "";
        OverlayText = string.Join("  ", info.ViewText);
        var bars = Math.Clamp(info.SignalBars ?? 0, 0, 5);
        SignalText = new string('▮', bars) + new string('▯', 5 - bars);
        IsReceiving = info.IsReceiving;

        SystemHold = info.System?.Hold == true;
        DepartmentHold = info.Department?.Hold == true;
        ChannelHold = info.Channel?.Hold == true;
        ChannelAvoided = info.Channel?.Avoid == true;
        Recording = info.Recording == true;
        KeyLock = info.KeyLock == true;
        Attenuator = info.Attenuator == true;

        // Don't fight the user's slider while their change is in flight.
        if (DateTime.UtcNow - _lastUserLevelChange > UserEditGrace)
        {
            _applyingStatus = true;
            try
            {
                if (info.Volume is { } v) Volume = v;
                if (info.Squelch is { } s) Squelch = s;
            }
            finally
            {
                _applyingStatus = false;
            }
        }
    }

    /// <summary>The scanner still shows the channel of the last call (its delay time): nothing to hold.</summary>
    private static bool StillOn(ScannerInfo now, ScannerInfo last) =>
        now.ChannelName is not null && now.ChannelName == last.ChannelName && now.System?.Name == last.System?.Name;

    private void ClearDisplay()
    {
        Mode = SystemName = DepartmentName = ChannelName = TalkgroupText = UnitText = ServiceType = "";
        FrequencyText = SiteText = RssiText = OverlayText = P25Status = SignalText = "";
        IsReceiving = SystemHold = DepartmentHold = ChannelHold = ChannelAvoided = Recording = KeyLock = Attenuator = false;
        DisplayHeldText = "";
        _lastCallInfo = null;
    }

    partial void OnVolumeChanged(int value)
    {
        if (_applyingStatus) return;
        _lastUserLevelChange = DateTime.UtcNow;
        _ = RunCommandAsync(UnidenCommands.SetVolume(value), $"Volume {value}");
    }

    partial void OnSquelchChanged(int value)
    {
        if (_applyingStatus) return;
        _lastUserLevelChange = DateTime.UtcNow;
        _ = RunCommandAsync(UnidenCommands.SetSquelch(value), $"Squelch {value}");
    }

    // ------------------------------------------------------------------ keys

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task KeyAsync(string code) => RunCommandAsync(UnidenCommands.Key(code), $"Key {Describe(code)}");

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task LongKeyAsync(string code) => RunCommandAsync(UnidenCommands.Key(code, KeyMode.Long), $"Long-press {Describe(code)}");

    private static string Describe(string code) => code switch
    {
        ScannerKeys.Menu => "Menu",
        ScannerKeys.Function => "Func",
        ScannerKeys.Avoid => "Avoid",
        ScannerKeys.Replay => "Replay",
        ScannerKeys.System => "System",
        ScannerKeys.Department => "Department",
        ScannerKeys.Channel => "Channel",
        ScannerKeys.Enter => "E/Yes",
        ScannerKeys.Dot => "./No",
        ScannerKeys.KnobLeft => "Knob left",
        ScannerKeys.KnobRight => "Knob right",
        ScannerKeys.KnobPush => "Knob push",
        _ => code,
    };

    private async Task RunCommandAsync(string command, string label)
    {
        var (ok, message) = await ExecuteCommandAsync(command, label);
        if (!ok && State != ConnectionState.Connected) StatusMessage = $"{label}: {message}";
    }

    /// <summary>A scanner reply in words for the status bar ("KEY,OK" → "done"); other replies are shown as they are.</summary>
    internal static string DescribeReply(string raw)
    {
        var last = raw.Split(',')[^1].Trim();
        return last switch
        {
            "OK" => "done",
            "NG" => "the scanner refused it (NG: not possible in its current mode)",
            "ERR" => "the scanner didn't understand the command (ERR)",
            _ => raw,
        };
    }

    /// <summary>Sends a command and reports the outcome in the status bar. Call on the UI thread.</summary>
    private async Task<(bool Ok, string Message)> ExecuteCommandAsync(string command, string label)
    {
        var session = _session;
        if (session is null || State != ConnectionState.Connected) return (false, $"{Name} is not connected.");
        try
        {
            var reply = await session.QueryPlainAsync(command);
            StatusMessage = $"{label}: {DescribeReply(reply.Raw)}";
            return (true, reply.Raw);
        }
        catch (Exception ex) when (ex is ScannerCommandException or TimeoutException or ScannerNotConnectedException)
        {
            StatusMessage = $"{label} failed: {ex.Message}";
            AppLog.Warn($"[{Name}] {command} failed: {ex.Message}");
            return (false, ex.Message);
        }
    }

    // ------------------------------------------------------------------ signal finder

    /// <summary>
    /// Holds the scanner on <paramref name="hz"/> (QSH) and reports the tone, NAC and mode it hears there.
    /// The modulation goes only to bridged scanners (an SDS's QSH takes just the frequency).
    /// </summary>
    public Task<ListenResult> ListenAsync(long hz, string? modulation, TimeSpan duration, IProgress<ListenResult>? progress, CancellationToken ct)
    {
        var session = _session;
        if (session is null || State != ConnectionState.Connected) throw new ScannerNotConnectedException($"{Name} is not connected.");
        StatusMessage = $"Signal finder: holding on {hz / 1e6:0.0000} MHz. Set it scanning again when done.";
        AppLog.Info($"[{Name}] Listen on {hz} Hz ({modulation ?? "scanner's mode"}) for the signal finder");
        return FrequencyListener.ListenAsync(session, hz, IsSdsFamily ? null : modulation, duration, progress, ct);
    }

    // ------------------------------------------------------------------ web remote (call on the UI thread)

    public Task<(bool Ok, string Message)> RemoteKeyAsync(string key, bool longPress) =>
        ExecuteCommandAsync(UnidenCommands.Key(key, longPress ? KeyMode.Long : KeyMode.Press),
            $"Remote {(longPress ? "long-press" : "key")} {Describe(key)}");

    /// <summary>Holds the scanner on a frequency from the web remote (QSH; the modulation only goes to bridged scanners).</summary>
    public Task<(bool Ok, string Message)> RemoteTuneAsync(long hz, string? modulation) =>
        ExecuteCommandAsync(UnidenCommands.QuickSearchHold(hz, IsSdsFamily ? null : modulation),
            $"Remote tune {hz / 1e6:0.0000} MHz{(modulation is null ? "" : " " + modulation)}");

    /// <summary>The scanner's audio for the web remote; null when it has no audio source running.</summary>
    public IDisposable? TapAudio(Action<ReadOnlyMemory<byte>, int> onAudio) => _audio.Tap(onAudio);

    public Task<(bool Ok, string Message)> RemoteLevelAsync(string kind, int value)
    {
        // Hold off slider updates from the status stream briefly, as for a local change.
        _lastUserLevelChange = DateTime.UtcNow;
        return kind == "volume"
            ? ExecuteCommandAsync(UnidenCommands.SetVolume(value), $"Remote volume {value}")
            : ExecuteCommandAsync(UnidenCommands.SetSquelch(value), $"Remote squelch {value}");
    }

    // ------------------------------------------------------------------ call log

    public ObservableCollection<RecentCall> Calls { get; } = [];

    /// <summary>Text filter over channel/department/system/TGID/unit/service.</summary>
    [ObservableProperty] private string _callFilter = "";

    [ObservableProperty] private string _callLogSummary = "";

    partial void OnCallFilterChanged(string value) => ReloadCalls();

    private int _reloadGeneration;
    private int _totalCalls;
    private int _arrived;   // calls logged since the app started; tells a reload that one came in while it read

    /// <summary>Reads the call log in the background (a big log or a slow disk mustn't freeze the window).</summary>
    private void ReloadCalls() => ReloadCallsAsync(retry: true);

    private async void ReloadCallsAsync(bool retry)
    {
        var generation = ++_reloadGeneration;
        var (filter, name) = (CallFilter, LogName);
        var arrived = _arrived;
        List<LoggedCall> rows;
        int total;
        try
        {
            (rows, total) = await Task.Run(() => (_log.Query(filter, MaxListedCalls, scanner: name).ToList(), _log.Count(name)));
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read the call log: {ex.Message}";
            AppLog.Error($"[{Name}] could not read the call log", ex);
            return;
        }
        if (generation != _reloadGeneration) return;   // a newer search has started
        // A call logged while reading may be missing from the rows or the count: read once more.
        if (retry && _arrived != arrived) { ReloadCallsAsync(retry: false); return; }
        Calls.Clear();
        foreach (var lc in rows) Calls.Add(RecentCall.FromLog(lc));
        if (_liveCall is not null && string.IsNullOrWhiteSpace(CallFilter)) Calls.Insert(0, _liveCall);
        _totalCalls = total;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var total = _totalCalls;
        CallLogSummary = string.IsNullOrWhiteSpace(CallFilter)
            ? $"{total} calls logged"
            : $"{Calls.Count}{(Calls.Count == MaxListedCalls ? "+" : "")} of {total} calls match";
    }

    /// <summary>
    /// Sticky call log: a transmission on the same system and talkgroup or channel within the scanner's delay time
    /// continues the last line (and its recording) instead of adding one.
    /// </summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OptionsSummary))] private bool _stickyCallLog;

    partial void OnStickyCallLogChanged(bool value)
    {
        _settings.StickyCallLog = value;
        _app.Save();
        _sticky.Enabled = value;
        if (!value && _sticky.IsHanging) CloseStickyLine();
    }

    /// <summary>The scanner's delay time in seconds (no status reports it): how long a sticky line stays open.</summary>
    [ObservableProperty] private double _stickyHangSeconds;

    partial void OnStickyHangSecondsChanged(double value)
    {
        var seconds = Math.Clamp(double.IsFinite(value) ? value : 2, 0.5, 30);
        _settings.StickyHangSeconds = seconds;
        _app.Save();
        _sticky.HangTime = TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Raised (on the UI thread) when a call's talkgroup or unit is one the user watches; once per ID per call.</summary>
    public event Action<ScannerViewModel, CallRecord, IReadOnlyList<IdEntry>>? WatchHeard;

    /// <summary>The user asked to name or watch a call's talkgroup or unit: kind, ID, system, and whether to watch it.</summary>
    public event Action<IdKind, string, string?, bool>? AddId;

    private readonly HashSet<string> _watchAlerted = [];

    private void CheckWatch(CallRecord call)
    {
        var hits = IdBook.Default.AlertsFor(call.TalkgroupId, call.UnitId, call.System)
            .Where(h => _watchAlerted.Add(h.Key + "|" + (h.Kind == IdKind.Talkgroup ? call.TalkgroupId : call.UnitId)))
            .ToList();
        if (hits.Count > 0) WatchHeard?.Invoke(this, call, hits);
    }

    /// <summary>The selected row of the call log (for its menu).</summary>
    [ObservableProperty,
     NotifyCanExecuteChangedFor(nameof(NameUnitCommand), nameof(WatchUnitCommand), nameof(NameTalkgroupCommand), nameof(WatchTalkgroupCommand))]
    private RecentCall? _selectedCall;

    private bool HasUnit() => !string.IsNullOrWhiteSpace(SelectedCall?.Call.UnitId);
    private bool HasTalkgroup() => !string.IsNullOrWhiteSpace(SelectedCall?.Call.TalkgroupId);

    [RelayCommand(CanExecute = nameof(HasUnit))]
    private void NameUnit() => AddId?.Invoke(IdKind.Unit, SelectedCall!.Call.UnitId!, SelectedCall.Call.System, false);

    [RelayCommand(CanExecute = nameof(HasUnit))]
    private void WatchUnit() => AddId?.Invoke(IdKind.Unit, SelectedCall!.Call.UnitId!, SelectedCall.Call.System, true);

    [RelayCommand(CanExecute = nameof(HasTalkgroup))]
    private void NameTalkgroup() => AddId?.Invoke(IdKind.Talkgroup, SelectedCall!.Call.TalkgroupId!, SelectedCall.Call.System, false);

    [RelayCommand(CanExecute = nameof(HasTalkgroup))]
    private void WatchTalkgroup() => AddId?.Invoke(IdKind.Talkgroup, SelectedCall!.Call.TalkgroupId!, SelectedCall.Call.System, true);

    private void OnCallStarted(CallRecord call)
    {
        _watchAlerted.Clear();
        CheckWatch(call);
        var start = _sticky.Start(call);
        if (start.Closed is { } closed) LogLine(closed);
        if (start.Continues && _liveCall is not null)
        {
            if (_livePath is not null && !_audio.ResumeCall())
                AppLog.Info($"[{Name}] recording of {_liveCall.Channel} could not go on (audio restarted); the line keeps the first part");
            _liveCall.Apply(_sticky.Line!);
            return;
        }
        var path = _audio.BeginCall(call);
        _livePath = path;
        _liveCall = new RecentCall(call, path) { Scanner = LogName };
        if (string.IsNullOrWhiteSpace(CallFilter))
        {
            Calls.Insert(0, _liveCall);
            while (Calls.Count > MaxListedCalls) Calls.RemoveAt(Calls.Count - 1);
        }
    }

    private void OnCallEnded(CallRecord call)
    {
        var (line, logNow) = _sticky.End(call);
        if (logNow)
        {
            LogLine(line);
            return;
        }
        // Sticky: the line stays open for the delay time; its recording waits without writing the gap.
        _audio.PauseCall();
        _liveCall?.Apply(line, hanging: true);
    }

    /// <summary>Logs the sticky line that is still open, if any (disconnect, option switched off).</summary>
    private void CloseStickyLine()
    {
        if (_sticky.Close(DateTimeOffset.UtcNow) is { } line) LogLine(line);
    }

    /// <summary>Finishes a line: closes its recording and writes it to calls.db.</summary>
    private void LogLine(CallRecord call)
    {
        var path = _audio.EndCall() ?? _livePath;
        var live = _liveCall;
        _liveCall = null;
        _livePath = null;
        live?.Apply(call, path);
        try
        {
            var id = _log.Add(LogName, call, path);
            if (live is not null) live.Id = id;
            _totalCalls++;
            _arrived++;
            CallLogged?.Invoke(this, call, path, id);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not log call: {ex.Message}";
            AppLog.Error($"[{Name}] could not log call", ex);
        }
        if (!string.IsNullOrWhiteSpace(CallFilter)) ReloadCalls();
        else UpdateSummary();
    }

    /// <summary>A logged call's upload results or transcript changed: shows them on its row, if it is listed.</summary>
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
            StatusMessage = $"Cannot play {Path.GetFileName(call.AudioPath)}: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportCalls()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export call log",
            Filter = "CSV file (*.csv)|*.csv",
            FileName = $"calls-{DateTime.Now:yyyyMMdd-HHmm}.csv",
        };
        if (dlg.ShowDialog() != true) return;
        var (file, filter, name) = (dlg.FileName, CallFilter, LogName);
        StatusMessage = "Exporting the call log…";
        try
        {
            var n = await Task.Run(() =>
            {
                using var w = new StreamWriter(file, false, new UTF8Encoding(true)); // BOM so Excel reads UTF-8
                return CsvExport.Write(w, _log.Query(filter, limit: null, scanner: name));
            });
            StatusMessage = $"Exported {n} calls to {file}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Export failed: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------ lists & quick keys

    /// <summary>Favorites lists tree, loaded on demand from the scanner (GLT).</summary>
    public ObservableCollection<ListNode> FavoritesTree { get; } = [];

    [ObservableProperty] private string _listsStatus = "Connect, then load the favorites lists from the scanner.";

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task LoadListsAsync()
    {
        ListsStatus = "Loading favorites lists…";
        FavoritesTree.Clear();
        try
        {
            var fl = await GetListAsync(GltListType.FavoritesLists);
            foreach (var item in fl.Items) FavoritesTree.Add(MakeNode(item, parent: null));
            ListsStatus = $"{fl.Items.Count} favorites lists. Expand a node to load its contents from the scanner.";
        }
        catch (Exception ex)
        {
            ListsStatus = $"Could not load lists: {ex.Message}";
        }
    }

    /// <summary>The scanner's favorites lists (GLT,FL), for the Frequency lists tab.</summary>
    public Task<GltReply> GetFavoritesListsAsync() => GetListAsync(GltListType.FavoritesLists);

    /// <summary>Reads one favorites list with all its channels (walks systems and departments).</summary>
    public Task<FrequencyList> ReadFavoritesListAsync(ScannerElement favoritesList, IProgress<string>? progress = null)
    {
        var session = _session ?? throw new ScannerNotConnectedException($"{Name} is not connected.");
        return LiveListReader.ReadAsync(session, favoritesList, progress);
    }

    private async Task<GltReply> GetListAsync(GltListType type, params uint[] indexes)
    {
        var session = _session ?? throw new ScannerNotConnectedException("Not connected.");
        return await session.GetListAsync(type, indexes);
    }

    private ListNode MakeNode(ScannerElement e, ListNode? parent)
    {
        var name = e.Name ?? "(unnamed)";
        var qk = e.QuickKey is { } q ? $"QK {q}" : null;
        var avoid = e.Avoid == true ? "avoided" : null;
        static string Join(params string?[] parts) => string.Join("  ·  ", parts.Where(p => !string.IsNullOrEmpty(p)));

        switch (e.Tag)
        {
            case "FL":
                return new ListNode(name, Join(e["Monitor"] == "On" ? "scanning" : "not scanning", qk), e, "FL",
                    e.Index is { } fl ? async _ => (await GetListAsync(GltListType.Systems, fl)).Items.Select(c => MakeNode(c, null)).ToList() : null);

            case "SYS":
            {
                var trunked = e["Type"]?.Contains("Trunk", StringComparison.OrdinalIgnoreCase) == true;
                return new ListNode(name, Join(e["Type"], qk, avoid), e, "SYS", e.Index is { } sys
                    ? async self =>
                    {
                        var depts = (await GetListAsync(GltListType.Departments, sys)).Items.Select(c => MakeNode(c, self)).ToList();
                        if (trunked)
                            depts.Add(new ListNode("Sites", "", null, null,
                                async _ => (await GetListAsync(GltListType.Sites, sys)).Items.Select(c => MakeNode(c, self)).ToList()));
                        return depts;
                    }
                    : null) { IsTrunked = trunked };
            }

            case "DEPT":
            {
                var trunked = parent?.IsTrunked ?? true;
                return new ListNode(name, Join(qk, avoid), e, "DEPT", e.Index is { } dept
                    ? async _ => (await GetListAsync(trunked ? GltListType.Talkgroups : GltListType.ConventionalFreqs, dept))
                        .Items.Select(c => MakeNode(c, null)).ToList()
                    : null);
            }

            case "TGID":
                return new ListNode(name, Join($"TGID {e["TGID"]}", e["SvcType"], e["AudioType"]?.ToLowerInvariant(), avoid), e, "TGID", null);

            case "CFREQ":
                var hz = UnidenValues.ParseFrequencyHz(e["Freq"]);
                return new ListNode(name, Join(hz is { } f ? $"{f / 1e6:F4} MHz" : null, e["Mod"], e["SvcType"], avoid), e, "CFREQ", null);

            case "SITE":
                return new ListNode(name, Join(avoid), e, "SITE", null);

            default:
                return new ListNode(name, e.Tag, e, e.Tag, null);
        }
    }

    /// <summary>Favorites quick keys that are assigned on the scanner (FQK).</summary>
    public ObservableCollection<QuickKeyItem> QuickKeys { get; } = [];

    [ObservableProperty] private string _quickKeysStatus = "";

    private IReadOnlyList<QuickKeyState>? _quickKeyStates;

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task RefreshQuickKeysAsync()
    {
        var session = _session;
        if (session is null) return;
        try
        {
            _quickKeyStates = await session.GetFavoritesQuickKeysAsync();
            QuickKeys.Clear();
            for (var i = 0; i < _quickKeyStates.Count; i++)
                if (_quickKeyStates[i] != QuickKeyState.NotAssigned)
                    QuickKeys.Add(new QuickKeyItem(i, _quickKeyStates[i] == QuickKeyState.On));
            QuickKeysStatus = QuickKeys.Count == 0
                ? "No favorites list has a quick key assigned on this scanner."
                : "Click a key to switch that favorites list on or off.";
        }
        catch (Exception ex) when (ex is ScannerCommandException or TimeoutException or ScannerNotConnectedException)
        {
            QuickKeysStatus = $"Could not read quick keys: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------ hold / avoid / jump from the favorites browser

    private static string? HoldType(ListNode? node) =>
        node?.Element?.Index is not null ? UnidenCommands.HoldAvoidType(node.Kind) : null;

    private bool CanHoldNode(ListNode? node) => IsConnected && HoldType(node) is not null;

    private bool CanJumpNode(ListNode? node) => IsConnected && HoldType(node) == "CHN";

    [RelayCommand(CanExecute = nameof(CanHoldNode))]
    private Task HoldNodeAsync(ListNode? node) =>
        HoldType(node) is { } t ? RunCommandAsync(UnidenCommands.Hold(t, node!.Element!.Index!.Value), $"Hold on {node.Label}") : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanHoldNode))]
    private Task AvoidNodeAsync(ListNode? node) => AvoidAsync(node, AvoidMode.Permanent, "Avoid");

    [RelayCommand(CanExecute = nameof(CanHoldNode))]
    private Task AvoidNodeForNowAsync(ListNode? node) => AvoidAsync(node, AvoidMode.Temporary, "Avoid until power-off");

    [RelayCommand(CanExecute = nameof(CanHoldNode))]
    private Task UnavoidNodeAsync(ListNode? node) => AvoidAsync(node, AvoidMode.Stop, "Stop avoiding");

    private Task AvoidAsync(ListNode? node, AvoidMode mode, string label) =>
        HoldType(node) is { } t ? RunCommandAsync(UnidenCommands.Avoid(t, node!.Element!.Index!.Value, mode), $"{label} {node.Label}") : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanJumpNode))]
    private Task JumpToNodeAsync(ListNode? node) =>
        CanJumpNode(node) ? RunCommandAsync(UnidenCommands.JumpToChannel(node!.Element!.Index!.Value), $"Jump to {node.Label}") : Task.CompletedTask;

    [RelayCommand]
    private async Task ToggleQuickKeyAsync(QuickKeyItem? key)
    {
        if (key is null || _quickKeyStates is null || _session is null) return;
        var states = _quickKeyStates.ToArray();
        states[key.Number] = states[key.Number] == QuickKeyState.On ? QuickKeyState.Off : QuickKeyState.On;
        await RunCommandAsync(UnidenCommands.SetFavoritesQuickKeys(states), $"Quick key {key.Number}");
        await RefreshQuickKeysAsync();
    }

    // ------------------------------------------------------------------ console

    public ObservableCollection<string> ConsoleLines { get; } = [];

    [ObservableProperty] private string _consoleInput = "";

    /// <summary>PSI pushes arrive twice a second; hide them unless asked.</summary>
    [ObservableProperty] private bool _showPushes;

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private async Task SendConsoleAsync()
    {
        var line = ConsoleInput.Trim();
        var session = _session;
        if (line.Length == 0 || session is null) return;
        ConsoleInput = "";
        try
        {
            var reply = await session.QueryAsync(line);
            if (reply.Command is "ERR") StatusMessage = $"{line}: unknown command (ERR)";
        }
        catch (Exception ex) when (ex is TimeoutException or ScannerNotConnectedException)
        {
            AppendConsole($"!! {ex.Message}");
        }
    }

    [RelayCommand]
    private void ClearConsole() => ConsoleLines.Clear();

    private void OnFrame(UnidenFrame f)
    {
        if (UnidenLink.IsPush(f) && !ShowPushes) return;
        AppendConsole(f.IsXml ? $"<< {f.Header}\n{f.Text.TrimEnd()}" : $"<< {f.Text}");
    }

    private void AppendConsole(string line)
    {
        ConsoleLines.Add($"{DateTime.Now:HH:mm:ss.fff} {line}");
        while (ConsoleLines.Count > MaxConsoleLines) ConsoleLines.RemoveAt(0);
    }

    // ------------------------------------------------------------------ plumbing

    private void Post(Action action) => _ui.BeginInvoke(action);

    public async ValueTask DisposeAsync()
    {
        if (_saveConnection is { IsEnabled: true } pending)
        {
            pending.Stop();
            SaveSettings();
        }
        _player.Dispose();
        if (_session is not null) await DisconnectAsync();
        await _audio.DisposeAsync();
    }
}
