using NAudio.Wave;

namespace Uniden.Audio;

/// <summary>Plays an <see cref="IAudioSource"/> through the default output device.</summary>
public sealed class AudioMonitor : IDisposable
{
    private readonly IAudioSource _source;
    private readonly BufferedWaveProvider _buffer;
    private readonly WaveOutEvent _out;

    public AudioMonitor(IAudioSource source)
    {
        _source = source;
        _buffer = new BufferedWaveProvider(source.Format)
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
        };
        _out = new WaveOutEvent { DesiredLatency = 200 };
        _out.Init(_buffer);
        _source.DataAvailable += OnData;
        _out.Play();
    }

    /// <summary>0.0 to 1.0.</summary>
    public float Volume
    {
        get => _out.Volume;
        set => _out.Volume = Math.Clamp(value, 0f, 1f);
    }

    private void OnData(ReadOnlyMemory<byte> pcm)
    {
        var bytes = pcm.ToArray();
        _buffer.AddSamples(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        _source.DataAvailable -= OnData;
        _out.Stop();
        _out.Dispose();
    }
}
