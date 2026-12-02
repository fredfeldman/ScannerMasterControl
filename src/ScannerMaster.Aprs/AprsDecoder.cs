using System.Buffers.Binary;

namespace ScannerMaster.Aprs;

/// <summary>A decoded AX.25 frame, with the APRS reading of it when it is an APRS (UI) frame.</summary>
public sealed record AprsDecoded(Ax25Frame Frame, AprsPacket? Packet, double PositionSeconds)
{
    public string Tnc2 => Frame.ToTnc2();
}

/// <summary>
/// Decodes 1200-baud AFSK packet radio (APRS) from audio. Several demodulators run side by side with
/// different settings, because scanner audio has varying amounts of de-emphasis and filtering; the same
/// frame from more than one is reported once. Not thread-safe: feed it from one thread.
/// </summary>
public sealed class AprsDecoder
{
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(2);

    private readonly AfskDemodulator[] _demods;
    private readonly Dictionary<string, long> _recent = [];
    private long _samples;
    private float[] _buffer = new float[4096];

    private readonly Upsampler? _upsampler;
    private readonly int _factor;
    private float[] _upBuffer = [];

    /// <summary>The input sample rate.</summary>
    public int SampleRate { get; }

    /// <summary>Frames found by each demodulator (before duplicates are dropped); for diagnostics.</summary>
    internal int[] DebugCounts => _counts;
    private readonly int[] _counts;

    /// <summary>Raised (on the feeding thread) once per distinct frame.</summary>
    public event Action<AprsDecoded>? Decoded;

    public AprsDecoder(int sampleRate)
    {
        if (sampleRate < 7000) throw new ArgumentOutOfRangeException(nameof(sampleRate), "At least 8000 samples per second are needed.");
        SampleRate = sampleRate;
        // Demodulate at 16 kHz or more: 8 kHz (the SDS200 network stream) is upsampled first.
        _factor = sampleRate >= 16000 ? 1 : (int)Math.Ceiling(16000.0 / sampleRate);
        if (_factor > 1) _upsampler = new Upsampler(_factor);
        var rate = sampleRate * _factor;
        float[] gains = [1, 1.25f, 0.8f];
        _demods =
        [
            new(rate, agc: true, spaceGain: 1, prefilter: true, f => OnFrame(f, 0)),
            new(rate, agc: true, spaceGain: 1, prefilter: false, f => OnFrame(f, 1)),
            // Fixed tone weights for audio with de-emphasis (space weaker) or pre-emphasis (space stronger).
            .. gains.Select((g, i) => new AfskDemodulator(rate, agc: false, spaceGain: g, prefilter: true, f => OnFrame(f, 2 + i))),
        ];
        _counts = new int[_demods.Length];
    }

    public void Process(ReadOnlySpan<float> samples)
    {
        // Short blocks keep PositionSeconds (and the duplicate window) accurate to a few milliseconds.
        const int block = 256;
        for (var start = 0; start < samples.Length; start += block)
        {
            var part = samples.Slice(start, Math.Min(block, samples.Length - start));
            var input = part;
            if (_upsampler is not null)
            {
                var n = part.Length * _factor;
                if (_upBuffer.Length < n) _upBuffer = new float[n];
                _upsampler.Process(part, _upBuffer);
                input = _upBuffer.AsSpan(0, n);
            }
            foreach (var d in _demods) d.Process(input);
            _samples += part.Length;
        }
    }

    /// <summary>16-bit little-endian PCM; with several channels only the first is used.</summary>
    public void ProcessPcm16(ReadOnlySpan<byte> pcm, int channels = 1)
    {
        var frameBytes = 2 * Math.Max(1, channels);
        var n = pcm.Length / frameBytes;
        if (_buffer.Length < n) _buffer = new float[n];
        for (var i = 0; i < n; i++)
            _buffer[i] = BinaryPrimitives.ReadInt16LittleEndian(pcm[(i * frameBytes)..]) / 32768f;
        Process(_buffer.AsSpan(0, n));
    }

    private void OnFrame(byte[] bytes, int demod)
    {
        _counts[demod]++;
        var key = Convert.ToHexString(bytes);
        var window = (long)(DuplicateWindow.TotalSeconds * SampleRate);
        if (_recent.TryGetValue(key, out var at) && _samples - at < window) return;
        _recent[key] = _samples;
        if (_recent.Count > 64)
            foreach (var old in _recent.Where(kv => _samples - kv.Value >= window).Select(kv => kv.Key).ToList())
                _recent.Remove(old);

        var frame = Ax25Frame.TryParse(bytes);
        if (frame is null) return;
        var packet = frame.IsAprs ? AprsPacket.Parse(frame) : null;
        Decoded?.Invoke(new AprsDecoded(frame, packet, (double)_samples / SampleRate));
    }
}
