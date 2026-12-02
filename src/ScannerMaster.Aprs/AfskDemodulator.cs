namespace ScannerMaster.Aprs;

/// <summary>
/// Bell 202 AFSK (1200 Hz mark, 2200 Hz space, 1200 baud) demodulator for one tuning:
/// band-pass, per-tone quadrature correlators over one bit, optional per-tone AGC (which cancels the
/// tone "twist" from pre/de-emphasis), a slicer, a digital PLL for bit timing, NRZI decoding and HDLC.
/// </summary>
internal sealed class AfskDemodulator
{
    private const double Mark = 1200, Space = 2200, Baud = 1200;

    private readonly float _dcPole;
    private float _dcIn, _dcOut;

    private readonly float[] _bpf;
    private readonly float[] _bpfHistory;
    private int _bpfPos;

    private readonly double _markStep, _spaceStep;
    private double _markPhase, _spacePhase;
    private readonly int _window;
    private readonly float[] _mi, _mq, _si, _sq;
    private float _miSum, _mqSum, _siSum, _sqSum;
    private int _wPos;

    private readonly bool _agc;
    private readonly float _spaceGain;
    private readonly float _attack, _decay;
    private float _markPeak, _markValley, _spacePeak, _spaceValley;

    private readonly int _pllStep;
    private int _pll;
    private bool _prevData;
    private int _prevBit;
    private readonly HdlcReceiver _hdlc;

    /// <param name="sampleRate">Samples per second (8000 and up).</param>
    /// <param name="agc">Normalise each tone to its own recent peak/valley.</param>
    /// <param name="spaceGain">Without AGC: weight of the space tone against mark.</param>
    /// <param name="prefilter">Band-pass the audio first.</param>
    public AfskDemodulator(int sampleRate, bool agc, float spaceGain, bool prefilter, Action<byte[]> onFrame, double filterBits = 1.25, double windowBits = 1.0)
    {
        _hdlc = new HdlcReceiver(onFrame);
        _dcPole = (float)(1 - 2 * Math.PI * 150 / sampleRate);
        _agc = agc;
        _spaceGain = spaceGain;

        _bpf = prefilter ? BandPass(sampleRate, 800, 2600, (int)(sampleRate * filterBits / Baud) | 1) : [1f];
        _bpfHistory = new float[_bpf.Length];

        _markStep = 2 * Math.PI * Mark / sampleRate;
        _spaceStep = 2 * Math.PI * Space / sampleRate;
        _window = Math.Max(2, (int)Math.Round(sampleRate * windowBits / Baud));
        _mi = new float[_window]; _mq = new float[_window]; _si = new float[_window]; _sq = new float[_window];

        // AGC: fast attack, slow decay (about 1/3 s) so a whole packet is normalised the same way.
        _attack = 0.7f;
        _decay = (float)(1 - Math.Exp(-1.0 / (sampleRate * 0.35)));

        _pllStep = (int)Math.Round(4294967296.0 * Baud / sampleRate);
    }

    public void Process(ReadOnlySpan<float> samples)
    {
        foreach (var s in samples) Sample(s);
    }

    private void Sample(float input)
    {
        // DC blocker (sound cards and scanners often add an offset).
        var x = _dcOut = input - _dcIn + _dcPole * _dcOut;
        _dcIn = input;

        // Band-pass FIR.
        _bpfHistory[_bpfPos] = x;
        float y = 0;
        var j = _bpfPos;
        for (var k = 0; k < _bpf.Length; k++)
        {
            y += _bpf[k] * _bpfHistory[j];
            if (--j < 0) j = _bpf.Length - 1;
        }
        if (++_bpfPos == _bpf.Length) _bpfPos = 0;

        // Quadrature correlation with each tone over one bit period (running sums).
        var mi = y * (float)Math.Cos(_markPhase);
        var mq = y * (float)Math.Sin(_markPhase);
        var si = y * (float)Math.Cos(_spacePhase);
        var sq = y * (float)Math.Sin(_spacePhase);
        _markPhase += _markStep; if (_markPhase > Math.Tau) _markPhase -= Math.Tau;
        _spacePhase += _spaceStep; if (_spacePhase > Math.Tau) _spacePhase -= Math.Tau;

        _miSum += mi - _mi[_wPos]; _mi[_wPos] = mi;
        _mqSum += mq - _mq[_wPos]; _mq[_wPos] = mq;
        _siSum += si - _si[_wPos]; _si[_wPos] = si;
        _sqSum += sq - _sq[_wPos]; _sq[_wPos] = sq;
        if (++_wPos == _window) _wPos = 0;

        var m = MathF.Sqrt(_miSum * _miSum + _mqSum * _mqSum);
        var s = MathF.Sqrt(_siSum * _siSum + _sqSum * _sqSum);

        float d;
        if (_agc)
            d = Normalise(m, ref _markPeak, ref _markValley) - Normalise(s, ref _spacePeak, ref _spaceValley);
        else
            d = m - s * _spaceGain;

        Clock(d > 0);
    }

    private float Normalise(float v, ref float peak, ref float valley)
    {
        peak = v >= peak ? v * _attack + peak * (1 - _attack) : v * _decay + peak * (1 - _decay);
        valley = v <= valley ? v * _attack + valley * (1 - _attack) : v * _decay + valley * (1 - _decay);
        return peak > valley ? (v - 0.5f * (peak + valley)) / (peak - valley) : 0;
    }

    private void Clock(bool data)
    {
        var prev = _pll;
        _pll = unchecked(_pll + _pllStep);
        if (prev > 0 && _pll < 0)
        {
            // Middle of a bit: NRZI (no change = 1, change = 0).
            var level = data ? 1 : 0;
            _hdlc.Bit(level == _prevBit ? 1 : 0);
            _prevBit = level;
        }
        if (data != _prevData)
        {
            // Pull the clock towards the transition (which should fall at phase 0).
            _pll = (int)(_pll * 0.7);
            _prevData = data;
        }
    }

    /// <summary>Windowed-sinc band-pass FIR (Hamming), unity gain at the centre.</summary>
    private static float[] BandPass(int rate, double lo, double hi, int taps)
    {
        var h = new double[taps];
        var c = (taps - 1) / 2.0;
        for (var n = 0; n < taps; n++)
        {
            var t = n - c;
            double Sinc(double f) => t == 0 ? 2 * f / rate : Math.Sin(2 * Math.PI * f * t / rate) / (Math.PI * t);
            var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * n / (taps - 1));
            h[n] = (Sinc(hi) - Sinc(lo)) * w;
        }
        // Normalise the gain at 1700 Hz.
        double re = 0, im = 0;
        for (var n = 0; n < taps; n++) { re += h[n] * Math.Cos(2 * Math.PI * 1700 * n / rate); im += h[n] * Math.Sin(2 * Math.PI * 1700 * n / rate); }
        var g = Math.Sqrt(re * re + im * im);
        return h.Select(v => (float)(v / g)).ToArray();
    }
}
