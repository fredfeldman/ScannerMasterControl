namespace ScannerMaster.Sdr.HackRf;

/// <summary>
/// Turns the HackRF's sweep-mode transfers into spectrum rows, the same way hackrf_sweep does. Each
/// 16 KiB block starts with 0x7F 0x7F and the block's frequency (u64, little-endian, Hz); the last
/// <see cref="FftSize"/> I/Q pairs (signed 8-bit) are windowed (Hann) and transformed. In interleaved
/// mode the radio is tuned to frequency + 7.5 MHz, so two quarter-bands of the 20 MHz FFT are kept:
/// -7.5…-2.5 MHz from the centre becomes the row [frequency, frequency + 5 MHz], and +2.5…+7.5 MHz
/// the row [frequency + 10 MHz, frequency + 15 MHz]. Rows start once the first sweep begins.
/// </summary>
public sealed class HackRfSweepDecoder
{
    public const int SampleRate = 20_000_000;
    public const int BytesPerBlock = 16_384;
    public const int TuneStepMHz = SampleRate / 1_000_000;
    public const int OffsetHz = 7_500_000;
    private const ulong MaxHz = 7_250_000_000;

    private readonly Fft _fft;
    private readonly float[] _window, _re, _im;
    private readonly ulong _firstHz;
    private bool _started;

    /// <param name="binHz">Requested bin width (2445 Hz to 5 MHz).</param>
    /// <param name="firstMHz">Start of the (first) sweep range in MHz; rows start at its first block.</param>
    public HackRfSweepDecoder(double binHz, int firstMHz)
    {
        FftSize = FftSizeFor(binHz);
        _fft = new Fft(FftSize);
        _window = new float[FftSize];
        for (var i = 0; i < FftSize; i++) _window[i] = (float)(0.5 * (1 - Math.Cos(2 * Math.PI * i / (FftSize - 1))));
        _re = new float[FftSize];
        _im = new float[FftSize];
        _firstHz = (ulong)firstMHz * 1_000_000;
    }

    public int FftSize { get; }
    public double BinHz => SampleRate / (double)FftSize;

    /// <summary>Full sweeps started so far.</summary>
    public long Sweeps { get; private set; }

    /// <summary>hackrf_sweep's FFT size for a bin width: 20 MHz / bin, rounded up to an odd multiple of four.</summary>
    public static int FftSizeFor(double binHz)
    {
        var n = (int)(SampleRate / Math.Clamp(binHz, 2_445, 5_000_000));
        n = Math.Clamp(n, 4, 8_180);
        while ((n + 4) % 8 != 0) n++;
        return n;
    }

    /// <summary>The sweep ranges (MHz pairs) for a span: whole 20 MHz steps from the start, as hackrf_sweep plans them.</summary>
    public static ushort[] PlanRange(long startHz, long stopHz)
    {
        var lo = (int)Math.Floor(startHz / 1e6);
        var hi = (int)Math.Ceiling(stopHz / 1e6);
        if (hi <= lo) hi = lo + 1;
        var steps = 1 + (hi - lo - 1) / TuneStepMHz;
        return [(ushort)lo, (ushort)(lo + steps * TuneStepMHz)];
    }

    /// <summary>Decodes one transfer (any number of whole blocks) into rows.</summary>
    public List<SpectrumRow> Decode(ReadOnlySpan<byte> transfer, DateTime time)
    {
        var rows = new List<SpectrumRow>();
        for (var at = 0; at + BytesPerBlock <= transfer.Length; at += BytesPerBlock)
        {
            var block = transfer.Slice(at, BytesPerBlock);
            if (block[0] != 0x7F || block[1] != 0x7F) continue;
            var hz = BitConverter.ToUInt64(block.Slice(2, 8));
            if (hz == _firstHz)
            {
                if (_started) Sweeps++;
                _started = true;
            }
            if (!_started || hz > MaxHz) continue;

            var samples = block[(BytesPerBlock - FftSize * 2)..];
            for (var i = 0; i < FftSize; i++)
            {
                _re[i] = (sbyte)samples[2 * i] * _window[i] / 128f;
                _im[i] = (sbyte)samples[2 * i + 1] * _window[i] / 128f;
            }
            _fft.Forward(_re, _im);
            var quarter = FftSize / 4;
            rows.Add(new SpectrumRow(time, (long)hz, BinHz, Power(1 + FftSize * 5 / 8, quarter)));
            rows.Add(new SpectrumRow(time, (long)hz + SampleRate / 2, BinHz, Power(1 + FftSize / 8, quarter)));
        }
        return rows;
    }

    /// <summary>dB of <paramref name="count"/> bins from <paramref name="first"/>, scaled by 1/N as hackrf_sweep does.</summary>
    private float[] Power(int first, int count)
    {
        var db = new float[count];
        var scale = 1f / FftSize;
        for (var i = 0; i < count; i++)
        {
            var r = _re[first + i] * scale;
            var m = _im[first + i] * scale;
            var p = r * r + m * m;
            db[i] = p > 0 ? 10f * MathF.Log10(p) : -150f;
        }
        return db;
    }
}
