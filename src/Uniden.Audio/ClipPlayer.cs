using NAudio.Wave;

namespace Uniden.Audio;

/// <summary>Plays recorded call WAV files, one at a time.</summary>
public sealed class ClipPlayer : IDisposable
{
    private WaveOutEvent? _out;
    private WaveFileReader? _reader;

    public string? NowPlaying { get; private set; }

    /// <summary>Raised (on a NAudio thread) when playback ends or is stopped.</summary>
    public event Action? Finished;

    public void Play(string path)
    {
        Stop();
        var reader = new WaveFileReader(path);
        var output = new WaveOutEvent();
        output.Init(reader);
        output.PlaybackStopped += (_, _) =>
        {
            if (!ReferenceEquals(output, _out)) return;
            Cleanup();
            Finished?.Invoke();
        };
        _reader = reader;
        _out = output;
        NowPlaying = path;
        output.Play();
    }

    public void Stop()
    {
        var o = _out;
        if (o is null) return;
        Cleanup();
        o.Stop();
        Finished?.Invoke();
    }

    private void Cleanup()
    {
        _out?.Dispose();
        _reader?.Dispose();
        _out = null;
        _reader = null;
        NowPlaying = null;
    }

    public void Dispose() => Stop();
}
