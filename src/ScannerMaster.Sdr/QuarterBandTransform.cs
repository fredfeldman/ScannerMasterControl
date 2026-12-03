namespace ScannerMaster.Sdr;

/// <summary>
/// hackrf_sweep's way of turning one tuning into spectrum: 20 MS/s with the radio tuned 7.5 MHz above
/// the block frequency f; a Hann-windowed FFT of N points (an odd multiple of four, about 20 MHz / bin);
/// power scaled by 1/N; and two quarter-bands kept, -7.5…-2.5 MHz from the LO as the row [f, f+5 MHz]
/// and +2.5…+7.5 MHz as [f+10, f+15 MHz]. The LO itself (and its DC spike) is never shown. Tuning to
/// f and f+5 MHz in each 20 MHz step covers the range without gaps. Used by the HackRF (whose firmware
/// steps the tuning) and the bladeRF (where the app does). Samples are full scale at ±1.
/// </summary>
public sealed class QuarterBandTransform
{
    public const int SampleRate = 20_000_000;
    public const int OffsetHz = 7_500_000;
    public const int StepHz = 20_000_000;

    private readonly Fft _fft;
    private readonly float[] _window;

    public QuarterBandTransform(double binHz)
    {
        FftSize = FftSizeFor(binHz);
        _fft = new Fft(FftSize);
        _window = new float[FftSize];
        for (var i = 0; i < FftSize; i++) _window[i] = (float)(0.5 * (1 - Math.Cos(2 * Math.PI * i / (FftSize - 1))));
        Re = new float[FftSize];
        Im = new float[FftSize];
    }

    public int FftSize { get; }
    public double BinHz => SampleRate / (double)FftSize;

    /// <summary>Fill these with <see cref="FftSize"/> samples (±1 full scale) before <see cref="Transform"/>.</summary>
    public float[] Re { get; }
    public float[] Im { get; }

    /// <summary>20 MHz / bin, rounded up to an odd multiple of four, within hackrf_sweep's 2445 Hz-5 MHz.</summary>
    public static int FftSizeFor(double binHz)
    {
        var n = (int)(SampleRate / Math.Clamp(binHz, 2_445, 5_000_000));
        n = Math.Clamp(n, 4, 8_180);
        while ((n + 4) % 8 != 0) n++;
        return n;
    }

    /// <summary>The sweep range in whole MHz, widened to whole 20 MHz steps from the start (as hackrf_sweep plans it).</summary>
    public static (int LowMHz, int HighMHz) PlanRange(long startHz, long stopHz)
    {
        var lo = (int)Math.Floor(startHz / 1e6);
        var hi = (int)Math.Ceiling(stopHz / 1e6);
        if (hi <= lo) hi = lo + 1;
        var steps = 1 + (hi - lo - 1) / (StepHz / 1_000_000);
        return (lo, lo + steps * (StepHz / 1_000_000));
    }

    /// <summary>Every block frequency f of a sweep, in order: f and f+5 MHz for each 20 MHz step. Tune to f + <see cref="OffsetHz"/>.</summary>
    public static IReadOnlyList<long> BlockFrequencies(long startHz, long stopHz)
    {
        var (lo, hi) = PlanRange(startHz, stopHz);
        var list = new List<long>();
        for (long f = lo * 1_000_000L; f < hi * 1_000_000L; f += StepHz)
        {
            list.Add(f);
            list.Add(f + SampleRate / 4);
        }
        return list;
    }

    /// <summary>Windows and transforms <see cref="Re"/>/<see cref="Im"/> (overwriting them) into the block's two rows.</summary>
    public (SpectrumRow Low, SpectrumRow High) Transform(long blockHz, DateTime time)
    {
        for (var i = 0; i < FftSize; i++)
        {
            Re[i] *= _window[i];
            Im[i] *= _window[i];
        }
        _fft.Forward(Re, Im);
        var quarter = FftSize / 4;
        return (new SpectrumRow(time, blockHz, BinHz, Power(1 + FftSize * 5 / 8, quarter)),
                new SpectrumRow(time, blockHz + SampleRate / 2, BinHz, Power(1 + FftSize / 8, quarter)));
    }

    private float[] Power(int first, int count)
    {
        var db = new float[count];
        var scale = 1f / FftSize;
        for (var i = 0; i < count; i++)
        {
            var r = Re[first + i] * scale;
            var m = Im[first + i] * scale;
            var p = r * r + m * m;
            db[i] = p > 0 ? 10f * MathF.Log10(p) : -150f;
        }
        return db;
    }
}
