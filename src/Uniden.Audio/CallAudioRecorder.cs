using System.Text;
using NAudio.Wave;
using Uniden.Session;

namespace Uniden.Audio;

/// <summary>
/// Writes one WAV file per call. <see cref="Begin"/> on CallStarted, <see cref="End"/> on CallEnded.
/// A short pre-roll is kept so the start of a transmission isn't lost to the status-push delay.
/// Files are stored as &lt;root&gt;\yyyy-MM-dd\HHmmss_&lt;channel&gt;[_TG&lt;tgid&gt;].wav.
/// </summary>
public sealed class CallAudioRecorder : IDisposable
{
    private readonly IAudioSource _source;
    private readonly object _lock = new();
    private readonly byte[] _preRoll;
    private int _preRollFill;
    private int _preRollPos;
    private WaveFileWriter? _writer;
    private string? _path;

    public CallAudioRecorder(IAudioSource source, string rootFolder, TimeSpan? preRoll = null)
    {
        _source = source;
        RootFolder = rootFolder;
        var bytes = (int)(source.Format.AverageBytesPerSecond * (preRoll ?? TimeSpan.FromMilliseconds(750)).TotalSeconds);
        _preRoll = new byte[bytes - bytes % source.Format.BlockAlign];
        _source.DataAvailable += OnData;
    }

    public string RootFolder { get; }

    /// <summary>Starts a file for <paramref name="call"/> (ending any open one). Returns its path.</summary>
    public string Begin(CallRecord call)
    {
        lock (_lock)
        {
            CloseWriter();
            var local = call.Start.ToLocalTime();
            var dir = Path.Combine(RootFolder, local.ToString("yyyy-MM-dd"));
            Directory.CreateDirectory(dir);
            var name = $"{local:HHmmss}_{Sanitize(call.Channel ?? "unknown")}{(call.TalkgroupId is { } tg ? $"_TG{Sanitize(tg)}" : "")}";
            var path = Path.Combine(dir, name + ".wav");
            for (var i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{name}_{i}.wav");

            _writer = new WaveFileWriter(path, _source.Format);
            _path = path;
            // Pre-roll: oldest bytes first.
            if (_preRollFill == _preRoll.Length)
            {
                _writer.Write(_preRoll, _preRollPos, _preRoll.Length - _preRollPos);
                _writer.Write(_preRoll, 0, _preRollPos);
            }
            else
            {
                _writer.Write(_preRoll, 0, _preRollFill);
            }
            return path;
        }
    }

    /// <summary>Finishes the open file. Returns its path, or null if nothing was recording.</summary>
    public string? End()
    {
        lock (_lock)
        {
            var path = _path;
            CloseWriter();
            return path;
        }
    }

    public bool IsRecording
    {
        get { lock (_lock) return _writer is not null; }
    }

    private void OnData(ReadOnlyMemory<byte> pcm)
    {
        lock (_lock)
        {
            if (_writer is not null) _writer.Write(pcm.Span);
            AppendPreRoll(pcm.Span);
        }
    }

    private void AppendPreRoll(ReadOnlySpan<byte> data)
    {
        if (_preRoll.Length == 0) return;
        if (data.Length >= _preRoll.Length)
        {
            data[^_preRoll.Length..].CopyTo(_preRoll);
            _preRollPos = 0;
            _preRollFill = _preRoll.Length;
            return;
        }
        var first = Math.Min(data.Length, _preRoll.Length - _preRollPos);
        data[..first].CopyTo(_preRoll.AsSpan(_preRollPos));
        data[first..].CopyTo(_preRoll);
        _preRollPos = (_preRollPos + data.Length) % _preRoll.Length;
        _preRollFill = Math.Min(_preRoll.Length, _preRollFill + data.Length);
    }

    private void CloseWriter()
    {
        _writer?.Dispose();
        _writer = null;
        _path = null;
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s.Trim())
            sb.Append(Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c);
        var r = sb.ToString();
        return r.Length > 40 ? r[..40] : r;
    }

    public void Dispose()
    {
        _source.DataAvailable -= OnData;
        lock (_lock) CloseWriter();
    }
}
