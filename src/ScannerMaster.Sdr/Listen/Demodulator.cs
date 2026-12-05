using ScannerMaster.Sdr.Classify;
using Uniden.Protocol;

namespace ScannerMaster.Sdr.Listen;

/// <summary>How a signal is turned into sound.</summary>
public enum ListenMode
{
    /// <summary>Narrowband FM (two-way radio, 12.5 and 25 kHz channels); CTCSS and DCS are filtered out.</summary>
    Fm,

    /// <summary>AM (aircraft, CB).</summary>
    Am,

    /// <summary>Broadcast FM, mono.</summary>
    WideFm,

    /// <summary>Upper sideband (amateur HF above 10 MHz, VHF/UHF SSB, utility stations).</summary>
    Usb,

    /// <summary>Lower sideband (amateur HF below 10 MHz).</summary>
    Lsb,

    /// <summary>Morse: a narrow filter on the frequency, heard as a tone.</summary>
    Cw,
}

/// <summary>Choices for <see cref="Demodulator"/> beyond the mode.</summary>
/// <param name="FilterHz">The channel filter's full width in Hz; null for the mode's own (16 kHz FM, 10 kHz AM, 200 kHz broadcast FM, 2.7 kHz SSB, 500 Hz CW).</param>
/// <param name="DeemphasisUs">Broadcast FM de-emphasis: 75 µs in the Americas and Korea, 50 µs elsewhere.</param>
/// <param name="ToneSquelch">FM only: stay muted unless this CTCSS tone or DCS code is heard.</param>
/// <param name="CwPitchHz">The pitch a Morse signal on the frequency is heard at.</param>
public sealed record ListenOptions(double? FilterHz = null, double DeemphasisUs = 75, SubAudio? ToneSquelch = null, double CwPitchHz = 700)
{
    public static ListenOptions Default { get; } = new();

    /// <summary>The filter width a mode uses unless told otherwise.</summary>
    public static double DefaultFilterHz(ListenMode mode) => mode switch
    {
        ListenMode.WideFm => 200_000,
        ListenMode.Am => 10_000,
        ListenMode.Usb or ListenMode.Lsb => 2_700,
        ListenMode.Cw => 500,
        _ => 16_000,
    };
}

/// <summary>
/// Turns a stream of IQ blocks around one signal into 16 kHz mono audio: moves the signal to 0 Hz, filters and
/// decimates to an IF of about 50 kHz (250 kHz for broadcast FM), demodulates, filters the audio and resamples.
/// A squelch mutes the audio while the signal is not on the air. It compares the power in the channel with the
/// noise floor, taken as the median of a spectrum of the whole block (so other signals and the radio's DC spike
/// don't count), scaled to the channel's width: <see cref="SnrDb"/>, which the squelch compares with.
/// </summary>
public sealed class Demodulator
{
    public const int AudioRate = 16_000;

    private readonly ListenMode _mode;
    private readonly ListenOptions _options;
    private readonly double _inputRate;
    private readonly double _ifRate;
    private readonly DecimatingFir? _narrow;
    private readonly double _sidebandHz;
    private double _ifRotCos = 1, _ifRotSin;
    private readonly double _ifStepCos, _ifStepSin;
    private double _bfoCos = 1, _bfoSin;
    private readonly double _bfoStepCos, _bfoStepSin;
    private double _agc = 1e-3;
    private readonly ToneDetector? _tones;
    private readonly double _audioInRate;
    private readonly DecimatingFir _channel;
    private readonly DecimatingFir _audio;
    private readonly Biquad _highpass;
    private readonly Biquad? _highpass2;
    private double _shiftStepCos, _shiftStepSin;
    private double _shiftHz;
    private double _rotCos = 1, _rotSin;
    private float _lastI = 1, _lastQ;
    private readonly double _deemphasisAlpha;
    private double _deemphasis;
    private double _carrier;
    private double _channelShare;
    private readonly Fft _fft = new(NoiseFftSize);
    private readonly float[] _window = Hann(NoiseFftSize);
    private double _noiseDb = double.NaN;
    private double _resamplePos;
    private float _resampleLast;
    private double _levelSmoothed = double.NaN;
    private double _closedSeconds;

    /// <param name="mode">How to demodulate.</param>
    /// <param name="inputRate">The IQ sample rate.</param>
    /// <param name="shiftHz">Where the signal is relative to the radio's centre frequency.</param>
    /// <param name="options">Filter width, de-emphasis, tone squelch and CW pitch; null for the defaults.</param>
    public Demodulator(ListenMode mode, double inputRate, double shiftHz, ListenOptions? options = null)
    {
        _mode = mode;
        _options = options ?? ListenOptions.Default;
        _inputRate = inputRate;
        var wide = mode == ListenMode.WideFm;
        var width = Math.Clamp(_options.FilterHz ?? ListenOptions.DefaultFilterHz(mode), 100, wide ? 240_000 : 40_000);
        var d1 = Math.Max(1, (int)Math.Round(inputRate / (wide ? 250_000 : width > 30_000 ? 100_000 : 50_000)));
        _ifRate = inputRate / d1;
        // The first filter (before decimating): ±8 kHz covers 25 kHz FM channels (5 kHz deviation), AM and SSB;
        // ±100 kHz broadcast FM. Anything narrower is filtered again at the IF, where it costs far less.
        var cutoff = Math.Max(width / 2, wide ? 100_000.0 : mode == ListenMode.Am ? 5_000.0 : 8_000.0);
        var stop = Math.Min(_ifRate / 2, cutoff * 2.2);
        _channel = new DecimatingFir(DecimatingFir.Lowpass(cutoff / inputRate, Taps(inputRate, stop - cutoff)), d1);
        var half = width / 2;
        // SSB: the passband runs from 300 Hz to the width above (USB) or below (LSB) the carrier; shift its middle to 0 Hz.
        _sidebandHz = mode switch
        {
            ListenMode.Usb => (300 + width) / 2,
            ListenMode.Lsb => -(300 + width) / 2,
            _ => 0,
        };
        if (mode is ListenMode.Usb or ListenMode.Lsb) half = (width - 300) / 2;
        if (half < cutoff * 0.9 || _sidebandHz != 0)
            _narrow = new DecimatingFir(DecimatingFir.Lowpass(half / _ifRate, Taps(_ifRate, Math.Max(150, half * 0.25))), 1);
        _channelShare = 2 * Math.Min(half, cutoff) / inputRate;
        (_ifStepSin, _ifStepCos) = Math.SinCos(-2 * Math.PI * _sidebandHz / _ifRate);
        var bfo = mode == ListenMode.Cw ? _options.CwPitchHz : _sidebandHz;
        (_bfoStepSin, _bfoStepCos) = Math.SinCos(2 * Math.PI * bfo / _ifRate);
        if (mode == ListenMode.Fm) _tones = new ToneDetector(_ifRate);
        ToneSquelch = _options.ToneSquelch;
        var d2 = Math.Max(1, (int)Math.Round(_ifRate / 50_000));
        _audioInRate = _ifRate / d2;
        var audioCut = wide ? 7_000.0 : mode == ListenMode.Cw ? 1_500.0 : 3_400.0;
        _audio = new DecimatingFir(DecimatingFir.Lowpass(audioCut / _ifRate, Taps(_ifRate, Math.Min(2_000, _audioInRate / 2 - audioCut))), d2);
        // FM: fourth order at 300 Hz takes out CTCSS tones and DCS; otherwise just the DC and rumble.
        _highpass = Biquad.Highpass(mode == ListenMode.Fm ? 300 : mode is ListenMode.Usb or ListenMode.Lsb ? 200 : 80, _audioInRate);
        if (mode == ListenMode.Fm) _highpass2 = Biquad.Highpass(300, _audioInRate);
        ShiftHz = shiftHz;
        _deemphasisAlpha = 1 - Math.Exp(-1 / (_ifRate * Math.Clamp(_options.DeemphasisUs, 1, 1000) * 1e-6));
    }

    public ListenMode Mode => _mode;

    public ListenOptions Options => _options;

    /// <summary>Where the signal is relative to the radio's centre frequency; change it to fine-tune while listening.</summary>
    public double ShiftHz
    {
        get => _shiftHz;
        set
        {
            _shiftHz = value;
            (_shiftStepSin, _shiftStepCos) = Math.SinCos(-2 * Math.PI * value / _inputRate);
        }
    }

    /// <summary>FM: stay muted unless this CTCSS tone or DCS code is heard; null to hear everything.</summary>
    public SubAudio? ToneSquelch { get; set; }

    /// <summary>FM: the CTCSS tone or DCS code under the transmission, once heard (about half a second in).</summary>
    public SubAudio? DetectedTone => _tones?.Tone;

    /// <summary>The carrier squelch is open, whatever the tone squelch says.</summary>
    public bool CarrierOpen { get; private set; }

    /// <summary>The squelch: the estimated signal-to-noise ratio needed to hear anything, in dB; 0 leaves it open.</summary>
    public double SquelchDb { get; set; } = 8;

    /// <summary>The latest estimate of the signal over the noise, in dB (about 0 with nothing there).</summary>
    public double SnrDb { get; private set; }

    /// <summary>The signal's level in the channel, in dB below full scale.</summary>
    public double LevelDb { get; private set; } = -120;

    /// <summary>The squelch is open: there is something to hear.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Demodulates one block and returns its audio (silence while the squelch is closed).</summary>
    public float[] Process(IqCapture block)
    {
        var n = block.Length;
        var mi = new float[n];
        var mq = new float[n];
        double rc = _rotCos, rs = _rotSin;
        for (var k = 0; k < n; k++)
        {
            float i = block.I[k], q = block.Q[k];
            mi[k] = (float)(i * rc - q * rs);
            mq[k] = (float)(i * rs + q * rc);
            var c = rc * _shiftStepCos - rs * _shiftStepSin;
            rs = rc * _shiftStepSin + rs * _shiftStepCos;
            rc = c;
        }
        var norm = 1 / Math.Sqrt(rc * rc + rs * rs);
        (_rotCos, _rotSin) = (rc * norm, rs * norm);

        var (zi, zq) = _channel.Process(mi, mq);
        if (_narrow is not null)
        {
            if (_sidebandHz != 0) Rotate(zi, zq, ref _ifRotCos, ref _ifRotSin, _ifStepCos, _ifStepSin);
            (zi, zq) = _narrow.Process(zi, zq);
        }
        var seconds = zi.Length / _ifRate;
        if (zi.Length == 0) return [];

        double power = 0;
        for (var k = 0; k < zi.Length; k++) power += zi[k] * zi[k] + zq[k] * zq[k];
        var level = 10 * Math.Log10(power / zi.Length + 1e-20);
        LevelDb = level;

        var demod = new float[zi.Length];
        if (_mode is ListenMode.Usb or ListenMode.Lsb or ListenMode.Cw)
        {
            // Product detector: move the passband back up to audio (CW: the signal to its pitch) and take the real part,
            // with an AGC that follows peaks at once and lets go over a second or so.
            double bc = _bfoCos, bs = _bfoSin;
            var release = Math.Exp(-1 / (_ifRate * 1.0));
            for (var k = 0; k < zi.Length; k++)
            {
                var v = zi[k] * bc - zq[k] * bs;
                var c = bc * _bfoStepCos - bs * _bfoStepSin;
                bs = bc * _bfoStepSin + bs * _bfoStepCos;
                bc = c;
                var mag = Math.Sqrt(zi[k] * zi[k] + zq[k] * zq[k]);
                _agc = mag > _agc ? mag : Math.Max(1e-6, _agc * release);
                demod[k] = (float)(0.5 * v / _agc);
            }
            var bn = 1 / Math.Sqrt(bc * bc + bs * bs);
            (_bfoCos, _bfoSin) = (bc * bn, bs * bn);
        }
        else if (_mode == ListenMode.Am)
        {
            for (var k = 0; k < zi.Length; k++)
            {
                var env = Math.Sqrt(zi[k] * zi[k] + zq[k] * zq[k]);
                // A slow average of the envelope is the carrier: dividing by it is the AGC, subtracting it the DC.
                _carrier += (env - _carrier) * (1 - Math.Exp(-1 / (_ifRate * 0.25)));
                demod[k] = (float)(_carrier > 1e-9 ? 0.8 * (env / _carrier - 1) : 0);
            }
        }
        else
        {
            var scale = _ifRate / (2 * Math.PI) / (_mode == ListenMode.WideFm ? 75_000 : 4_000);
            for (var k = 0; k < zi.Length; k++)
            {
                // The phase step from one sample to the next is the frequency.
                var re = zi[k] * _lastI + zq[k] * _lastQ;
                var im = zq[k] * _lastI - zi[k] * _lastQ;
                (_lastI, _lastQ) = (zi[k], zq[k]);
                var f = (float)(Math.Atan2(im, re) * scale);
                if (_mode == ListenMode.WideFm)
                {
                    _deemphasis += (f - _deemphasis) * _deemphasisAlpha;
                    demod[k] = (float)_deemphasis;
                }
                else demod[k] = f;
            }
        }

        UpdateSquelch(block, power / zi.Length, seconds);
        if (_tones is not null)
        {
            if (CarrierOpen)
            {
                // The detector wants Hz of deviation; demod holds it in units of 4 kHz.
                var hz = new float[demod.Length];
                for (var k = 0; k < demod.Length; k++) hz[k] = demod[k] * 4_000;
                _tones.Add(hz);
            }
            else _tones.Reset();
        }
        IsOpen = CarrierOpen && (ToneSquelch is not { } wanted || _tones?.Matches(wanted) == true);

        var audio = _audio.Process(demod);
        for (var k = 0; k < audio.Length; k++)
        {
            var v = _highpass.Next(audio[k]);
            audio[k] = _highpass2?.Next(v) ?? v;
        }
        var output = Resample(audio);
        if (!IsOpen) Array.Clear(output);
        return output;
    }

    private void UpdateSquelch(IqCapture block, double channelPower, double seconds)
    {
        var keep = Math.Exp(-seconds / 0.12);
        if (NoiseDensity(block) is { } density)
        {
            var noiseDb = 10 * Math.Log10(density * _channelShare + 1e-20);
            var slow = Math.Exp(-seconds / 0.5);
            _noiseDb = double.IsNaN(_noiseDb) ? noiseDb : slow * _noiseDb + (1 - slow) * noiseDb;
        }
        var levelDb = 10 * Math.Log10(channelPower + 1e-20);
        _levelSmoothed = double.IsNaN(_levelSmoothed) ? levelDb : keep * _levelSmoothed + (1 - keep) * levelDb;
        // Signal plus noise over noise: about 0 dB with nothing there.
        SnrDb = double.IsNaN(_noiseDb) ? 0 : Math.Clamp(_levelSmoothed - _noiseDb, 0, 80);
        if (SquelchDb <= 0)
        {
            CarrierOpen = true;
            return;
        }
        // Open at once; close after 0.25 s below the threshold less 2 dB, so a fade or a syllable doesn't chop it.
        if (SnrDb >= SquelchDb)
        {
            CarrierOpen = true;
            _closedSeconds = 0;
        }
        else if (!CarrierOpen || SnrDb < SquelchDb - 2)
        {
            _closedSeconds += seconds;
            if (!CarrierOpen || _closedSeconds >= 0.25) CarrierOpen = false;
        }
    }

    internal const int NoiseFftSize = 4096;

    /// <summary>
    /// The noise power per sample at the input (the mean power a white noise of this density would have), from
    /// the median bin of a windowed spectrum of the block's first <see cref="NoiseFftSize"/> samples; null for a short block.
    /// </summary>
    private double? NoiseDensity(IqCapture block)
    {
        if (block.Length < NoiseFftSize) return null;
        var re = new float[NoiseFftSize];
        var im = new float[NoiseFftSize];
        double windowPower = 0;
        for (var k = 0; k < NoiseFftSize; k++)
        {
            re[k] = block.I[k] * _window[k];
            im[k] = block.Q[k] * _window[k];
            windowPower += _window[k] * _window[k];
        }
        _fft.Forward(re, im);
        var p = new double[NoiseFftSize];
        for (var k = 0; k < NoiseFftSize; k++) p[k] = re[k] * re[k] + im[k] * im[k];
        Array.Sort(p);
        // A noise bin's power is exponentially distributed: its median is ln 2 times its mean.
        return p[NoiseFftSize / 2] / Math.Log(2) / windowPower;
    }

    private static float[] Hann(int n)
    {
        var w = new float[n];
        for (var k = 0; k < n; k++) w[k] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * k / n));
        return w;
    }

    private static void Rotate(float[] i, float[] q, ref double rc, ref double rs, double stepCos, double stepSin)
    {
        double c0 = rc, s0 = rs;
        for (var k = 0; k < i.Length; k++)
        {
            var a = i[k];
            var b = q[k];
            i[k] = (float)(a * c0 - b * s0);
            q[k] = (float)(a * s0 + b * c0);
            var c = c0 * stepCos - s0 * stepSin;
            s0 = c0 * stepSin + s0 * stepCos;
            c0 = c;
        }
        var norm = 1 / Math.Sqrt(c0 * c0 + s0 * s0);
        (rc, rs) = (c0 * norm, s0 * norm);
    }

    private float[] Resample(float[] x)
    {
        // Linear interpolation from the audio's own rate to 16 kHz (the audio is already filtered to 3.4 or 7 kHz).
        var step = _audioInRate / AudioRate;
        var output = new List<float>((int)(x.Length / step) + 2);
        var pos = _resamplePos;
        while (pos < x.Length)
        {
            var j = (int)Math.Floor(pos);
            var frac = (float)(pos - j);
            var a = j == 0 ? _resampleLast : x[j - 1];
            var b = x[j];
            output.Add(a + (b - a) * frac);
            pos += step;
        }
        _resamplePos = pos - x.Length;
        if (x.Length > 0) _resampleLast = x[^1];
        return [.. output];
    }

    private static int Taps(double rate, double transitionHz) => Math.Clamp((int)(3.3 * rate / Math.Max(500, transitionHz)) | 1, 15, 1501);
}

/// <summary>A lowpass FIR filter that keeps only every <c>factor</c>th output, across blocks.</summary>
internal sealed class DecimatingFir
{
    private readonly float[] _taps;
    private readonly int _factor;
    private float[] _carryI = [];
    private float[] _carryQ = [];

    public DecimatingFir(float[] taps, int factor)
    {
        _taps = taps;
        _factor = factor;
    }

    public (float[] I, float[] Q) Process(float[] i, float[] q)
    {
        var bi = Join(_carryI, i);
        var bq = Join(_carryQ, q);
        var count = bi.Length < _taps.Length ? 0 : (bi.Length - _taps.Length) / _factor + 1;
        var oi = new float[count];
        var oq = new float[count];
        for (var j = 0; j < count; j++)
        {
            var o = j * _factor;
            oi[j] = Dot(bi, o);
            oq[j] = Dot(bq, o);
        }
        var next = count * _factor;
        _carryI = bi[next..];
        _carryQ = bq[next..];
        return (oi, oq);
    }

    public float[] Process(float[] x)
    {
        var b = Join(_carryI, x);
        var count = b.Length < _taps.Length ? 0 : (b.Length - _taps.Length) / _factor + 1;
        var o = new float[count];
        for (var j = 0; j < count; j++) o[j] = Dot(b, j * _factor);
        _carryI = b[(count * _factor)..];
        return o;
    }

    private float Dot(float[] x, int offset)
    {
        var a = new ReadOnlySpan<float>(x, offset, _taps.Length);
        var b = _taps.AsSpan();
        var width = System.Numerics.Vector<float>.Count;
        var sum = System.Numerics.Vector<float>.Zero;
        var k = 0;
        for (; k <= a.Length - width; k += width)
            sum += new System.Numerics.Vector<float>(a[k..]) * new System.Numerics.Vector<float>(b[k..]);
        var total = System.Numerics.Vector.Sum(sum);
        for (; k < a.Length; k++) total += a[k] * b[k];
        return total;
    }

    private static float[] Join(float[] a, float[] b)
    {
        if (a.Length == 0) return b;
        var r = new float[a.Length + b.Length];
        a.CopyTo(r, 0);
        b.CopyTo(r, a.Length);
        return r;
    }

    /// <summary>A Hamming-windowed sinc lowpass with unity gain at 0 Hz; <paramref name="cutoff"/> is a fraction of the sample rate.</summary>
    public static float[] Lowpass(double cutoff, int length)
    {
        var h = new float[length];
        var mid = (length - 1) / 2.0;
        double sum = 0;
        for (var k = 0; k < length; k++)
        {
            var x = k - mid;
            var sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            var w = length == 1 ? 1 : 0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (length - 1));
            h[k] = (float)(sinc * w);
            sum += h[k];
        }
        for (var k = 0; k < length; k++) h[k] = (float)(h[k] / sum);
        return h;
    }
}

/// <summary>A second-order IIR section (RBJ cookbook).</summary>
internal sealed class Biquad(double b0, double b1, double b2, double a1, double a2)
{
    private double _x1, _x2, _y1, _y2;

    public static Biquad Lowpass(double hz, double rate)
    {
        var w = 2 * Math.PI * hz / rate;
        var alpha = Math.Sin(w) / (2 * Math.Sqrt(0.5));
        var cos = Math.Cos(w);
        var a0 = 1 + alpha;
        return new Biquad((1 - cos) / 2 / a0, (1 - cos) / a0, (1 - cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0);
    }

    public static Biquad Highpass(double hz, double rate)
    {
        var w = 2 * Math.PI * hz / rate;
        var alpha = Math.Sin(w) / (2 * Math.Sqrt(0.5));
        var cos = Math.Cos(w);
        var a0 = 1 + alpha;
        return new Biquad((1 + cos) / 2 / a0, -(1 + cos) / a0, (1 + cos) / 2 / a0, -2 * cos / a0, (1 - alpha) / a0);
    }

    public float Next(float x)
    {
        var y = b0 * x + b1 * _x1 + b2 * _x2 - a1 * _y1 - a2 * _y2;
        (_x2, _x1) = (_x1, x);
        (_y2, _y1) = (_y1, y);
        return (float)y;
    }
}
