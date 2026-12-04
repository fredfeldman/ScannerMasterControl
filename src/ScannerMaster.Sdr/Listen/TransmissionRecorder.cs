using System.Globalization;
using System.Text;

namespace ScannerMaster.Sdr.Listen;

/// <summary>
/// Saves what the SDR hears as WAV files, one per transmission: a file starts when the squelch opens and ends once
/// it has stayed closed for <see cref="HangSeconds"/>, so the short gaps in a conversation stay in one file. Files
/// go in &lt;folder&gt;\yyyy-MM-dd\HHmmss_&lt;MHz&gt;.wav (16 kHz, 16-bit mono). Transmissions shorter than
/// <see cref="MinimumSeconds"/> (a squelch tail, a click) are thrown away.
/// </summary>
public sealed class TransmissionRecorder(string folder, long frequencyHz, Func<DateTime>? clock = null) : IDisposable
{
    public const double HangSeconds = 2;
    public const double MinimumSeconds = 0.5;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.Now);
    private FileStream? _file;
    private string? _path;
    private long _samples;
    private long _audioSamples;
    private double _closedSeconds;

    /// <summary>The frequency the files are named after.</summary>
    public long FrequencyHz => frequencyHz;

    /// <summary>Files kept so far.</summary>
    public List<string> Saved { get; } = [];

    /// <summary>The file being written, or null.</summary>
    public string? Recording => _path;

    /// <summary>Takes one block of audio and whether the squelch was open for it.</summary>
    public void Add(ReadOnlySpan<float> audio, bool open)
    {
        if (open)
        {
            _closedSeconds = 0;
            if (_file is null) Begin();
        }
        else if (_file is not null)
        {
            _closedSeconds += audio.Length / (double)Demodulator.AudioRate;
            if (_closedSeconds >= HangSeconds)
            {
                End();
                return;
            }
        }
        if (_file is null) return;
        var bytes = new byte[audio.Length * 2];
        for (var k = 0; k < audio.Length; k++)
        {
            var v = (short)Math.Clamp(audio[k] * 32767f, -32768f, 32767f);
            bytes[2 * k] = (byte)v;
            bytes[2 * k + 1] = (byte)(v >> 8);
        }
        _file.Write(bytes);
        _samples += audio.Length;
        if (open) _audioSamples = _samples;
    }

    /// <summary>Ends the file being written (keeping it if it is long enough).</summary>
    public void End()
    {
        if (_file is null) return;
        // Leave out the silence after the last open block.
        var keep = Math.Min(_samples, _audioSamples + Demodulator.AudioRate / 4);
        _file.SetLength(44 + keep * 2);
        WriteHeader(_file, keep);
        _file.Dispose();
        _file = null;
        if (keep < MinimumSeconds * Demodulator.AudioRate)
        {
            try { File.Delete(_path!); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        else Saved.Add(_path!);
        _path = null;
    }

    private void Begin()
    {
        var now = _clock();
        var dir = Path.Combine(folder, now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        var name = $"{now.ToString("HHmmss", CultureInfo.InvariantCulture)}_{(frequencyHz / 1e6).ToString("0.00000", CultureInfo.InvariantCulture)}";
        var path = Path.Combine(dir, name + ".wav");
        for (var i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{name}_{i}.wav");
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite);
        _path = path;
        _samples = _audioSamples = 0;
        _closedSeconds = 0;
        WriteHeader(_file, 0);
    }

    private static void WriteHeader(FileStream file, long samples)
    {
        const int Rate = Demodulator.AudioRate;
        var header = new byte[44];
        void Text(int at, string s) => Encoding.ASCII.GetBytes(s).CopyTo(header, at);
        void Int(int at, int v) => BitConverter.GetBytes(v).CopyTo(header, at);
        void Short(int at, short v) => BitConverter.GetBytes(v).CopyTo(header, at);
        var data = (int)Math.Min(int.MaxValue - 36, samples * 2);
        Text(0, "RIFF");
        Int(4, 36 + data);
        Text(8, "WAVE");
        Text(12, "fmt ");
        Int(16, 16);
        Short(20, 1);           // PCM
        Short(22, 1);           // mono
        Int(24, Rate);
        Int(28, Rate * 2);
        Short(32, 2);
        Short(34, 16);
        Text(36, "data");
        Int(40, data);
        var at = file.Position;
        file.Position = 0;
        file.Write(header);
        file.Position = Math.Max(at, 44);
    }

    public void Dispose() => End();
}
