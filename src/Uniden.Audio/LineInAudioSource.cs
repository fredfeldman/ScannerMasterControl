using NAudio.Wave;

namespace Uniden.Audio;

/// <summary>A Windows recording device (MME), for audio cabled from the scanner's speaker/line out.</summary>
public sealed record CaptureDevice(int Number, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// Captures scanner audio from a sound-card input. This works for both SDS100 and SDS200.
/// Windows resamples to the requested 16 kHz mono format.
/// </summary>
public sealed class LineInAudioSource : IAudioSource
{
    private readonly CaptureDevice _device;
    private WaveInEvent? _waveIn;
    private bool _stopping;

    public LineInAudioSource(CaptureDevice device) => _device = device;

    public static IReadOnlyList<CaptureDevice> Devices() =>
        Enumerable.Range(0, WaveInEvent.DeviceCount)
            .Select(i => new CaptureDevice(i, WaveInEvent.GetCapabilities(i).ProductName))
            .ToList();

    public string Description => $"Line in: {_device.Name}";

    public WaveFormat Format { get; } = new(16000, 16, 1);

    public bool IsRunning => _waveIn is not null;

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;
    public event Action<Exception?>? Stopped;

    public Task StartAsync(CancellationToken ct)
    {
        if (_waveIn is not null) throw new InvalidOperationException("Already started.");
        _stopping = false;
        var w = new WaveInEvent { DeviceNumber = _device.Number, WaveFormat = Format, BufferMilliseconds = 50, NumberOfBuffers = 4 };
        w.DataAvailable += (_, e) => DataAvailable?.Invoke(e.Buffer.AsMemory(0, e.BytesRecorded));
        w.RecordingStopped += (_, e) =>
        {
            if (!_stopping) Stopped?.Invoke(e.Exception);
        };
        w.StartRecording();
        _waveIn = w;
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        _stopping = true;
        var w = _waveIn;
        _waveIn = null;
        if (w is not null)
        {
            try { w.StopRecording(); } catch { /* device gone */ }
            w.Dispose();
        }
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
