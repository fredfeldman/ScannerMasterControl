namespace ScannerMaster.Sdr.Classify;

/// <summary>The kinds of made-up signal <see cref="SyntheticIq"/> can produce.</summary>
public enum SyntheticKind { Noise, Carrier, FmVoice, Am, P25, Dmr, Nxdn48, Fsk2, WideFm }

/// <summary>A made-up signal.</summary>
/// <param name="OffsetHz">Where it is relative to the frequency asked for (an SDR's tuning error).</param>
/// <param name="SnrDb">Signal over noise in a 12.5 kHz channel.</param>
/// <param name="CtcssHz">FM voice: the CTCSS tone, or 0.</param>
/// <param name="Speech">FM voice and AM: someone talking (false: just the carrier and tone).</param>
/// <param name="Nac">P25: the NAC.</param>
/// <param name="Duid">P25: the data unit ID (7 = control channel, 5/10 = voice).</param>
/// <param name="ColorCode">DMR: the colour code (the repeater sends idle bursts).</param>
/// <param name="SymbolRate">FSK: symbols per second.</param>
/// <param name="DeviationHz">FSK: the deviation.</param>
/// <param name="OnFraction">How much of the time it is on the air, in 100 ms bursts (1 = all the time).</param>
public sealed record SyntheticSignal(SyntheticKind Kind, double OffsetHz = 0, double SnrDb = 30, double CtcssHz = 0, bool Speech = true,
    int Nac = 0x293, int Duid = 7, int ColorCode = 1, double SymbolRate = 3600, double DeviationHz = 3000, double OnFraction = 1);

/// <summary>
/// Makes IQ captures of made-up signals with noise, for the tests and the simulated SDR. The digital ones
/// carry real sync patterns (P25 frame sync and NID, DMR base station data sync and slot type, NXDN frame
/// sync word) between random symbols.
/// </summary>
public static class SyntheticIq
{
    public static IqCapture Make(SyntheticSignal s, long targetHz, double sampleRate = 1_000_000, double seconds = 1.5, long? centerHz = null, int seed = 1)
    {
        var random = new Random(seed);
        var center = centerHz ?? targetHz - 250_000;
        var n = (int)(sampleRate * seconds);
        var i = new float[n];
        var q = new float[n];
        AddSignal(i, q, s, targetHz - center + s.OffsetHz, 1.0, sampleRate, random);
        var noise = s.Kind == SyntheticKind.Noise ? 0.01 : Math.Sqrt(Math.Pow(10, -s.SnrDb / 10) * sampleRate / 12_500 / 2);
        AddNoise(i, q, noise, random);
        return new IqCapture(i, q, sampleRate, center);
    }

    /// <summary>
    /// Several made-up signals at once (each at its frequency plus its <see cref="SyntheticSignal.OffsetHz"/>, at its
    /// <see cref="SyntheticSignal.SnrDb"/>) over one noise floor, as an SDR hears a stretch of a band.
    /// </summary>
    public static IqCapture MakeMany(IEnumerable<(long Hz, SyntheticSignal Signal)> signals, long centerHz, double sampleRate, double seconds, int seed = 1)
    {
        const double Sigma = 0.02;
        var random = new Random(seed);
        var n = (int)(sampleRate * seconds);
        var i = new float[n];
        var q = new float[n];
        foreach (var (hz, s) in signals)
        {
            if (s.Kind == SyntheticKind.Noise) continue;
            var amplitude = Math.Sqrt(Math.Pow(10, s.SnrDb / 10) * 2 * Sigma * Sigma * 12_500 / sampleRate);
            AddSignal(i, q, s, hz - centerHz + s.OffsetHz, amplitude, sampleRate, random);
        }
        AddNoise(i, q, Sigma, random);
        return new IqCapture(i, q, sampleRate, centerHz);
    }

    private static void AddSignal(float[] i, float[] q, SyntheticSignal s, double signalHz, double scale, double sampleRate, Random random)
    {
        var n = i.Length;
        var freq = Frequency(s, sampleRate, n, random);
        var phase = 0.0;
        var speech = Speech(sampleRate, n, random);
        for (var k = 0; k < n; k++)
        {
            var on = s.OnFraction >= 1 || Math.Floor(k / (sampleRate * 0.1)) * 0.618 % 1.0 < s.OnFraction;
            var amplitude = s.Kind switch
            {
                SyntheticKind.Noise => 0,
                SyntheticKind.Am => 1 + (s.Speech ? 0.7 * speech[k] : 0),
                _ => 1.0,
            };
            if (!on) amplitude = 0;
            phase += 2 * Math.PI * (signalHz + freq[k]) / sampleRate;
            if (phase > Math.PI) phase -= 2 * Math.PI * Math.Floor((phase + Math.PI) / (2 * Math.PI));
            if (phase < -Math.PI) phase += 2 * Math.PI * Math.Floor((Math.PI - phase) / (2 * Math.PI));
            var (sin, cos) = Math.SinCos(phase);
            i[k] += (float)(scale * amplitude * cos);
            q[k] += (float)(scale * amplitude * sin);
        }
    }

    private static void AddNoise(float[] i, float[] q, double sigma, Random random)
    {
        for (var k = 0; k < i.Length; k++)
        {
            i[k] += (float)(sigma * Gaussian(random));
            q[k] += (float)(sigma * Gaussian(random));
        }
    }

    /// <summary>The frequency deviation, sample by sample.</summary>
    private static float[] Frequency(SyntheticSignal s, double fs, int n, Random random)
    {
        var f = new float[n];
        switch (s.Kind)
        {
            case SyntheticKind.FmVoice:
            {
                var speech = s.Speech ? Speech(fs, n, random) : new float[n];
                for (var k = 0; k < n; k++)
                    f[k] = (float)(2500 * speech[k] + (s.CtcssHz > 0 ? 600 * Math.Sin(2 * Math.PI * s.CtcssHz * k / fs) : 0));
                break;
            }
            case SyntheticKind.WideFm:
                for (var k = 0; k < n; k++)
                {
                    var t = k / fs;
                    f[k] = (float)(25_000 * Math.Sin(2 * Math.PI * 1000 * t) + 20_000 * Math.Sin(2 * Math.PI * 7300 * t) + 7_500 * Math.Sin(2 * Math.PI * 19_000 * t));
                }
                break;
            case SyntheticKind.P25 or SyntheticKind.Dmr or SyntheticKind.Nxdn48 or SyntheticKind.Fsk2:
            {
                var (rate, unit, symbols) = s.Kind switch
                {
                    SyntheticKind.P25 => (4800.0, 600.0, P25Symbols(s, random)),
                    SyntheticKind.Dmr => (4800.0, 648.0, DmrSymbols(s, random)),
                    SyntheticKind.Nxdn48 => (2400.0, 350.0, NxdnSymbols(random)),
                    _ => (s.SymbolRate, s.DeviationHz, Enumerable.Range(0, 100_000).Select(_ => random.Next(2) == 0 ? 1 : -1).ToArray()),
                };
                var raw = new double[n];
                for (var k = 0; k < n; k++) raw[k] = unit * symbols[(int)(k * rate / fs) % symbols.Length];
                // Smooth the steps over 60% of a symbol, as a transmitter's filter would.
                var width = Math.Max(1, (int)(0.6 * fs / rate));
                var sum = 0.0;
                for (var k = 0; k < n; k++)
                {
                    sum += raw[k];
                    if (k >= width) sum -= raw[k - width];
                    f[Math.Max(0, k - width / 2)] = (float)(sum / Math.Min(k + 1, width));
                }
                break;
            }
        }
        return f;
    }

    /// <summary>
    /// Voice-like audio, peak about ±1: a gliding pitch (90-210 Hz) with its harmonics shaped by three formants
    /// that wander, coming and going like syllables. Made at 16 kHz and stretched to the sample rate.
    /// </summary>
    private static float[] Speech(double fs, int n, Random random)
    {
        const double Rate = 16_000;
        var m = (int)(n * Rate / fs) + 2;
        var low = new double[m];
        var phases = new double[24];
        for (var h = 0; h < phases.Length; h++) phases[h] = random.NextDouble() * 2 * Math.PI;
        var drift = random.NextDouble() * 10;
        var peak = 1e-9;
        for (var k = 0; k < m; k++)
        {
            var t = k / Rate;
            var pitch = 150 + 45 * Math.Sin(2 * Math.PI * 0.9 * t + drift) + 15 * Math.Sin(2 * Math.PI * 2.3 * t);
            var f1 = 600 + 200 * Math.Sin(2 * Math.PI * 1.7 * t + drift);
            var f2 = 1500 + 400 * Math.Sin(2 * Math.PI * 1.1 * t);
            var f3 = 2600 + 300 * Math.Sin(2 * Math.PI * 0.6 * t);
            var syllable = Math.Max(0, Math.Sin(2 * Math.PI * 3.3 * t + Math.Sin(2 * Math.PI * 0.4 * t)));
            var v = 0.0;
            for (var h = 0; h < phases.Length; h++)
            {
                phases[h] += 2 * Math.PI * pitch * (h + 1) / Rate;
                var fh = pitch * (h + 1);
                if (fh < 300 || fh > 3400) continue;
                var gain = Formant(fh, f1, 150) + 0.6 * Formant(fh, f2, 200) + 0.3 * Formant(fh, f3, 250);
                v += gain * Math.Sin(phases[h]);
            }
            low[k] = syllable * v;
            peak = Math.Max(peak, Math.Abs(low[k]));
        }
        var a = new float[n];
        for (var k = 0; k < n; k++)
        {
            var x = k * Rate / fs;
            var j = (int)x;
            var frac = x - j;
            a[k] = (float)((low[j] * (1 - frac) + low[Math.Min(j + 1, m - 1)] * frac) / peak);
        }
        return a;
    }

    private static double Formant(double f, double centre, double width) => 1 / (1 + (f - centre) * (f - centre) / (width * width));

    private static int SymbolOf(int dibit) => dibit switch { 1 => 3, 0 => 1, 2 => -1, _ => -3 };

    private static IEnumerable<int> HexSymbols(string hex) =>
        hex.SelectMany(ch => { var v = Convert.ToInt32(ch.ToString(), 16); return new[] { SymbolOf(v >> 2), SymbolOf(v & 3) }; });

    private static IEnumerable<int> BitsSymbols(int value, int bits)
    {
        for (var b = bits - 2; b >= 0; b -= 2) yield return SymbolOf((value >> b) & 3);
    }

    private static int RandomSymbol(Random r) => SymbolOf(r.Next(4));

    /// <summary>P25 frames: frame sync, NID (NAC, DUID, random parity), random data; 360 symbols for control, 864 for voice.</summary>
    private static int[] P25Symbols(SyntheticSignal s, Random r)
    {
        var symbols = new List<int>();
        var voice = s.Duid != 7;
        for (var frame = 0; frame < 40; frame++)
        {
            var duid = voice ? (frame % 2 == 0 ? 0x5 : 0xA) : s.Duid;
            symbols.AddRange(HexSymbols("5575F5FF77FF"));
            symbols.AddRange(BitsSymbols(s.Nac, 12));
            symbols.AddRange(BitsSymbols(duid, 4));
            var length = voice ? 864 : 360;
            while (symbols.Count < (frame + 1) * length) symbols.Add(RandomSymbol(r));
        }
        return [.. symbols];
    }

    /// <summary>DMR repeater idle bursts: CACH, info, slot type (colour code, data type 9 = idle), base station data sync, slot type, info.</summary>
    private static int[] DmrSymbols(SyntheticSignal s, Random r)
    {
        var symbols = new List<int>();
        for (var burst = 0; burst < 300; burst++)
        {
            for (var k = 0; k < 12 + 49; k++) symbols.Add(RandomSymbol(r));
            symbols.AddRange(BitsSymbols(s.ColorCode, 4));
            symbols.AddRange(BitsSymbols(0x9, 4));
            symbols.Add(RandomSymbol(r));
            symbols.AddRange(HexSymbols("DFF57D75DF5D"));
            for (var k = 0; k < 5 + 49; k++) symbols.Add(RandomSymbol(r));
        }
        return [.. symbols];
    }

    /// <summary>NXDN48 frames: the frame sync word, then random symbols to 192.</summary>
    private static int[] NxdnSymbols(Random r)
    {
        var symbols = new List<int>();
        for (var frame = 0; frame < 60; frame++)
        {
            symbols.AddRange(HexSymbols("CDF59"));
            while (symbols.Count < (frame + 1) * 192) symbols.Add(RandomSymbol(r));
        }
        return [.. symbols];
    }

    private static double Gaussian(Random r)
    {
        var u1 = 1.0 - r.NextDouble();
        var u2 = r.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
