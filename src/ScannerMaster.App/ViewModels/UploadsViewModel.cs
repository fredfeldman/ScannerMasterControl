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

    public UploadTarget ToTarget() => new(Kind, Enabled, Url.Trim(), ApiKey.Trim(), SystemId.Trim(), Systems, Talkgroups);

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
        if (e.PropertyName is not (nameof(Problem) or nameof(SystemIdLabel)))
        {
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(Problem)));
            if (e.PropertyName == nameof(Kind)) base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(SystemIdLabel)));
        }
    }
}

/// <summary>
/// The "Uploads" tab: sends finished, recorded trunked calls to rdio-scanner, OpenMHz or Broadcastify Calls.
/// The user's own API keys are kept encrypted in settings.json.
/// </summary>
public sealed partial class UploadsViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettings _app;
    private readonly Dispatcher _ui;
    private readonly HttpClient _http;
    private readonly CallUploader _uploader;
    private readonly DispatcherTimer _save;
    private bool _loading;

    public UploadsViewModel(AppSettings app, Dispatcher ui)
    {
        _app = app;
        _ui = ui;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ScannerMasterControl/{typeof(UploadsViewModel).Assembly.GetName().Version?.ToString(3) ?? "1"}");
        _uploader = new CallUploader(_http, M4aEncoder.EncodeAsync);
        _uploader.Log += m => _ui.BeginInvoke(() => AddLog(m));
        _uploader.Changed += () => _ui.BeginInvoke(() => Status = _uploader.Summary());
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

    /// <summary>A scanner finished a call: queue it for every target that wants it.</summary>
    public void Heard(string scanner, CallRecord call, string? audioPath)
    {
        var label = IdBook.Default.NameOf(IdKind.Talkgroup, call.TalkgroupId, call.System) ?? call.Channel;
        if (UploadCall.From(scanner, audioPath, call.Start, call.End, call.System, call.TalkgroupId, label, call.UnitId, call.FrequencyHz) is { } u)
            _uploader.Enqueue(u);
    }

    private void Add(UploadTargetRow row)
    {
        row.PropertyChanged += OnRowChanged;
        Targets.Add(row);
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UploadTargetRow.Problem) or nameof(UploadTargetRow.SystemIdLabel)) return;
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
