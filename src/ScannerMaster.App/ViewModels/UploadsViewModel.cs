using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScannerMaster.Core;
using Uniden.Session;

namespace ScannerMaster.App.ViewModels;

/// <summary>One upload destination being edited.</summary>
public sealed partial class UploadTargetRow : ObservableObject
{
    [ObservableProperty] private UploadKind _kind;
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _url = "";
    [ObservableProperty] private string _apiKey = "";
    [ObservableProperty] private string _systemId = "";
    [ObservableProperty] private string _systems = "";
    [ObservableProperty] private string _talkgroups = "";
    [ObservableProperty] private string _channels = "";

    /// <summary>Result of the last Send test.</summary>
    [ObservableProperty] private string _testStatus = "";

    [ObservableProperty] private bool _isTesting;

    public UploadTarget ToTarget() => new(Kind, Enabled, Url.Trim(), ApiKey.Trim(), SystemId.Trim(), Systems, Talkgroups, Channels);

    /// <summary>What still needs filling in, or a hint about the service.</summary>
    public string Problem => ToTarget().Problem() is { } p ? $"{ToTarget().Name} {p}." : Hint;

    private string Hint => Kind switch
    {
        UploadKind.RdioScanner => "Address of your rdio-scanner server; the API key and system ID come from its admin page.",
        UploadKind.OpenMhz => "System short name and API key from your OpenMHz system's admin page. Address may be left empty.",
        _ => "System ID and API key from Broadcastify (Calls ingest must be set up for the system). Address may be left empty.",
    };

    public string Name => ToTarget().Name;

    public string SystemIdLabel => Kind switch
    {
        UploadKind.OpenMhz => "Short name",
        _ => "System ID",
    };

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is not (nameof(Problem) or nameof(SystemIdLabel) or nameof(TestStatus) or nameof(IsTesting)))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(Problem)));
            if (e.PropertyName == nameof(Kind)) base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(SystemIdLabel)));
        }
    }
}

/// <summary>
/// The "Uploads" tab: sends finished, recorded calls to rdio-scanner, OpenMHz or Broadcastify Calls (trunked calls by
/// talkgroup; conventional ones on the channels listed for the target), and records each call's outcome in the call log.
/// The user's own API keys are kept encrypted in settings.json.
/// </summary>
public sealed partial class UploadsViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _app;
    private readonly Dispatcher _ui;
    private readonly HttpClient _http;
    private readonly CallUploader _uploader;
    private readonly DispatcherTimer _save;
    private readonly CallLog? _log;
    private bool _loading;

    public UploadsViewModel(AppSettings app, Dispatcher ui, CallLog? log = null)
    {
        _app = app;
        _ui = ui;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ScannerMasterControl/{typeof(UploadsViewModel).Assembly.GetName().Version?.ToString(3) ?? "1"}");
        _uploader = new CallUploader(_http, M4aEncoder.EncodeAsync);
        _uploader.Log += m => _ui.BeginInvoke(() => AddLog(m));
        _uploader.Changed += () => _ui.BeginInvoke(() => Status = _uploader.Summary());
        _uploader.Result += OnResult;
        _save = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Save(), ui);
        _save.Stop();

        _loading = true;
        foreach (var t in app.Uploads)
            Add(new UploadTargetRow
            {
                Kind = t.Kind,
                Enabled = t.Enabled,
                Url = t.Url,
                ApiKey = Secret.Unprotect(t.ProtectedApiKey),
                SystemId = t.SystemId,
                Systems = t.Systems,
                Talkgroups = t.Talkgroups,
                Channels = t.Channels,
            });
        _loading = false;
        Apply();
        Status = _uploader.Summary();
    }

    public override string ToString() => "Uploads";

    public ObservableCollection<UploadTargetRow> Targets { get; } = [];

    public ObservableCollection<string> Log { get; } = [];

    public IReadOnlyList<UploadKind> AllKinds { get; } = Enum.GetValues<UploadKind>();

    [ObservableProperty] private string _status = "";

    /// <summary>A logged call's upload results changed (call ID, results as one line). Raised on the UI thread.</summary>
    public event Action<long, string>? CallUploadChanged;

    [RelayCommand]
    private void AddTarget(UploadKind kind)
    {
        Add(new UploadTargetRow { Kind = kind, Url = kind == UploadKind.RdioScanner ? "http://" : "" });
        Changed();
    }

    [RelayCommand]
    private void RemoveTarget(UploadTargetRow? row)
    {
        if (row is null) return;
        if (MessageBox.Show($"Remove the {row.Name} upload{(row.SystemId.Trim().Length > 0 ? $" for {row.SystemId.Trim()}" : "")}?\n\n" +
                "Its API key is forgotten too; to stop it for a while, untick Enabled instead.", "Remove upload",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        row.PropertyChanged -= OnRowChanged;
        Targets.Remove(row);
        Changed();
    }

    /// <summary>A scanner finished a call (logged as <paramref name="callId"/>): queue it for every target that wants it.</summary>
    public void Heard(string scanner, CallRecord call, string? audioPath, long callId = 0)
    {
        var label = IdBook.Default.NameOf(IdKind.Talkgroup, call.TalkgroupId, call.System) ?? call.Channel;
        if (UploadCall.From(scanner, audioPath, call.Start, call.End, call.System, call.TalkgroupId, label, call.UnitId, call.FrequencyHz,
                callId > 0 ? callId : null) is { } u)
        {
            _uploader.Enqueue(u);
            return;
        }
        // Not recorded: say so on the call when some target would otherwise have taken it.
        if (callId <= 0) return;
        var unrecorded = UploadCall.From(scanner, "-", call.Start, call.End, call.System, call.TalkgroupId, label, call.UnitId, call.FrequencyHz, callId)!;
        foreach (var t in _uploader.Targets.Where(t => t.Problem() is null && t.Wants(unrecorded)))
            OnResult(unrecorded, t, "not sent (the call wasn't recorded; turn on Record calls for this scanner)");
    }

    /// <summary>Records an upload's outcome on its call in the log (any thread).</summary>
    private void OnResult(UploadCall call, UploadTarget target, string status)
    {
        if (_log is null || call.CallId is not { } id) return;
        string? text;
        try
        {
            text = _log.SetUpload(id, target.Name, status);
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not record an upload result in the call log", ex);
            return;
        }
        if (text is not null) _ui.BeginInvoke(() => CallUploadChanged?.Invoke(id, UploadText.Describe(text)));
    }

    /// <summary>
    /// Sends the latest recorded call this target would take (or, failing that, the latest recorded call) to it now,
    /// to check its address and key straight away.
    /// </summary>
    [RelayCommand]
    private async Task TestTarget(UploadTargetRow? row)
    {
        if (row is null || row.IsTesting) return;
        var target = row.ToTarget() with { Enabled = true };
        if (target.Problem() is { } problem)
        {
            row.TestStatus = $"Can't test yet: {target.Name} {problem}.";
            return;
        }
        if (_log is null) return;
        row.IsTesting = true;
        row.TestStatus = "Finding a recorded call to send…";
        try
        {
            var calls = await Task.Run(() => _log.Query(limit: 300)
                .Where(lc => lc.AudioPath is not null && System.IO.File.Exists(lc.AudioPath))
                .Select(lc => UploadCall.From(lc.Scanner, lc.AudioPath, lc.Call.Start, lc.Call.End, lc.Call.System, lc.Call.TalkgroupId,
                    IdBook.Default.NameOf(IdKind.Talkgroup, lc.Call.TalkgroupId, lc.Call.System) ?? lc.Call.Channel,
                    lc.Call.UnitId, lc.Call.FrequencyHz, lc.Id)!)
                .ToList());
            var call = calls.Select(target.Resolve).FirstOrDefault(c => c is not null)
                       ?? calls.FirstOrDefault(c => c.IsTrunked) ?? calls.FirstOrDefault();
            if (call is null)
            {
                row.TestStatus = "There's no recorded call to send yet. Turn on Record calls for a scanner and wait for a call.";
                return;
            }
            if (MessageBox.Show($"Send your latest call ({call.What} at {call.Start.ToLocalTime():g}, from {call.Scanner}) to {target.Name} now?\n\n" +
                    "It's a real upload: listeners there can hear it.", "Send test", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.Yes) != MessageBoxResult.Yes)
            {
                row.TestStatus = "";
                return;
            }
            row.TestStatus = $"Sending {call.What} to {target.Name}…";
            var error = await _uploader.TestAsync(target, call);
            row.TestStatus = error is null
                ? $"Test worked: {target.Name} took {call.What} ({DateTime.Now:HH:mm:ss})."
                : $"Test failed: {error}";
            AddLog($"{target.Name}: test with {call.What}: {(error is null ? "sent" : error)}");
            if (error is null) OnResult(call, target, "sent (test)");
        }
        catch (Exception ex)
        {
            row.TestStatus = $"Test failed: {ex.Message}";
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    private void Add(UploadTargetRow row)
    {
        row.PropertyChanged += OnRowChanged;
        Targets.Add(row);
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UploadTargetRow.Problem) or nameof(UploadTargetRow.SystemIdLabel)
            or nameof(UploadTargetRow.TestStatus) or nameof(UploadTargetRow.IsTesting)) return;
        Changed();
    }

    private void Changed()
    {
        if (_loading) return;
        Apply();
        _save.Stop();
        _save.Start();
    }

    private void Apply() => _uploader.Targets = Targets.Select(r => r.ToTarget()).ToList();

    private void Save()
    {
        _save.Stop();
        _app.Uploads = Targets.Select(r => new UploadTargetSettings
        {
            Kind = r.Kind,
            Enabled = r.Enabled,
            Url = r.Url.Trim(),
            ProtectedApiKey = Secret.Protect(r.ApiKey.Trim()),
            SystemId = r.SystemId.Trim(),
            Systems = r.Systems.Trim(),
            Talkgroups = r.Talkgroups.Trim(),
            Channels = r.Channels.Trim(),
        }).ToList();
        _app.Save();
    }

    private void AddLog(string message)
    {
        Log.Insert(0, $"{DateTime.Now:HH:mm:ss}  {message}");
        while (Log.Count > 200) Log.RemoveAt(Log.Count - 1);
        AppLog.Info("Upload " + message);
    }

    public async ValueTask DisposeAsync()
    {
        if (_save.IsEnabled) Save();
        await _uploader.DisposeAsync();
        _http.Dispose();
    }
}
