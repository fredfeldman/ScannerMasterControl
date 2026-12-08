using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NAudio.Wave;
using ScannerMaster.Aprs;
using ScannerMaster.Core;

namespace ScannerMaster.App.ViewModels;

/// <summary>One packet row in the APRS tab.</summary>
public sealed class AprsRow(LoggedAprs logged)
{
    public LoggedAprs Logged { get; } = logged;
    private AprsPacket P => Logged.Packet;

    public string Time => Logged.Time.ToLocalTime().ToString(
        Logged.Time.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss" : "yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    public string Scanner => Logged.Scanner;
    public string Channel => Logged.Channel;
    public string From => P.Source;
    public string Station => P.Station;
    public string Type => P.Type switch { AprsType.MicE => "Mic-E", AprsType.ThirdParty => "Third party", _ => P.Type.ToString() };
    public string Symbol => P.HasPosition || P.SymbolCode != ' ' ? P.SymbolName : "";
    public string Path => P.Path;
    public string Position => AprsText.Position(P);
    public string Summary => AprsText.Summary(P);
    public string Raw => Logged.Tnc2;

    /// <summary>Every decoded field, one per line, for the details panel.</summary>
    public string Details => AprsText.Details(Logged);
}

/// <summary>The latest from one station (callsign, object or item).</summary>
public sealed partial class AprsStation : ObservableObject
{
    public AprsStation(string name) => Name = name;

    public string Name { get; }

    [ObservableProperty] private LoggedAprs? _last;
    [ObservableProperty] private LoggedAprs? _lastPosition;
    [ObservableProperty] private int _count;

    public string LastHeard => Last is null ? "" : Last.Time.ToLocalTime().ToString(
        Last.Time.ToLocalTime().Date == DateTime.Today ? "HH:mm:ss" : "yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    public string Symbol => LastPosition?.Packet.SymbolName ?? "";
    public string Position => LastPosition is null ? "" : AprsText.Position(LastPosition.Packet);
    public string Summary => Last is null ? "" : AprsText.Summary(Last.Packet);
    public double? Latitude => LastPosition?.Packet.Latitude;
    public double? Longitude => LastPosition?.Packet.Longitude;

    private const int MaxTrack = 100;
    private readonly List<(double Lat, double Lon)> _track = [];

    /// <summary>The positions this station has reported, oldest first (the last 100 different ones).</summary>
    public IReadOnlyList<(double Lat, double Lon)> Track => _track;

    public void Add(LoggedAprs p)
    {
        Count++;
        if (Last is null || p.Time >= Last.Time) Last = p;
        if (p.Packet is { Latitude: { } lat, Longitude: { } lon } && (LastPosition is null || p.Time >= LastPosition.Time))
        {
            if (_track.Count == 0 || _track[^1] != (lat, lon)) _track.Add((lat, lon));
            if (_track.Count > MaxTrack) _track.RemoveAt(0);
            LastPosition = p;
        }
        OnPropertyChanged(nameof(LastHeard));
        OnPropertyChanged(nameof(Symbol));
        OnPropertyChanged(nameof(Position));
        OnPropertyChanged(nameof(Summary));
    }
}

internal static class AprsText
{
    public static string Position(AprsPacket p) => p is { Latitude: { } lat, Longitude: { } lon }
        ? $"{lat.ToString("F4", CultureInfo.InvariantCulture)}, {lon.ToString("F4", CultureInfo.InvariantCulture)}"
        : "";

    public static string Summary(AprsPacket p)
    {
        var parts = new List<string>();
        switch (p.Type)
        {
            case AprsType.Message:
                return $"→ {p.Addressee}: {p.MessageText}";
            case AprsType.Object or AprsType.Item when !p.ObjectAlive:
                parts.Add("(deleted)");
                break;
        }
        if (p.MicEStatus.Length > 0 && p.MicEStatus != "Off Duty") parts.Add(p.MicEStatus);
        if (p.SpeedKnots is > 0 and var kn) parts.Add($"{kn * 1.15078:F0} mph{(p.Course is { } c ? $" {c}°" : "")}");
        if (p.AltitudeFeet is { } alt) parts.Add($"{alt:N0} ft");
        if (p.Weather.Length > 0) parts.Add(p.Weather);
        if (p.Comment.Length > 0) parts.Add(p.Comment);
        return string.Join(" · ", parts);
    }

    public static string Details(LoggedAprs l)
    {
        var p = l.Packet;
        var lines = new List<string>
        {
            $"Received:   {l.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss} by {l.Scanner}{(l.Channel.Length > 0 ? $" on {l.Channel}" : "")}",
            $"From:       {p.Source}" + (p.ObjectName.Length > 0 ? $"  (object/item \"{p.ObjectName}\"{(p.ObjectAlive ? "" : ", deleted")})" : ""),
            $"To:         {p.Destination}",
            $"Path:       {(p.Path.Length > 0 ? p.Path : "(direct)")}",
            $"Type:       {p.Type}",
        };
        if (p.HasPosition) lines.Add($"Position:   {Position(p)}");
        if (p.HasPosition || p.SymbolCode != ' ') lines.Add($"Symbol:     {p.SymbolName}  ({p.SymbolTable}{p.SymbolCode})");
        if (p.SpeedKnots is { } kn) lines.Add($"Speed:      {kn:F0} knots ({kn * 1.15078:F0} mph)");
        if (p.Course is { } c) lines.Add($"Course:     {c}°");
        if (p.AltitudeFeet is { } a) lines.Add($"Altitude:   {a:N0} ft");
        if (p.MicEStatus.Length > 0) lines.Add($"Mic-E:      {p.MicEStatus}");
        if (p.Type == AprsType.Message) lines.Add($"Message:    to {p.Addressee}: {p.MessageText}{(p.MessageId.Length > 0 ? $"  (#{p.MessageId})" : "")}");
        if (p.Weather.Length > 0) lines.Add($"Weather:    {p.Weather}");
        if (p.Comment.Length > 0) lines.Add($"Comment:    {p.Comment}");
        lines.Add("");
        lines.Add(l.Tnc2);
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>The APRS tab: packets decoded from every scanner's audio (or from WAV files), and a station list.</summary>
public sealed partial class AprsViewModel : ObservableObject, IDisposable
{
    private readonly AppSettings _app;
    private AprsIsGate? _gate;

    /// <summary>Accessible name of the tab.</summary>
    public override string ToString() => "APRS";

    private const int MaxRows = 2000;

    private readonly AprsLog _log;
    private readonly Dispatcher _ui;
    private readonly Dictionary<string, AprsStation> _stations = new(StringComparer.OrdinalIgnoreCase);

    private readonly AlertNotifier? _notifier;

    public AprsViewModel(Dispatcher ui, AppSettings? app = null, AprsLog? log = null, AlertNotifier? notifier = null)
    {
        _ui = ui;
        _app = app ?? new AppSettings();
        _log = log ?? new AprsLog();
        _notifier = notifier;
        _iGateCallsign = _app.Aprs.Callsign;
        _iGatePosition = _app.Aprs.Position;
        _iGateEnabled = _app.Aprs.IGate;
        _alertMessages = _app.Aprs.AlertMessages;
        WantAlerts();
        _ = Reload();
        if (_iGateEnabled) StartGate();
        else IGateStatus = "iGate off.";
    }

    // ------------------------------------------------------------------ iGate

    [ObservableProperty] private bool _iGateEnabled;
    [ObservableProperty] private string _iGateCallsign;
    [ObservableProperty] private string _iGatePosition;
    [ObservableProperty] private string _iGateStatus = "";

    partial void OnIGateEnabledChanged(bool value)
    {
        _app.Aprs.IGate = value;
        _app.Save();
        if (value) StartGate();
        else StopGate("iGate off.");
    }

    partial void OnIGateCallsignChanged(string value)
    {
        _app.Aprs.Callsign = value.Trim().ToUpperInvariant();
        _app.Save();
        if (IGateEnabled) StartGate();
        WantAlerts();
        _ = Reload();   // the messages to this callsign
    }

    // ------------------------------------------------------------------ messages to the user's callsign

    /// <summary>Messages heard addressed to the callsign above (any SSID), newest first.</summary>
    public ObservableCollection<AprsRow> Messages { get; } = [];

    /// <summary>"Messages to N0CALL (3)" for the tab header.</summary>
    public string MessagesHeader => AprsMessages.Base(_app.Aprs.Callsign) is { Length: > 0 } me
        ? $"Messages to {me} ({Messages.Count})"
        : "Messages to me";

    /// <summary>Show a Windows notification (and pass it to the web remote) when a message to the callsign is heard.</summary>
    [ObservableProperty] private bool _alertMessages;

    partial void OnAlertMessagesChanged(bool value)
    {
        _app.Aprs.AlertMessages = value;
        _app.Save();
        WantAlerts();
    }

    private void WantAlerts() =>
        _notifier?.Want(nameof(AprsViewModel), AlertMessages && AprsIsGate.IsCallsign(_app.Aprs.Callsign));

    private bool IsForMe(AprsPacket p) => AprsMessages.IsFor(p, _app.Aprs.Callsign);

    private void ShowMessage(LoggedAprs logged, bool alert)
    {
        Messages.Insert(0, new AprsRow(logged));
        while (Messages.Count > 500) Messages.RemoveAt(Messages.Count - 1);
        OnPropertyChanged(nameof(MessagesHeader));
        if (!alert || !AlertMessages) return;
        var p = logged.Packet;
        _notifier?.Show($"APRS message from {p.Source}", $"To {p.Addressee}: {p.MessageText}", sound: true,
            () => Application.Current?.MainWindow?.Activate());
    }

    partial void OnIGatePositionChanged(string value)
    {
        _app.Aprs.Position = value.Trim();
        _app.Save();
        if (IGateEnabled) StartGate();
    }

    /// <summary>"41.5, -72.75" as a position, or null (empty or not a position).</summary>
    public static (double Lat, double Lon)? ParsePosition(string text)
    {
        var parts = text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
               && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
               && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
               && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180
            ? (lat, lon)
            : null;
    }

    private void StartGate()
    {
        StopGate(null);
        var call = _app.Aprs.Callsign;
        if (!AprsIsGate.IsCallsign(call))
        {
            IGateStatus = "Enter your amateur radio callsign to turn the iGate on.";
            return;
        }
        var pos = ParsePosition(_app.Aprs.Position);
        if (_app.Aprs.Position.Length > 0 && pos is null)
        {
            IGateStatus = "The iGate position should be latitude, longitude in degrees, e.g. 41.5, -72.75.";
            return;
        }
        var version = typeof(AprsViewModel).Assembly.GetName().Version?.ToString(3) ?? "1";
        var gate = new AprsIsGate(call, _app.Aprs.Server, _app.Aprs.Port, version, pos?.Lat, pos?.Lon);
        gate.StateChanged += (_, message) => _ui.BeginInvoke(() =>
        {
            if (ReferenceEquals(_gate, gate)) IGateStatus = message;
        });
        _gate = gate;
        IGateStatus = "Connecting…";
    }

    private void StopGate(string? status)
    {
        if (_gate is { } old)
        {
            _gate = null;
            _ = old.DisposeAsync().AsTask();
        }
        if (status is not null) IGateStatus = status;
    }

    public ObservableCollection<AprsRow> Packets { get; } = [];
    public ObservableCollection<AprsStation> Stations { get; } = [];

    [ObservableProperty] private AprsRow? _selectedPacket;
    [ObservableProperty] private AprsStation? _selectedStation;
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _busy;

    partial void OnFilterChanged(string value) => _ = Reload();

    partial void OnSelectedPacketChanged(AprsRow? value)
    {
        ShowOnMapCommand.NotifyCanExecuteChanged();
        LookUpCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedStationChanged(AprsStation? value)
    {
        if (value?.Last is { } last) SelectedPacket = Packets.FirstOrDefault(r => r.Logged.Id == last.Id) ?? SelectedPacket;
        ShowOnMapCommand.NotifyCanExecuteChanged();
        LookUpCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Logs and shows a packet decoded live (call on the UI thread).</summary>
    public void Add(string scanner, AprsDecoded decoded, string channel)
    {
        var packet = decoded.Packet ?? AprsPacket.Parse(decoded.Frame);
        LoggedAprs logged;
        try { logged = _log.Add(DateTimeOffset.Now, scanner, channel, packet); }
        catch (Exception ex)
        {
            AppLog.Error("APRS log write failed", ex);
            Status = $"Could not save the packet: {ex.Message}";
            return;
        }
        Show(logged);
        if (IsForMe(logged.Packet)) ShowMessage(logged, alert: true);
        if (_gate is { State: IGateState.Connected } gate)
            _ = gate.GateAsync(decoded.Frame).ContinueWith(t =>
            {
                if (t.Result) _ui.BeginInvoke(() => IGateStatus = $"Connected as {_app.Aprs.Callsign}; {gate.Gated:N0} packets passed to APRS-IS");
            }, TaskContinuationOptions.OnlyOnRanToCompletion);
    }

    private void Show(LoggedAprs logged)
    {
        _totalPackets++;
        _arrived++;
        if (!Matches(logged)) { UpdateSummary(); return; }
        Packets.Insert(0, new AprsRow(logged));
        while (Packets.Count > MaxRows) Packets.RemoveAt(Packets.Count - 1);
        AddToStation(logged, sort: true);
        UpdateSummary();
    }

    private bool Matches(LoggedAprs l)
    {
        var f = Filter.Trim();
        return f.Length == 0 || l.Scanner.Contains(f, StringComparison.OrdinalIgnoreCase) || l.Tnc2.Contains(f, StringComparison.OrdinalIgnoreCase);
    }

    private void AddToStation(LoggedAprs l, bool sort)
    {
        var name = l.Packet.Station;
        if (!_stations.TryGetValue(name, out var st))
        {
            st = new AprsStation(name);
            _stations[name] = st;
            if (!sort) Stations.Add(st);
        }
        st.Add(l);
        if (sort)
        {
            // Most recently heard first.
            var i = Stations.IndexOf(st);
            if (i != 0)
            {
                if (i > 0) Stations.Move(i, 0);
                else Stations.Insert(0, st);
            }
        }
    }

    private int _reloadGeneration;
    private int _totalPackets;
    private int _arrived;   // packets shown since the app started; tells a reload that one came in while it read

    /// <summary>Reads the log in the background, so typing in the filter doesn't stall the window on a big log.</summary>
    [RelayCommand]
    private Task Reload() => ReloadAsync(retry: true);

    private async Task ReloadAsync(bool retry)
    {
        var generation = ++_reloadGeneration;
        var filter = Filter;
        var arrived = _arrived;
        try
        {
            var me = AprsMessages.Base(_app.Aprs.Callsign);
            var (rows, total, mine) = await Task.Run(() => (_log.Query(filter, limit: MaxRows), _log.Count(),
                me.Length == 0 ? [] : _log.Query(me, limit: 5000).Where(l => IsForMe(l.Packet)).Take(500).ToList()));
            if (generation != _reloadGeneration) return;   // a newer search has started
            // A packet that came in while reading may be missing from the rows or the count: read once more.
            if (retry && _arrived != arrived) { await ReloadAsync(retry: false); return; }
            Packets.Clear();
            Stations.Clear();
            _stations.Clear();
            foreach (var l in rows) Packets.Add(new AprsRow(l));
            foreach (var l in rows.AsEnumerable().Reverse()) AddToStation(l, sort: false);
            var sorted = Stations.OrderByDescending(s => s.Last!.Time).ToList();
            Stations.Clear();
            foreach (var st in sorted) Stations.Add(st);
            _totalPackets = total;
            Messages.Clear();
            foreach (var l in mine) Messages.Add(new AprsRow(l));
            OnPropertyChanged(nameof(MessagesHeader));
            UpdateSummary();
        }
        catch (Exception ex)
        {
            Status = $"Could not read the APRS log: {ex.Message}";
        }
    }

    private void UpdateSummary()
    {
        var total = _totalPackets;
        // Stations are counted in the packets loaded (the newest MaxRows), which may be fewer than all of them.
        var stations = Packets.Count >= MaxRows ? $"{Stations.Count:N0} stations in the latest {MaxRows:N0}" : $"{Stations.Count:N0} stations";
        Summary = Filter.Trim().Length == 0
            ? $"{total:N0} packets, {stations}"
            : $"{Packets.Count:N0} of {total:N0} packets match, {stations}";
    }

    private (double Lat, double Lon, string Name)? Target =>
        SelectedStation is { Latitude: { } la, Longitude: { } lo } st ? (la, lo, st.Name)
        : SelectedPacket?.Logged.Packet is { Latitude: { } pla, Longitude: { } plo } p ? (pla, plo, p.Station)
        : null;

    private bool HasTarget() => Target is not null;

    [RelayCommand(CanExecute = nameof(HasTarget))]
    private void ShowOnMap()
    {
        if (Target is not { } t) return;
        var lat = t.Lat.ToString("F5", CultureInfo.InvariantCulture);
        var lon = t.Lon.ToString("F5", CultureInfo.InvariantCulture);
        Open($"https://www.openstreetmap.org/?mlat={lat}&mlon={lon}#map=14/{lat}/{lon}");
    }

    private string? SelectedCall => SelectedStation?.Name ?? SelectedPacket?.Logged.Packet.Station;

    private bool HasCall() => SelectedCall is not null;

    [RelayCommand(CanExecute = nameof(HasCall))]
    private void LookUp()
    {
        if (SelectedCall is { } call) Open($"https://aprs.fi/#!call=a%2F{Uri.EscapeDataString(call)}");
    }

    private void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Status = $"Could not open the browser: {ex.Message}"; }
    }

    [RelayCommand]
    private void ExportCsv()
    {
        var dlg = new SaveFileDialog { Title = "Export APRS packets", Filter = "CSV (*.csv)|*.csv", FileName = $"aprs-{DateTime.Now:yyyyMMdd}.csv" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            using var w = new StreamWriter(dlg.FileName, false, new System.Text.UTF8Encoding(true));
            var n = AprsLog.WriteCsv(w, _log.Query(Filter, limit: null));
            Status = $"Exported {n:N0} packets to {dlg.FileName}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Export failed: {ex.Message}";
        }
    }

    /// <summary>Saves every station with a position (and its track) as KML, for Google Earth and other map programs.</summary>
    [RelayCommand]
    private void ExportKml()
    {
        var placed = Stations.Where(s => s.Latitude is not null).ToList();
        if (placed.Count == 0)
        {
            Status = "No station has reported a position yet.";
            return;
        }
        var dlg = new SaveFileDialog { Title = "Export APRS stations", Filter = "KML (*.kml)|*.kml", FileName = $"aprs-{DateTime.Now:yyyyMMdd}.kml" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, Kml(placed), new System.Text.UTF8Encoding(false));
            Status = $"Exported {placed.Count:N0} stations to {dlg.FileName}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Export failed: {ex.Message}";
        }
    }

    public static string Kml(IEnumerable<AprsStation> stations)
    {
        static string Esc(string s) => System.Security.SecurityElement.Escape(s) ?? "";
        static string C((double Lat, double Lon) p) =>
            $"{p.Lon.ToString("F6", CultureInfo.InvariantCulture)},{p.Lat.ToString("F6", CultureInfo.InvariantCulture)},0";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine("""<kml xmlns="http://www.opengis.net/kml/2.2"><Document><name>APRS stations heard</name>""");
        foreach (var s in stations)
        {
            if (s is not { Latitude: { } lat, Longitude: { } lon }) continue;
            sb.Append("<Placemark><name>").Append(Esc(s.Name)).Append("</name><description>")
              .Append(Esc($"{s.Symbol}. Last heard {s.LastHeard}. {s.Summary}")).Append("</description>");
            if (s.Track.Count > 1)
            {
                sb.Append("<MultiGeometry><Point><coordinates>").Append(C((lat, lon))).Append("</coordinates></Point>");
                sb.Append("<LineString><tessellate>1</tessellate><coordinates>").Append(string.Join(" ", s.Track.Select(C))).Append("</coordinates></LineString></MultiGeometry>");
            }
            else
            {
                sb.Append("<Point><coordinates>").Append(C((lat, lon))).Append("</coordinates></Point>");
            }
            sb.AppendLine("</Placemark>");
        }
        sb.AppendLine("</Document></kml>");
        return sb.ToString();
    }

    [RelayCommand]
    private void Clear()
    {
        var total = _log.Count();
        if (total == 0) return;
        if (MessageBox.Show($"Delete all {total:N0} logged APRS packets? This can't be undone.", "Clear APRS log",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        _log.Clear();
        _ = Reload();
        Status = "APRS log cleared.";
    }

    /// <summary>Decodes packets from recordings (WAV or other audio files) into the log.</summary>
    [RelayCommand]
    private async Task DecodeFilesAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Decode APRS from audio files",
            Filter = "Audio files (*.wav;*.mp3)|*.wav;*.mp3|All files (*.*)|*.*",
            Multiselect = true,
        };
        if (dlg.ShowDialog() != true) return;
        Busy = true;
        var found = 0;
        var failed = new List<string>();
        try
        {
            for (var i = 0; i < dlg.FileNames.Length; i++)
            {
                var file = dlg.FileNames[i];
                Status = $"Decoding {Path.GetFileName(file)} ({i + 1} of {dlg.FileNames.Length})…";
                try
                {
                    var results = await Task.Run(() => DecodeFile(file));
                    foreach (var (time, decoded) in results)
                    {
                        var packet = decoded.Packet ?? AprsPacket.Parse(decoded.Frame);
                        Show(_log.Add(time, "File", Path.GetFileName(file), packet));
                        found++;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or System.Runtime.InteropServices.COMException)
                {
                    failed.Add($"{Path.GetFileName(file)} ({ex.Message})");
                }
            }
            Status = $"Found {found} packet{(found == 1 ? "" : "s")} in {dlg.FileNames.Length - failed.Count} file(s)." +
                     (failed.Count > 0 ? $" Could not read: {string.Join("; ", failed)}" : "");
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Packets in one audio file, timed from the file's last-write time (when the recording ended).</summary>
    public static List<(DateTimeOffset Time, AprsDecoded Decoded)> DecodeFile(string path)
    {
        using var reader = new AudioFileReader(path);
        var rate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;
        var end = new DateTimeOffset(File.GetLastWriteTime(path));
        var start = end - reader.TotalTime;

        var decoder = new AprsDecoder(rate);
        var results = new List<(DateTimeOffset, AprsDecoded)>();
        decoder.Decoded += d => results.Add((start + TimeSpan.FromSeconds(d.PositionSeconds), d));

        var buf = new float[rate * channels];
        var mono = new float[rate];
        int n;
        while ((n = reader.Read(buf, 0, buf.Length)) > 0)
        {
            var frames = n / channels;
            for (var i = 0; i < frames; i++) mono[i] = buf[i * channels];
            decoder.Process(mono.AsSpan(0, frames));
        }
        // A little silence flushes a packet that ends right at the end of the file.
        decoder.Process(new float[rate / 4]);
        return results;
    }

    public void Dispose()
    {
        StopGate(null);
        _log.Dispose();
    }
}
