using System.IO;
using Uniden.Audio;
using Uniden.Audio.Rtsp;
using Uniden.Session;

namespace ScannerMaster.App;

/// <summary>
/// Runs one audio source for a connected scanner: starts it, retries every 10 s if it fails or
/// drops, and attaches the per-call recorder and the speaker monitor as requested.
/// Call from the UI thread; status events come back on it.
/// </summary>
public sealed class AudioController : IAsyncDisposable
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    private CancellationTokenSource? _cts;
    private Task? _run;
    private IAudioSource? _source;
    private CallAudioRecorder? _recorder;
    private AudioMonitor? _monitor;
    private AprsAudioTap? _aprs;
    private bool _decodeAprs;
    private string _folder = "";
    private bool _record;
    private bool _listen;

    public event Action<string>? StatusChanged;

    /// <summary>A packet decoded from this scanner's audio (raised on a background thread).</summary>
    public event Action<ScannerMaster.Aprs.AprsDecoded>? AprsDecoded;

    public bool IsActive => _cts is not null;

    private readonly List<Action<ReadOnlyMemory<byte>, int>> _taps = [];
    private Action<ReadOnlyMemory<byte>>? _tapHandler;

    /// <summary>
    /// Passes the audio, as 16-bit mono PCM blocks and their sample rate, to <paramref name="onAudio"/> (on the audio
    /// thread) until the handle is disposed; it carries on across the source restarting. Null when audio is off.
    /// </summary>
    public IDisposable? Tap(Action<ReadOnlyMemory<byte>, int> onAudio)
    {
        if (!IsActive) return null;
        lock (_taps) _taps.Add(onAudio);
        return new TapHandle(this, onAudio);
    }

    private sealed class TapHandle(AudioController owner, Action<ReadOnlyMemory<byte>, int> onAudio) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._taps) owner._taps.Remove(onAudio);
        }
    }

    private void HookTaps(IAudioSource source)
    {
        var format = source.Format;
        _tapHandler = data =>
        {
            Action<ReadOnlyMemory<byte>, int>[] taps;
            lock (_taps)
            {
                if (_taps.Count == 0) return;
                taps = [.. _taps];
            }
            var mono = format.Channels == 2 && format.BitsPerSample == 16 ? Downmix(data.Span) : data;
            if (format.BitsPerSample != 16) return;
            foreach (var tap in taps)
            {
                try { tap(mono, format.SampleRate); }
                catch (Exception) { /* a browser gone away mid-write; its handle is disposed separately */ }
            }
        };
        source.DataAvailable += _tapHandler;
    }

    private static byte[] Downmix(ReadOnlySpan<byte> stereo)
    {
        var frames = stereo.Length / 4;
        var mono = new byte[frames * 2];
        for (var k = 0; k < frames; k++)
        {
            var l = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(stereo[(4 * k)..]);
            var r = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(stereo[(4 * k + 2)..]);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(mono.AsSpan(2 * k), (short)((l + r) / 2));
        }
        return mono;
    }

    public void Start(Func<IAudioSource> factory, string recordingFolder, bool record, bool listen, bool decodeAprs = false)
    {
        _decodeAprs = decodeAprs;
        if (_cts is not null) throw new InvalidOperationException("Audio already running.");
        _folder = recordingFolder;
        _record = record;
        _listen = listen;
        _cts = new CancellationTokenSource();
        _run = RunAsync(factory, _cts.Token);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        if (cts is null) return;
        _cts = null;
        cts.Cancel();
        if (_run is not null)
        {
            try { await _run; } catch (OperationCanceledException) { }
        }
        cts.Dispose();
        StatusChanged?.Invoke("Audio off");
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    public void SetRecording(bool on, string folder)
    {
        _record = on;
        if (_folder != folder) { _folder = folder; DetachRecorder(); }
        if (_source is null) return;
        if (on && _recorder is null) _recorder = NewRecorder(_source);
        if (!on) DetachRecorder();
    }

    public void SetListening(bool on)
    {
        _listen = on;
        if (_source is null) return;
        if (on && _monitor is null) _monitor = TryCreateMonitor(_source);
        if (!on) { _monitor?.Dispose(); _monitor = null; }
    }

    public void SetAprs(bool on)
    {
        _decodeAprs = on;
        if (_source is null) return;
        if (on && _aprs is null) _aprs = TryCreateAprs(_source);
        if (!on) { _aprs?.Dispose(); _aprs = null; }
    }

    private CallAudioRecorder NewRecorder(IAudioSource source)
    {
        var recorder = new CallAudioRecorder(source, _folder);
        recorder.Failed += ex => StatusChanged?.Invoke($"Recording failed: {ex.Message}");
        return recorder;
    }

    /// <summary>Opens a recording for <paramref name="call"/>; returns its path or null when not recording.</summary>
    public string? BeginCall(CallRecord call)
    {
        try { return _recorder?.Begin(call); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StatusChanged?.Invoke($"Recording failed: {ex.Message}");
            return null;
        }
    }

    public string? EndCall()
    {
        try { return _recorder?.End(); }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Recording failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Between the transmissions of a sticky line: keeps the recording open without writing the gap.</summary>
    public string? PauseCall() => _recorder?.Pause();

    /// <summary>The sticky line continues: goes on writing its recording. False if it was lost (audio restarted).</summary>
    public bool ResumeCall() => _recorder?.Resume() ?? false;

    private async Task RunAsync(Func<IAudioSource> factory, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var source = factory();
            StatusChanged?.Invoke($"Audio: connecting to {source.Description}…");
            var stopped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.Stopped += e => stopped.TrySetResult(e);
            try
            {
                await source.StartAsync(ct);
                Attach(source);
                StatusChanged?.Invoke($"Audio: {Describe(source)}");
                var error = await stopped.Task.WaitAsync(ct);
                StatusChanged?.Invoke($"Audio stopped{(error is null ? "" : $": {error.Message}")}. Retrying in {RetryDelay.TotalSeconds:F0}s…");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Audio unavailable: {ex.Message} Retrying in {RetryDelay.TotalSeconds:F0}s…");
            }
            finally
            {
                Detach();
                await source.DisposeAsync();
            }

            try { await Task.Delay(RetryDelay, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Attach(IAudioSource source)
    {
        _source = source;
        HookTaps(source);
        if (_record) _recorder = NewRecorder(source);
        if (_listen) _monitor = TryCreateMonitor(source);
        if (_decodeAprs) _aprs = TryCreateAprs(source);
    }

    private void Detach()
    {
        if (_source is not null && _tapHandler is not null) _source.DataAvailable -= _tapHandler;
        _tapHandler = null;
        DetachRecorder();
        _monitor?.Dispose();
        _monitor = null;
        _aprs?.Dispose();
        _aprs = null;
        _source = null;
    }

    private void DetachRecorder()
    {
        _recorder?.Dispose();
        _recorder = null;
    }

    private AudioMonitor? TryCreateMonitor(IAudioSource source)
    {
        try { return new AudioMonitor(source); }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Cannot play audio: {ex.Message}");
            return null;
        }
    }

    private AprsAudioTap? TryCreateAprs(IAudioSource source)
    {
        try
        {
            var tap = new AprsAudioTap(source);
            tap.Decoded += d => AprsDecoded?.Invoke(d);
            return tap;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            StatusChanged?.Invoke($"Cannot decode APRS: {ex.Message}");
            return null;
        }
    }

    private static string Describe(IAudioSource s) => s switch
    {
        RtspAudioSource r => $"network stream {r.Codec} via {r.TransportMode}",
        _ => s.Description,
    };
}
