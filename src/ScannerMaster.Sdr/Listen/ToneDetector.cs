using Uniden.Protocol;

namespace ScannerMaster.Sdr.Listen;

/// <summary>
/// Finds the CTCSS tone or DCS code under an FM transmission, from the demodulated frequency (in Hz of deviation).
/// The sub-audible band is filtered off and decimated to about 2 kHz. CTCSS: every quarter second the last second
/// is checked against the 50 standard tones (Goertzel); one has to stand well above the rest twice running. DCS: the
/// 134.4 bit/s stream is sliced and clocked, and each 23-bit window is checked as a Golay codeword holding one of
/// the 104 standard codes, either way up (some radios send it inverted). A code seen in two of the last three words
/// counts. Some codes' words are also another standard code's word started elsewhere (023 and 047, for example):
/// both are heard, <see cref="Tone"/> is the lower, and <see cref="Matches"/> accepts either.
/// </summary>
public sealed class ToneDetector
{
    private const double DcsBaud = 134.4;
    private const double TargetRate = 2_000;

    private readonly int _decimate;
    private readonly double _rate;
    private readonly Biquad _lp1, _lp2;
    private readonly float[] _ring;
    private int _ringPos, _ringFill;
    private int _phase;
    private double _sum;
    private int _sinceCheck;
    private SubAudio? _candidate;
    private int _candidateCount;

    // DCS bit recovery.
    private double _dc;
    private double _clock;
    private float _last;
    private uint _bits;
    private int _bitCount;
    private long _bitNumber;
    private readonly List<(int Code, long Bit)> _dcsSeen = [];
    private readonly SortedSet<int> _dcsHeard = [];

    public ToneDetector(double inputRate)
    {
        _decimate = Math.Max(1, (int)Math.Round(inputRate / TargetRate));
        _rate = inputRate / _decimate;
        _lp1 = Biquad.Lowpass(260, inputRate);
        _lp2 = Biquad.Lowpass(260, inputRate);
        _ring = new float[(int)_rate];   // one second
    }

    /// <summary>The tone or code heard, or null; cleared by <see cref="Reset"/> and after a second with none.</summary>
    public SubAudio? Tone { get; private set; }

    /// <summary>Forgets everything (the squelch closed, or the channel changed).</summary>
    public void Reset()
    {
        Tone = null;
        _candidate = null;
        _candidateCount = 0;
        _ringFill = _ringPos = 0;
        _bitCount = 0;
        _dcsSeen.Clear();
        _dcsHeard.Clear();
    }

    /// <summary>Whether <paramref name="wanted"/> is what is heard (for DCS, either of two codes that share a word).</summary>
    public bool Matches(SubAudio wanted) =>
        wanted.Kind == SubAudioKind.Dcs ? _dcsHeard.Contains(wanted.Value) : Tone == wanted;

    /// <summary>Adds demodulated samples, in Hz of deviation, at the rate given to the constructor.</summary>
    public void Add(ReadOnlySpan<float> hz)
    {
        foreach (var x in hz)
        {
            var y = _lp2.Next(_lp1.Next(x));
            _sum += y;
            if (++_phase < _decimate) continue;
            var v = (float)(_sum / _decimate);
            _phase = 0;
            _sum = 0;
            _ring[_ringPos] = v;
            _ringPos = (_ringPos + 1) % _ring.Length;
            if (_ringFill < _ring.Length) _ringFill++;
            DcsSample(v);
            if (++_sinceCheck >= _ring.Length / 4)
            {
                _sinceCheck = 0;
                CheckCtcss();
            }
        }
    }

    private void CheckCtcss()
    {
        if (_ringFill < _ring.Length * 3 / 4) return;
        var n = _ringFill;
        var x = new double[n];
        var start = (_ringPos - n + _ring.Length) % _ring.Length;
        double mean = 0;
        for (var k = 0; k < n; k++) mean += x[k] = _ring[(start + k) % _ring.Length];
        mean /= n;
        double windowSum = 0;
        for (var k = 0; k < n; k++)
        {
            var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / (n - 1));
            x[k] = (x[k] - mean) * w;
            windowSum += w;
        }
        var tones = SubAudio.CtcssTones;
        var powers = new double[tones.Count];
        for (var t = 0; t < tones.Count; t++) powers[t] = Goertzel(x, tones[t], _rate);
        var best = Array.IndexOf(powers, powers.Max());
        var median = powers.Order().ElementAt(powers.Length / 2);
        var amplitude = 2 * Math.Sqrt(powers[best]) / windowSum;
        // A tone holds most of the sub-audible band's power; a DCS bit stream spreads it over many lines.
        double total = 0, weights = 0;
        for (var k = 0; k < n; k++)
        {
            var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * k / (n - 1));
            total += x[k] * x[k];
            weights += w * w;
        }
        var purity = amplitude * amplitude / 2 / (total / weights + 1e-12);
        SubAudio? found = powers[best] > 20 * median && amplitude > 100 && purity > 0.6 && _dcsHeard.Count == 0
            ? SubAudio.Ctcss(tones[best])
            : null;
        if (found is null)
        {
            // A DCS code heard lately stays; otherwise the tone has gone.
            if (Tone is { Kind: SubAudioKind.Ctcss }) Tone = null;
            _candidate = null;
            _candidateCount = 0;
            return;
        }
        if (found == _candidate) _candidateCount++;
        else
        {
            _candidate = found;
            _candidateCount = 1;
        }
        if (_candidateCount >= 2) Tone = found;
    }

    private static double Goertzel(double[] x, double hz, double rate)
    {
        var coeff = 2 * Math.Cos(2 * Math.PI * hz / rate);
        double s1 = 0, s2 = 0;
        foreach (var v in x)
        {
            var s = v + coeff * s1 - s2;
            s2 = s1;
            s1 = s;
        }
        return s1 * s1 + s2 * s2 - coeff * s1 * s2;
    }

    private void DcsSample(float v)
    {
        // Take off the carrier's offset (a slow average), then slice; the clock is pulled to each zero crossing.
        _dc += (v - _dc) * (1 - Math.Exp(-1 / (_rate * 0.5)));
        var s = (float)(v - _dc);
        var step = DcsBaud / _rate;
        if (Math.Sign(s) != Math.Sign(_last) && _last != 0)
            _clock += (0.5 - _clock) * 0.3;   // a transition belongs halfway between two bit centres
        _last = s;
        _clock += step;
        if (_clock < 1) return;
        _clock -= 1;
        _bits = ((_bits << 1) | (s > 0 ? 1u : 0u)) & 0x7FFFFF;
        _bitNumber++;
        if (_bitCount < 23) _bitCount++;
        if (_bitCount >= 23 && Dcs.Decode(_bits) is { } code) _dcsSeen.Add((code, _bitNumber));
        // Keep the last three words' worth; a code seen at least twice in them is heard.
        _dcsSeen.RemoveAll(d => _bitNumber - d.Bit > 3 * 23);
        _dcsHeard.Clear();
        foreach (var g in _dcsSeen.GroupBy(d => d.Code))
            if (g.Count() >= 2) _dcsHeard.Add(g.Key);
        if (_dcsHeard.Count > 0) Tone = SubAudio.Dcs(_dcsHeard.Min);
        else if (Tone is { Kind: SubAudioKind.Dcs }) Tone = null;
    }
}

/// <summary>
/// DCS codewords: a 23-bit Golay (23,12) word holding the code's 9 bits (its three octal digits), the fixed bits 100,
/// and 11 parity bits, sent first bit first and repeated for as long as the transmitter is keyed.
/// </summary>
public static class Dcs
{
    /// <summary>The Golay generator polynomial x^11+x^10+x^6+x^5+x^4+x^2+1; its mirror image 0xAE3 is accepted too.</summary>
    public const int Generator = 0xC75;
    private const int Mirror = 0xAE3;

    /// <summary>The 12 data bits for a code: its octal digits as 9 bits, with bit 11 set.</summary>
    public static int Data(int code) => 0x800 | Octal(code);

    private static int Octal(int code) => (code / 100 % 10) << 6 | (code / 10 % 10) << 3 | code % 10;

    private static readonly Dictionary<int, int> CodeOfData = SubAudio.DcsCodes.ToDictionary(Data, c => c);

    public static int Parity(int data12, int generator = Generator)
    {
        var r = data12 << 11;
        for (var bit = 22; bit >= 11; bit--)
            if ((r & (1 << bit)) != 0) r ^= generator << (bit - 11);
        return r & 0x7FF;
    }

    /// <summary>The 23-bit word for <paramref name="code"/>: bit 0 is sent first.</summary>
    public static int Word(int code) => Data(code) | Parity(Data(code)) << 12;

    /// <summary>
    /// The standard code held in the last 23 bits received (the newest in bit 0), whichever way up and in whichever
    /// bit order the radio sends it, or null.
    /// </summary>
    public static int? Decode(uint last23)
    {
        var a = (int)(last23 & 0x7FFFFF);
        var reversed = Reverse23(a);
        foreach (var w in (ReadOnlySpan<int>)[reversed, a, ~reversed & 0x7FFFFF, ~a & 0x7FFFFF])
        {
            var data = w & 0xFFF;
            if (!CodeOfData.TryGetValue(data, out var code)) continue;
            var parity = (w >> 12) & 0x7FF;
            if (parity == Parity(data) || parity == Parity(data, Mirror)) return code;
        }
        return null;
    }

    private static int Reverse23(int w)
    {
        var r = 0;
        for (var k = 0; k < 23; k++)
            if ((w & (1 << k)) != 0) r |= 1 << (22 - k);
        return r;
    }
}
