using System.Text;
using NAudio.Wave;
using Uniden.Session;

namespace Uniden.Audio;

/// <summary>
/// Writes one WAV file per call. <see cref="Begin"/> on CallStarted, <see cref="End"/> on CallEnded.
/// A short pre-roll is kept so the start of a transmission isn't lost to the status-push delay.
/// Files are stored as &lt;root&gt;\yyyy-MM-dd\HHmmss_&lt;channel&gt;[_TG&lt;tgid&gt;].wav.
/// For the sticky call log, <see cref="Pause"/> and <see cref="Resume"/> leave out the silence between the
/// transmissions of one conversation, so its line keeps a single file.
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
    private bool _paused;
    private long _bytesSincePause;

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
            try
            {
                WritePreRoll(_preRollFill);
            }
            catch
            {
                CloseWriter();
                throw;
            }
            return path;
        }
    }

    /// <summary>Stops writing but keeps the file open for <see cref="Resume"/>. Returns its path, or null.</summary>
    public string? Pause()
    {
        lock (_lock)
        {
            if (_writer is null) return null;
            _paused = true;
            _bytesSincePause = 0;
            return _path;
        }
    }

    /// <summary>
    /// Goes on writing the paused file, starting with the pre-roll (but nothing written before the pause).
    /// Returns false when there is no paused file (the source restarted in between).
    /// </summary>
    public bool Resume()
    {
        lock (_lock)
        {
            if (_writer is null || !_paused) return false;
            _paused = false;
            try
            {
                WritePreRoll((int)Math.Min(_preRollFill, _bytesSincePause));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Fail(ex);
                return false;
            }
            return true;
        }
    }

    /// <summary>Writes the newest <paramref name="count"/> bytes of the pre-roll, oldest first.</summary>
    private void WritePreRoll(int count)
    {
        count -= count % _source.Format.BlockAlign;
        if (count <= 0 || _writer is null) return;
        var start = (_preRollPos - count + _preRoll.Length) % _preRoll.Length;
        if (_preRollFill < _preRoll.Length) start = _preRollFill - count; // not wrapped yet
        var first = Math.Min(count, _preRoll.Length - start);
        _writer.Write(_preRoll, start, first);
        if (count > first) _writer.Write(_preRoll, 0, count - first);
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
            if (_writer is not null && !_paused)
            {
                // A full disk or a removed drive ends this recording, not the audio (listening, APRS) or the call log.
                try { _writer.Write(pcm.Span); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Fail(ex); }
            }
            else if (_paused) _bytesSincePause += pcm.Length;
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

    /// <summary>Raised (on the audio thread) when writing a recording fails; that recording ends.</summary>
    public event Action<Exception>? Failed;

    private void Fail(Exception ex)
    {
        CloseWriter();
        try { Failed?.Invoke(ex); } catch { /* a status message must not stop the audio */ }
    }

    private void CloseWriter()
    {
        // Finishing the file writes its header; if the drive has gone, the recording is lost but nothing else is.
        try { _writer?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        _writer = null;
        _path = null;
        _paused = false;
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
