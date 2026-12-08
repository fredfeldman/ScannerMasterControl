using System.IO;
using System.Threading.Channels;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using ScannerMaster.Core;
using Whisper.net;
using Whisper.net.Ggml;

namespace ScannerMaster.App.ViewModels;

/// <summary>A Whisper model the user can choose: bigger ones hear better and take longer.</summary>
public sealed record SpeechModel(string Key, string Label, GgmlType Type, int SizeMb)
{
    public override string ToString() => Label;
}

/// <summary>
/// Speech to text on this PC (whisper.cpp through Whisper.net): turns each recorded call into text as it is logged, and
/// can catch up on earlier calls. The text is kept with the call in calls.db, shown in the call logs and the web remote,
/// and searched by the call log filters. Nothing leaves the PC; the model is downloaded once, when the user asks.
/// </summary>
public sealed partial class SpeechToTextViewModel : ObservableObject, IAsyncDisposable
{
    public static IReadOnlyList<SpeechModel> Models { get; } =
    [
        new("tiny.en", "Tiny (English, fastest, 75 MB)", GgmlType.TinyEn, 75),
        new("base.en", "Base (English, 142 MB)", GgmlType.BaseEn, 142),
        new("small.en", "Small (English, best, slower, 466 MB)", GgmlType.SmallEn, 466),
        new("base", "Base (any language, 142 MB)", GgmlType.Base, 142),
    ];

    /// <summary>Recordings shorter than this are too short to hold words worth keeping.</summary>
    private static readonly TimeSpan MinLength = TimeSpan.FromSeconds(0.6);

    private readonly AppSettings _app;
    private readonly CallLog _log;
    private readonly Dispatcher _ui;
    private readonly Channel<(long Id, string Path)> _queue = Channel.CreateBounded<(long, string)>(
        new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private CancellationTokenSource? _downloadCts;
    private WhisperFactory? _factory;
    private string? _factoryModel;
    private int _waiting;

    public SpeechToTextViewModel(AppSettings app, CallLog log, Dispatcher ui)
    {
        _app = app;
        _log = log;
        _ui = ui;
        _enabled = app.SpeechToText.Enabled;
        _model = Models.FirstOrDefault(m => m.Key == app.SpeechToText.Model) ?? Models[1];
        _worker = Task.Run(WorkAsync);
        UpdateStatus();
    }

    /// <summary>Raised on the UI thread when a call's transcript is stored (call ID, text).</summary>
    public event Action<long, string>? Transcribed;

    /// <summary>Transcribe each recorded call as it is logged.</summary>
    [ObservableProperty] private bool _enabled;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelReady))]
    [NotifyCanExecuteChangedFor(nameof(DownloadModelCommand), nameof(TranscribeEarlierCommand))]
    private SpeechModel _model;

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(DownloadModelCommand), nameof(CancelDownloadCommand))]
    private bool _isDownloading;

    [ObservableProperty] private string _status = "";

    private string ModelFolder => Path.Combine(AppPaths.DataFolder, "models");
    private string ModelPath(SpeechModel m) => Path.Combine(ModelFolder, $"ggml-{m.Key}.bin");

    /// <summary>The chosen model is on this PC.</summary>
    public bool ModelReady => File.Exists(ModelPath(Model));

    partial void OnEnabledChanged(bool value)
    {
        _app.SpeechToText.Enabled = value;
        _app.Save();
        UpdateStatus();
    }

    partial void OnModelChanged(SpeechModel value)
    {
        _app.SpeechToText.Model = value.Key;
        _app.Save();
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (IsDownloading) return;
        var waiting = Volatile.Read(ref _waiting);
        Status = !ModelReady ? $"Download the model first ({Model.SizeMb} MB, once). Speech to text runs on this PC; nothing is sent anywhere."
            : waiting > 0 ? $"{waiting:N0} call(s) waiting to be turned into text…"   // earlier calls are worked through even when it's off
            : !Enabled ? "Off. Tick it to turn new recorded calls into text."
            : "On: new recorded calls are turned into text.";
    }

    /// <summary>A scanner logged a call (UI thread): queue its recording when speech to text is on.</summary>
    public void Heard(long callId, string? audioPath)
    {
        if (!Enabled || !ModelReady || callId <= 0 || audioPath is null) return;
        Enqueue(callId, audioPath);
    }

    private void Enqueue(long id, string path)
    {
        if (_queue.Writer.TryWrite((id, path))) Interlocked.Increment(ref _waiting);
        UpdateStatus();
    }

    private bool CanDownload() => !IsDownloading && !ModelReady;

    /// <summary>Downloads the chosen model from Hugging Face (ggerganov/whisper.cpp) into the app's data folder.</summary>
    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadModelAsync()
    {
        var model = Model;
        var path = ModelPath(model);
        var temp = path + ".download";
        IsDownloading = true;
        _downloadCts = new CancellationTokenSource();
        var ct = _downloadCts.Token;
        try
        {
            Directory.CreateDirectory(ModelFolder);
            Status = $"Downloading the {model.Key} model ({model.SizeMb} MB)…";
            await Task.Run(async () =>
            {
                await using var source = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(model.Type, cancellationToken: ct);
                await using (var file = File.Create(temp))
                {
                    var buffer = new byte[1 << 16];
                    long done = 0, lastShown = 0;
                    int n;
                    while ((n = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, n), ct);
                        done += n;
                        if (done - lastShown >= 4 << 20)
                        {
                            lastShown = done;
                            var mb = done / (1 << 20);
                            _ = _ui.BeginInvoke(() => Status = $"Downloading the {model.Key} model: {mb} of about {model.SizeMb} MB…");
                        }
                    }
                }
                File.Move(temp, path, overwrite: true);
            }, ct);
            Status = $"The {model.Key} model is ready.";
            AppLog.Info($"Speech to text: downloaded model {model.Key}");
        }
        catch (OperationCanceledException)
        {
            Status = "Download stopped.";
        }
        catch (Exception ex)
        {
            AppLog.Error("Speech to text: model download failed", ex);
            Status = $"The download failed: {ex.Message}";
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            _downloadCts?.Dispose();
            _downloadCts = null;
            IsDownloading = false;
            OnPropertyChanged(nameof(ModelReady));
            DownloadModelCommand.NotifyCanExecuteChanged();
            TranscribeEarlierCommand.NotifyCanExecuteChanged();
            if (ModelReady) UpdateStatus();
        }
    }

    private bool CanCancelDownload() => IsDownloading;

    [RelayCommand(CanExecute = nameof(CanCancelDownload))]
    private void CancelDownload() => _downloadCts?.Cancel();

    private bool CanTranscribeEarlier() => ModelReady;

    /// <summary>Queues the latest 200 recorded calls that have no text yet.</summary>
    [RelayCommand(CanExecute = nameof(CanTranscribeEarlier))]
    private async Task TranscribeEarlierAsync()
    {
        var calls = await Task.Run(() => _log.WithoutTranscript(200));
        var queued = 0;
        foreach (var c in calls.Where(c => c.AudioPath is not null && File.Exists(c.AudioPath)))
        {
            Enqueue(c.Id, c.AudioPath!);
            queued++;
        }
        Status = queued == 0 ? "Every recorded call already has its text." : $"{queued:N0} earlier call(s) queued to be turned into text…";
    }

    private async Task WorkAsync()
    {
        var ct = _cts.Token;
        try
        {
            await foreach (var (id, path) in _queue.Reader.ReadAllAsync(ct))
            {
                Interlocked.Decrement(ref _waiting);
                string text;
                try
                {
                    text = await TranscribeAsync(path, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Speech to text: call {id} ({Path.GetFileName(path)}) failed: {ex.Message}");
                    _ = _ui.BeginInvoke(() => Status = $"Couldn't turn a call into text: {ex.Message}");
                    continue;
                }
                try
                {
                    _log.SetTranscript(id, text);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Speech to text: could not store a transcript", ex);
                    continue;
                }
                _ = _ui.BeginInvoke(() =>
                {
                    Transcribed?.Invoke(id, text);
                    UpdateStatus();
                });
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The words in a recording ("" when it holds none worth keeping).</summary>
    private async Task<string> TranscribeAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return "";
        var samples = ReadMono16k(path);
        if (samples.Length < MinLength.TotalSeconds * 16_000) return "";
        var model = Model;
        if (_factory is null || _factoryModel != model.Key)
        {
            _factory?.Dispose();
            _factory = WhisperFactory.FromPath(ModelPath(model));
            _factoryModel = model.Key;
        }
        var builder = _factory.CreateBuilder()
            .WithThreads(Math.Max(1, Environment.ProcessorCount / 2))
            .WithNoContext()
            .WithSingleSegment();
        builder = model.Key.EndsWith(".en", StringComparison.Ordinal) ? builder.WithLanguage("en") : builder.WithLanguageDetection();
        await using var processor = builder.Build();
        var parts = new List<string>();
        await foreach (var segment in processor.ProcessAsync(samples, ct))
        {
            var t = segment.Text.Trim();
            if (t.Length > 0 && !IsNoise(t)) parts.Add(t);
        }
        return string.Join(" ", parts);
    }

    /// <summary>Whisper's markers for no speech ("[BLANK_AUDIO]", "(static)", "[Music]").</summary>
    private static bool IsNoise(string t) =>
        (t.StartsWith('[') && t.EndsWith(']')) || (t.StartsWith('(') && t.EndsWith(')')) || t is "." or "you" or "Thank you.";

    /// <summary>The recording as 16 kHz mono samples, as Whisper wants them.</summary>
    private static float[] ReadMono16k(string path)
    {
        using var reader = new AudioFileReader(path);
        ISampleProvider sp = reader;
        if (sp.WaveFormat.Channels > 1) sp = new StereoToMonoSampleProvider(sp) { LeftVolume = 0.5f, RightVolume = 0.5f };
        if (sp.WaveFormat.SampleRate != 16_000) sp = new WdlResamplingSampleProvider(sp, 16_000);
        var result = new List<float>(16_000 * 30);
        var buffer = new float[16_000];
        int n;
        while ((n = sp.Read(buffer, 0, buffer.Length)) > 0) result.AddRange(buffer.AsSpan(0, n));
        return result.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _downloadCts?.Cancel();
        await _cts.CancelAsync();
        try { await _worker; } catch { /* stopping */ }
        _factory?.Dispose();
        _cts.Dispose();
    }
}
