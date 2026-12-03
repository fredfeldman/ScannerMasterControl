namespace ScannerMaster.Sdr.HackRf;

/// <summary>
/// Turns the HackRF's sweep-mode transfers into spectrum rows, the same way hackrf_sweep does. Each
/// 16 KiB block starts with 0x7F 0x7F and the block's frequency (u64, little-endian, Hz); the last
/// <see cref="FftSize"/> I/Q pairs (signed 8-bit) go through <see cref="QuarterBandTransform"/>, which
/// gives the rows [frequency, frequency + 5 MHz] and [frequency + 10 MHz, frequency + 15 MHz]. Rows
/// start once the first sweep begins.
/// </summary>
public sealed class HackRfSweepDecoder
{
    public const int SampleRate = QuarterBandTransform.SampleRate;
    public const int BytesPerBlock = 16_384;
    public const int TuneStepMHz = QuarterBandTransform.StepHz / 1_000_000;
    public const int OffsetHz = QuarterBandTransform.OffsetHz;
    private const ulong MaxHz = 7_250_000_000;

    private readonly QuarterBandTransform _transform;
    private readonly ulong _firstHz;
    private bool _started;

    /// <param name="binHz">Requested bin width (2445 Hz to 5 MHz).</param>
    /// <param name="firstMHz">Start of the (first) sweep range in MHz; rows start at its first block.</param>
    public HackRfSweepDecoder(double binHz, int firstMHz)
    {
        _transform = new QuarterBandTransform(binHz);
        _firstHz = (ulong)firstMHz * 1_000_000;
    }

    public int FftSize => _transform.FftSize;
    public double BinHz => _transform.BinHz;

    /// <summary>Full sweeps started so far.</summary>
    public long Sweeps { get; private set; }

    public static int FftSizeFor(double binHz) => QuarterBandTransform.FftSizeFor(binHz);

    /// <summary>The sweep range as libhackrf takes it: one MHz pair, widened to whole 20 MHz steps.</summary>
    public static ushort[] PlanRange(long startHz, long stopHz)
    {
        var (lo, hi) = QuarterBandTransform.PlanRange(startHz, stopHz);
        return [(ushort)lo, (ushort)hi];
    }

    /// <summary>Decodes one transfer (any number of whole blocks) into rows.</summary>
    public List<SpectrumRow> Decode(ReadOnlySpan<byte> transfer, DateTime time)
    {
        var rows = new List<SpectrumRow>();
        var n = _transform.FftSize;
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

            var samples = block[(BytesPerBlock - n * 2)..];
            var re = _transform.Re;
            var im = _transform.Im;
            for (var i = 0; i < n; i++)
            {
                re[i] = (sbyte)samples[2 * i] / 128f;
                im[i] = (sbyte)samples[2 * i + 1] / 128f;
            }
            var (low, high) = _transform.Transform((long)hz, time);
            rows.Add(low);
            rows.Add(high);
        }
        return rows;
    }
}
