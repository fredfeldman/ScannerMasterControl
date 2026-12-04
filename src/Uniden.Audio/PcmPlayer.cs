using NAudio.Wave;

namespace Uniden.Audio;

/// <summary>Plays mono float samples (±1) as they are made, through the default output device.</summary>
public sealed class PcmPlayer : IDisposable
{
    private readonly BufferedWaveProvider _buffer;
    private readonly WaveOutEvent _out;

    public PcmPlayer(int sampleRate)
    {
        _buffer = new BufferedWaveProvider(new WaveFormat(sampleRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
        };
        _out = new WaveOutEvent { DesiredLatency = 250 };
        _out.Init(_buffer);
        _out.Play();
    }

    /// <summary>0.0 to 1.0.</summary>
    public float Volume { get; set; } = 1;

    /// <summary>Queues samples to play. Callable from any thread.</summary>
    public void Add(ReadOnlySpan<float> samples)
    {
        var volume = Volume;
        var bytes = new byte[samples.Length * 2];
        for (var k = 0; k < samples.Length; k++)
        {
            var v = (short)Math.Clamp(samples[k] * volume * 32767f, -32768f, 32767f);
            bytes[2 * k] = (byte)v;
            bytes[2 * k + 1] = (byte)(v >> 8);
        }
        _buffer.AddSamples(bytes, 0, bytes.Length);
    }

    public void Dispose()
    {
        _out.Stop();
        _out.Dispose();
    }
}
