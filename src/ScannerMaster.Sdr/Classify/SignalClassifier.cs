using System.Globalization;
using Uniden.Protocol;

namespace ScannerMaster.Sdr.Classify;

/// <summary>A short recording of complex samples around <see cref="CenterHz"/>, full scale about ±1.</summary>
public sealed record IqCapture(float[] I, float[] Q, double SampleRate, long CenterHz)
{
    public int Length => I.Length;
    public TimeSpan Duration => TimeSpan.FromSeconds(I.Length / SampleRate);
}

/// <summary>What kind of signal a capture holds.</summary>
public enum SignalMode { NothingHeard, Carrier, AnalogFm, WideFm, Am, P25, P25Phase2, Dmr, Nxdn, Fsk4, Fsk2 }

/// <summary>What <see cref="SignalClassifier"/> made of a capture.</summary>
/// <param name="Label">Short, for the grid: "P25 control channel", "Analog FM", "DMR repeater".</param>
/// <param name="Digital">True for digital voice or data, false for analog, null when nothing was heard.</param>
/// <param name="SnrDb">Peak over the noise floor, per 250 Hz or so.</param>
/// <param name="BandwidthHz">Occupied bandwidth (where it is within 26 dB of its peak).</param>
/// <param name="OffsetHz">How far the signal's middle is from the frequency asked for, as the SDR reads it.</param>
public sealed record SignalClass(SignalMode Mode, string Label, bool? Digital, double SnrDb, double BandwidthHz, double OffsetHz)
{
    /// <summary>A CTCSS tone (analog FM) or NAC (P25) read from the signal.</summary>
    public SubAudio? Tone { get; init; }

    /// <summary>Symbols per second of a digital signal, or 0.</summary>
    public double SymbolRate { get; init; }

    /// <summary>2 or 4 for FSK, 0 otherwise.</summary>
    public int Levels { get; init; }

    /// <summary>The outer FSK deviation, or the voice deviation (rms) of analog FM.</summary>
    public double DeviationHz { get; init; }

    /// <summary>Anything else read, such as "colour code 1".</summary>
    public string Note { get; init; } = "";

    public string Summary
    {
        get
        {
            var c = CultureInfo.InvariantCulture;
            var parts = new List<string> { Label };
            if (Tone is { } t) parts.Add(t.ToString());
            if (Note.Length > 0) parts.Add(Note);
            if (Mode != SignalMode.NothingHeard)
            {
                if (SymbolRate > 0 && !Label.Contains("baud", StringComparison.Ordinal)) parts.Add(string.Create(c, $"{SymbolRate:0} baud"));
                parts.Add(string.Create(c, $"{BandwidthHz / 1000:0.#} kHz wide"));
                if (Math.Abs(OffsetHz) >= 1500) parts.Add(string.Create(c, $"{OffsetHz / 1000:+0.0;-0.0} kHz off"));
            }
            parts.Add(string.Create(c, $"SNR {SnrDb:0} dB"));
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Works out what a signal is from a second or two of IQ samples, without a scanner:
/// <list type="number">
/// <item>An averaged spectrum finds the signal near the frequency asked for (an SDR can read a few kHz off),
/// its noise floor, SNR and occupied bandwidth. Over 60 kHz wide is broadcast FM.</item>
/// <item>The signal is moved to 0 Hz, filtered to a little over its bandwidth (at most ±12.5 kHz) and FM-demodulated. Only the parts where it is on
/// the air are used.</item>
/// <item>A spectral line in the squared slope of the demodulated signal gives the symbol rate of FSK
/// (512-9600 baud). Without one, the signal is analog: AM if its envelope varies and its frequency
/// doesn't, a bare carrier if neither does, otherwise FM, with its CTCSS tone if it has one.</item>
/// <item>For FSK, the symbols are sampled at the best timing and clustered into 2 or 4 levels. Four-level
/// symbols are searched for the P25 frame sync (then the NAC and data unit are read), the DMR syncs (then
/// the colour code) and the NXDN frame sync word.</item>
/// </list>
/// Receive only, and nothing is decoded beyond those few header fields.
/// </summary>
public static class SignalClassifier
{
    public const double MinSnrDb = 10;
    public const double WideFmHz = 60_000;
    private const double BasebandRate = 48_000;
    private const double ChannelCutoffHz = 12_500;
    private const double MinLineDb = 13;
    private const double MaxFskKurtosis = 2.3;
    private const double MinEye = 1.25;
    private static readonly int[] Rates = [512, 1200, 2400, 3600, 4800, 6000, 9600];

    // Sync patterns as hex, two bits per symbol (01 = +3, 00 = +1, 10 = -1, 11 = -3).
    private static readonly int[] P25Sync = Symbols("5575F5FF77FF");
    private static readonly int[] NxdnSync = Symbols("CDF59");
    private static readonly (string Kind, bool Data, int[] Sync)[] DmrSyncs =
    [
        ("repeater", false, Symbols("755FD7DF75F7")), ("repeater", true, Symbols("DFF57D75DF5D")),
        ("radio", false, Symbols("7F7D5DD57DFD")), ("radio", true, Symbols("D5D7F77FD757")),
        ("direct", false, Symbols("5D577F7757FF")), ("direct", true, Symbols("F7FDD5DDFD55")),
        ("direct", false, Symbols("7DFFD5F55D5F")), ("direct", true, Symbols("D7557F5FF7F5")),
    ];

    /// <summary>Classifies the signal on <paramref name="targetHz"/> in the capture.</summary>
    public static SignalClass Classify(IqCapture capture, long targetHz)
    {
        if (capture.Length < 4096) throw new ArgumentException("The capture is too short to classify.", nameof(capture));
        var (psd, binHz, windowPower) = Spectrum(capture);
        var n = psd.Length;
        var smooth = MovingAverage(psd, 5);
        var floor = Median(smooth, (int)(n * 0.1), (int)(n * 0.9));
        var targetRel = (double)(targetHz - capture.CenterHz);
        var tb = (int)Math.Round(targetRel / binHz + n / 2.0);
        var window = Math.Max(2, (int)(15_000 / binHz));
        var peakBin = Math.Clamp(tb, 0, n - 1);
        var peak = 0.0;
        for (var k = Math.Max(0, tb - window); k <= Math.Min(n - 1, tb + window); k++)
            if (smooth[k] > peak) { peak = smooth[k]; peakBin = k; }
        var snr = 10 * Math.Log10(Math.Max(peak, 1e-30) / Math.Max(floor, 1e-30));
        if (snr < MinSnrDb) return new SignalClass(SignalMode.NothingHeard, "Nothing on the air", null, snr, 0, 0);

        var threshold = Math.Max(floor * 4, peak / 400);
        var limit = (int)(150_000 / binHz);
        var lo = Expand(smooth, peakBin, -1, threshold, limit);
        var hi = Expand(smooth, peakBin, +1, threshold, limit);
        double sum = 0, weighted = 0;
        for (var k = lo; k <= hi; k++)
        {
            var p = Math.Max(0, psd[k] - floor);
            sum += p;
            weighted += p * (k - n / 2.0);
        }
        var centreRel = (sum > 0 ? weighted / sum : peakBin - n / 2.0) * binHz;
        var bandwidth = Math.Max(binHz, (hi - lo + 1 - 4) * binHz);   // less the smoothing's spread
        var offset = centreRel - targetRel;
        if (bandwidth > WideFmHz) return new SignalClass(SignalMode.WideFm, "Wide FM (broadcast)", false, snr, bandwidth, offset);

        var cutoff = Math.Clamp(bandwidth * 0.6, 4_000, ChannelCutoffHz);
        var (zi, zq, rate) = Baseband(capture, centreRel, cutoff);
        var runs = OnAir(zi, zq, rate);
        if (runs.Count == 0) return new SignalClass(SignalMode.NothingHeard, "Nothing on the air", null, snr, bandwidth, offset);

        var freqs = runs.Select(r => Demodulate(zi, zq, r.Start, r.Length, rate)).ToList();
        // The envelope's spread less what the noise alone would give: the noise in the ±12.5 kHz channel,
        // from the floor of the spectrum, against the signal's power where it is on.
        var noisePower = floor / windowPower * (2 * cutoff / capture.SampleRate);
        var signalPower = runs.Sum(r => Power(zi, zq, r.Start, r.Length)) / runs.Count;
        var spread = EnvelopeSpread(zi, zq, runs);
        var envelopeSpread = Math.Sqrt(Math.Max(0, spread * spread - noisePower / Math.Max(signalPower, 1e-30) / 2));
        var voiceRms = VoiceDeviation(freqs, rate);
        var (symbolRate, _) = SymbolRate(freqs, rate);

        if (symbolRate > 0 && Digital(freqs, rate, symbolRate, snr, bandwidth, offset) is { } digital) return digital;

        if (envelopeSpread > 0.05 && voiceRms < 1200)
            return new SignalClass(SignalMode.Am, "AM", false, snr, bandwidth, offset);
        var tone = Ctcss(freqs, rate);
        if (voiceRms < 300)
            return tone is null
                ? new SignalClass(SignalMode.Carrier, "Carrier only (no modulation)", false, snr, bandwidth, offset) { DeviationHz = voiceRms }
                : new SignalClass(SignalMode.AnalogFm, "Analog FM (no speech heard)", false, snr, bandwidth, offset) { Tone = tone, DeviationHz = voiceRms };
        return new SignalClass(SignalMode.AnalogFm, "Analog FM", false, snr, bandwidth, offset) { Tone = tone, DeviationHz = voiceRms };
    }

    // ------------------------------------------------------------------ digital

    private static SignalClass? Digital(List<float[]> freqs, double rate, double symbolRate, double snr, double bandwidth, double offset)
    {
        var sps = rate / symbolRate;
        var sampled = freqs.Select(f => SampleSymbols(f, sps)).Where(s => s.Values.Length >= 24).ToList();
        var runs = sampled.Select(s => s.Values).ToList();
        var all = runs.SelectMany(s => s).ToArray();
        if (all.Length < 48) return null;
        // Symbols have an eye: sampled between symbols they spread much less than at their middles. Speech doesn't.
        var eye = sampled.Sum(s => s.Eye * s.Values.Length) / all.Length;
        if (eye < MinEye) return null;
        var mean = all.Average();
        for (var r = 0; r < runs.Count; r++) for (var i = 0; i < runs[r].Length; i++) runs[r][i] -= mean;
        for (var i = 0; i < all.Length; i++) all[i] -= mean;

        // FSK symbols sit on a few levels, so their kurtosis is low (2 levels: 1, 4 levels: 1.64, plus noise).
        // Speech and noise pile up around the middle (3 or more), even when they happen to show a line.
        double m2 = 0, m4 = 0;
        foreach (var v in all)
        {
            m2 += v * v;
            m4 += v * v * v * v;
        }
        m2 /= all.Length;
        m4 /= all.Length;
        if (m2 <= 0 || m4 / (m2 * m2) > MaxFskKurtosis) return null;

        var (c4, w4) = KMeans(all, 4);
        var (c2, w2) = KMeans(all, 2);
        var outerGap = (c4[1] - c4[0] + c4[3] - c4[2]) / 2;
        var innerGap = c4[2] - c4[1];
        var ratio = innerGap / Math.Max(outerGap, 1e-9);
        var levels = w2 / Math.Max(w4, 1e-9) > 3 && ratio is > 0.6 and < 1.7 ? 4
            : ratio > 2.2 ? 2
            : w2 / Math.Max(w4, 1e-9) > 4 ? 4 : 2;
        var nominal = Rates.MinBy(r => Math.Abs(r - symbolRate));
        var baud = string.Create(CultureInfo.InvariantCulture, $"{nominal}");

        if (levels == 2)
        {
            var deviation = (c2[1] - c2[0]) / 2;
            var label = nominal switch
            {
                3600 => "FSK 3600 baud (likely a Motorola trunking control channel)",
                9600 => "FSK 9600 baud (likely EDACS or data)",
                512 or 1200 or 2400 when deviation > 3000 => $"FSK {baud} baud (likely a pager)",
                _ => $"FSK {baud} baud",
            };
            return new SignalClass(SignalMode.Fsk2, label, true, snr, bandwidth, offset) { SymbolRate = symbolRate, Levels = 2, DeviationHz = deviation };
        }

        var outer = (c4[3] - c4[0]) / 2;
        var t1 = (c4[0] + c4[1]) / 2;
        var t2 = (c4[1] + c4[2]) / 2;
        var t3 = (c4[2] + c4[3]) / 2;
        var sliced = runs.Select(s => s.Select(x => x > t3 ? 3 : x > t2 ? 1 : x > t1 ? -1 : -3).ToArray()).ToList();
        SignalClass Make(SignalMode mode, string label) =>
            new(mode, label, true, snr, bandwidth, offset) { SymbolRate = symbolRate, Levels = 4, DeviationHz = outer };

        // P25 Phase 1: frame sync, then NID = NAC (12 bits) and data unit ID (4 bits).
        var p25 = Find(sliced, P25Sync, 3, true);
        if (p25.Count > 0)
        {
            // Each of the NID's first 8 symbols is voted on separately across the frames, so a symbol error
            // in one frame doesn't cost the whole NAC. Voice alternates DUIDs 5 and A, so those are voted per frame.
            var votes = Enumerable.Range(0, 8).Select(_ => new List<int>()).ToArray();
            var duids = new List<int>();
            foreach (var (run, pos, inverted) in p25)
            {
                var s = sliced[run];
                if (pos + 32 > s.Length) continue;
                for (var k = 0; k < 8; k++) votes[k].Add(Dibit(s[pos + 24 + k], inverted));
                duids.Add((Dibit(s[pos + 30], inverted) << 2) | Dibit(s[pos + 31], inverted));
            }
            var voice = duids.Count(d => d is 0x5 or 0xA or 0x0 or 0x3 or 0xF);
            var kind = duids.Count == 0 ? "P25"
                : voice * 2 > duids.Count ? "P25 voice"
                : Majority(duids) switch { 0x7 => "P25 control channel", 0xC => "P25 data", _ => "P25" };
            var result = Make(SignalMode.P25, kind);
            if (votes[0].Count == 0) return result;
            var nac = 0;
            for (var k = 0; k < 6; k++) nac = (nac << 2) | Majority(votes[k])!.Value;
            return result with { Tone = SubAudio.Nac(nac) };
        }

        // DMR: the syncs map onto each other when the spectrum is inverted, so only the normal sense is searched.
        var dmrHits = DmrSyncs.SelectMany(d => Find(sliced, d.Sync, 3, false).Select(h => (d.Kind, d.Data, h.Run, h.Pos))).ToList();
        if (dmrHits.Count > 0)
        {
            var kind = dmrHits.GroupBy(h => h.Kind).MaxBy(g => g.Count())!.Key;
            var colours = new List<int>();
            foreach (var h in dmrHits.Where(h => h.Data && h.Pos >= 5))
            {
                var s = sliced[h.Run];
                colours.Add((Dibit(s[h.Pos - 5], false) << 2) | Dibit(s[h.Pos - 4], false));
            }
            var label = kind switch { "repeater" => "DMR repeater", "radio" => "DMR (radio to repeater)", _ => "DMR direct mode" };
            var result = Make(SignalMode.Dmr, label);
            return Majority(colours) is { } cc ? result with { Note = $"colour code {cc}" } : result;
        }

        // NXDN: a short sync word, so it has to come back a frame (80 ms) later.
        var frame = nominal == 2400 ? 192 : 384;
        var nxdn = Find(sliced, NxdnSync, 0, true);
        bool FrameApart(int a, int b)
        {
            var m = (b - a) % frame;
            return m <= 1 || m >= frame - 1;
        }
        var repeats = nxdn.Count(a => nxdn.Any(b => b.Run == a.Run && b.Pos > a.Pos && FrameApart(a.Pos, b.Pos)));
        if (repeats > 0 && nominal is 2400 or 4800)
            return Make(SignalMode.Nxdn, nominal == 2400 ? "NXDN48" : "NXDN96");

        if (nominal == 6000) return Make(SignalMode.P25Phase2, "P25 Phase 2 (TDMA)");
        return Make(SignalMode.Fsk4, $"4-level FSK, {baud} baud (no P25, DMR or NXDN sync found)");
    }

    /// <summary>The value of a ±1/±3 symbol as two bits (+3 = 01, +1 = 00, -1 = 10, -3 = 11).</summary>
    private static int Dibit(int symbol, bool inverted) => (inverted ? -symbol : symbol) switch { 3 => 1, 1 => 0, -1 => 2, _ => 3 };

    private static int[] Symbols(string hex)
    {
        var result = new List<int>();
        foreach (var ch in hex)
        {
            var v = Convert.ToInt32(ch.ToString(), 16);
            foreach (var d in new[] { v >> 2, v & 3 }) result.Add(d switch { 1 => 3, 0 => 1, 2 => -1, _ => -3 });
        }
        return [.. result];
    }

    /// <summary>Where the pattern occurs with at most <paramref name="maxErrors"/> wrong symbols (and, if asked, upside down).</summary>
    private static List<(int Run, int Pos, bool Inverted)> Find(List<int[]> runs, int[] pattern, int maxErrors, bool bothSenses)
    {
        var hits = new List<(int, int, bool)>();
        for (var r = 0; r < runs.Count; r++)
        {
            var s = runs[r];
            for (var p = 0; p + pattern.Length <= s.Length; p++)
            {
                foreach (var inverted in bothSenses ? new[] { false, true } : [false])
                {
                    var errors = 0;
                    for (var k = 0; k < pattern.Length && errors <= maxErrors; k++)
                        if ((inverted ? -s[p + k] : s[p + k]) != pattern[k]) errors++;
                    if (errors <= maxErrors)
                    {
                        hits.Add((r, p, inverted));
                        p += pattern.Length - 1;
                        break;
                    }
                }
            }
        }
        return hits;
    }

    private static int? Majority(List<int> values) =>
        values.Count == 0 ? null : values.GroupBy(v => v).MaxBy(g => g.Count())!.Key;

    /// <summary>
    /// The demodulated frequency at each symbol's best sampling instant, re-timed every 240 symbols, and how much
    /// more the values spread at the best instant than at the worst (the eye opening).
    /// </summary>
    private static (double[] Values, double Eye) SampleSymbols(float[] f, double sps)
    {
        var smooth = MovingAverage(f, Math.Max(1, (int)Math.Round(sps * 0.4)));
        var total = (int)((smooth.Length - 2) / sps) - 1;
        if (total <= 0) return ([], 0);
        var result = new double[total];
        const int Chunk = 240;
        double eyeSum = 0;
        var chunks = 0;
        for (var k0 = 0; k0 < total; k0 += Chunk)
        {
            var count = Math.Min(Chunk, total - k0);
            var bestTheta = 0.0;
            var bestVariance = -1.0;
            var worstVariance = double.MaxValue;
            for (var t = 0; t < 10; t++)
            {
                double s1 = 0, s2 = 0;
                for (var k = 0; k < count; k++)
                {
                    var v = At(smooth, (k0 + k + t / 10.0) * sps);
                    s1 += v;
                    s2 += v * v;
                }
                var variance = s2 / count - s1 / count * (s1 / count);
                if (variance > bestVariance) { bestVariance = variance; bestTheta = t / 10.0; }
                worstVariance = Math.Min(worstVariance, variance);
            }
            if (count >= 24)
            {
                eyeSum += bestVariance / Math.Max(worstVariance, 1e-12);
                chunks++;
            }
            for (var k = 0; k < count; k++) result[k0 + k] = At(smooth, (k0 + k + bestTheta) * sps);
        }
        return (result, chunks == 0 ? 0 : eyeSum / chunks);
    }

    private static double At(double[] x, double position)
    {
        var i = (int)position;
        if (i >= x.Length - 1) return x[^1];
        var frac = position - i;
        return x[i] * (1 - frac) + x[i + 1] * frac;
    }

    /// <summary>One-dimensional k-means: sorted centres and the mean squared distance to them.</summary>
    private static (double[] Centres, double Spread) KMeans(double[] x, int k)
    {
        var sorted = x.Order().ToArray();
        var centres = Enumerable.Range(0, k).Select(i => sorted[(int)((i + 0.5) / k * (sorted.Length - 1))]).ToArray();
        var sums = new double[k];
        var counts = new int[k];
        double spread = 0;
        for (var iteration = 0; iteration < 30; iteration++)
        {
            Array.Clear(sums);
            Array.Clear(counts);
            spread = 0;
            foreach (var v in x)
            {
                var best = 0;
                for (var j = 1; j < k; j++) if (Math.Abs(v - centres[j]) < Math.Abs(v - centres[best])) best = j;
                sums[best] += v;
                counts[best]++;
                spread += (v - centres[best]) * (v - centres[best]);
            }
            var moved = false;
            for (var j = 0; j < k; j++)
            {
                if (counts[j] == 0) continue;
                var c = sums[j] / counts[j];
                if (Math.Abs(c - centres[j]) > 1e-6) moved = true;
                centres[j] = c;
            }
            if (!moved) break;
        }
        Array.Sort(centres);
        return (centres, spread / x.Length);
    }

    /// <summary>The symbol rate whose spectral line stands out in the squared slope of the demodulated signal, or 0.</summary>
    internal static (double Rate, double LineDb) SymbolRate(List<float[]> freqs, double rate)
    {
        var slope = new List<float>();
        foreach (var f in freqs)
        {
            var s = MovingAverage(f, 3);
            for (var i = 1; i < s.Length - 1; i++)
            {
                var d = s[i + 1] - s[i - 1];
                slope.Add((float)(d * d));
            }
        }
        if (slope.Count < 1024) return (0, 0);
        var size = 16_384;
        while (size < slope.Count && size < 131_072) size <<= 1;
        var re = new float[size];
        var im = new float[size];
        var count = Math.Min(size, slope.Count);
        var mean = 0.0;
        for (var i = 0; i < count; i++) mean += slope[i];
        mean /= count;
        for (var i = 0; i < count; i++) re[i] = (float)(slope[i] - mean);
        new Fft(size).Forward(re, im);
        var power = new double[size / 2];
        for (var i = 0; i < power.Length; i++) power[i] = (double)re[i] * re[i] + (double)im[i] * im[i];
        var resolution = rate / size;

        var lines = new List<(int Rate, double Db, double Measured)>();
        foreach (var candidate in Rates)
        {
            var k0 = candidate / resolution;
            if (k0 * 1.1 >= power.Length) continue;
            var span = Math.Max(2, (int)(k0 * 0.01));
            var peakBin = (int)k0;
            for (var k = (int)k0 - span; k <= (int)k0 + span; k++) if (power[k] > power[peakBin]) peakBin = k;
            var background = new List<double>();
            for (var k = (int)(k0 * 0.9); k <= (int)(k0 * 1.1); k++)
                if (Math.Abs(k - k0) > Math.Max(4, k0 * 0.03)) background.Add(power[k]);
            if (background.Count == 0) continue;
            background.Sort();
            var db = 10 * Math.Log10(power[peakBin] / Math.Max(background[background.Count / 2], 1e-30));
            // Parabolic interpolation of the peak in dB.
            var a = Math.Log(power[peakBin - 1] + 1e-30);
            var b = Math.Log(power[peakBin] + 1e-30);
            var c = Math.Log(power[peakBin + 1] + 1e-30);
            var shift = (a - 2 * b + c) == 0 ? 0 : 0.5 * (a - c) / (a - 2 * b + c);
            lines.Add((candidate, db, (peakBin + Math.Clamp(shift, -0.5, 0.5)) * resolution));
        }
        var passing = lines.Where(l => l.Db >= MinLineDb).ToList();
        if (passing.Count == 0) return (0, lines.Count == 0 ? 0 : lines.Max(l => l.Db));
        var best = passing.Max(l => l.Db);
        // The lowest rate with a strong line: a 2400 baud signal also shows a weaker line at 4800.
        var chosen = passing.Where(l => l.Db >= best - 8).MinBy(l => l.Rate);
        return (chosen.Measured, chosen.Db);
    }

    // ------------------------------------------------------------------ analog

    /// <summary>The CTCSS tone in the demodulated signal, if one stands well clear of the others.</summary>
    internal static SubAudio? Ctcss(List<float[]> freqs, double rate)
    {
        var maxCount = (int)(rate * 2);
        var x = freqs.SelectMany(f => f).Take(maxCount).Select(v => (double)v).ToArray();
        if (x.Length < rate * 0.25) return null;
        var mean = x.Average();
        double windowSum = 0;
        for (var i = 0; i < x.Length; i++)
        {
            var w = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (x.Length - 1));
            x[i] = (x[i] - mean) * w;
            windowSum += w;
        }
        var tones = SubAudio.CtcssTones;
        var powers = tones.Select(t => Goertzel(x, t, rate)).ToArray();
        var best = Array.IndexOf(powers, powers.Max());
        var median = powers.Order().ElementAt(powers.Length / 2);
        var amplitude = 2 * Math.Sqrt(powers[best]) / windowSum;   // Hz of deviation
        return powers[best] > 20 * median && amplitude > 150 ? SubAudio.Ctcss(tones[best]) : null;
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

    /// <summary>RMS deviation of the voice band (above about 300 Hz) of the demodulated signal.</summary>
    private static double VoiceDeviation(List<float[]> freqs, double rate)
    {
        var slow = Math.Max(1, (int)Math.Round(rate / 300));
        double s2 = 0;
        long n = 0;
        foreach (var f in freqs)
        {
            var fast = MovingAverage(f, 3);
            var trend = MovingAverage(f, slow);
            for (var i = 0; i < f.Length; i++)
            {
                var v = fast[i] - trend[i];
                s2 += v * v;
                n++;
            }
        }
        return n == 0 ? 0 : Math.Sqrt(s2 / n);
    }

    private static double Power(float[] zi, float[] zq, int start, int length)
    {
        double s = 0;
        for (var i = start; i < start + length; i++) s += (double)zi[i] * zi[i] + (double)zq[i] * zq[i];
        return s / Math.Max(1, length);
    }

    /// <summary>Standard deviation of the envelope over its mean, where the signal is on.</summary>
    private static double EnvelopeSpread(float[] zi, float[] zq, List<(int Start, int Length)> runs)
    {
        double s1 = 0, s2 = 0;
        long n = 0;
        foreach (var (start, length) in runs)
            for (var i = start; i < start + length; i++)
            {
                var a = Math.Sqrt((double)zi[i] * zi[i] + (double)zq[i] * zq[i]);
                s1 += a;
                s2 += a * a;
                n++;
            }
        if (n == 0 || s1 == 0) return 0;
        var mean = s1 / n;
        return Math.Sqrt(Math.Max(0, s2 / n - mean * mean)) / mean;
    }

    // ------------------------------------------------------------------ signal processing

    /// <summary>Averaged power spectrum, lowest frequency first, with bins of about 250 Hz.</summary>
    private static (double[] Power, double BinHz, double WindowPower) Spectrum(IqCapture c)
    {
        var n = 256;
        while (n < c.SampleRate / 250 && n < 65_536) n <<= 1;
        while (n > c.Length) n >>= 1;
        var fft = new Fft(n);
        var re = new float[n];
        var im = new float[n];
        var window = new float[n];
        for (var i = 0; i < n; i++) window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1)));
        var sum = new double[n];
        var frames = 0;
        for (var start = 0; start + n <= c.Length && frames < 400; start += n, frames++)
        {
            for (var i = 0; i < n; i++)
            {
                re[i] = c.I[start + i] * window[i];
                im[i] = c.Q[start + i] * window[i];
            }
            fft.Forward(re, im);
            for (var i = 0; i < n; i++) sum[i] += (double)re[i] * re[i] + (double)im[i] * im[i];
        }
        var shifted = new double[n];
        for (var i = 0; i < n; i++) shifted[(i + n / 2) % n] = sum[i] / Math.Max(1, frames);
        var windowPower = window.Sum(w => (double)w * w);
        return (shifted, c.SampleRate / n, windowPower);
    }

    private static int Expand(double[] p, int from, int direction, double threshold, int limit)
    {
        var edge = from;
        var gap = 0;
        for (var k = from + direction; k >= 0 && k < p.Length && Math.Abs(k - from) <= limit; k += direction)
        {
            if (p[k] > threshold) { edge = k; gap = 0; }
            else if (++gap > 3) break;
        }
        return edge;
    }

    /// <summary>Moves <paramref name="shiftHz"/> to 0 Hz, filters to ±<paramref name="cutoffHz"/> and decimates to about 48 kHz.</summary>
    internal static (float[] I, float[] Q, double Rate) Baseband(IqCapture c, double shiftHz, double cutoffHz = ChannelCutoffHz)
    {
        var fs = c.SampleRate;
        var d = Math.Max(1, (int)Math.Floor(fs / BasebandRate));
        var taps = Lowpass(cutoffHz / fs, Math.Min(2001, (int)(3.3 * fs / 6000) | 1));
        var n = c.Length;
        var mi = new float[n];
        var mq = new float[n];
        var step = -2 * Math.PI * shiftHz / fs;
        for (var i = 0; i < n; i++)
        {
            var (s, co) = Math.SinCos(step * i);
            mi[i] = (float)(c.I[i] * co - c.Q[i] * s);
            mq[i] = (float)(c.I[i] * s + c.Q[i] * co);
        }
        var outputs = Math.Max(0, (n - taps.Length) / d + 1);
        var oi = new float[outputs];
        var oq = new float[outputs];
        for (var j = 0; j < outputs; j++)
        {
            var o = j * d;
            float ai = 0, aq = 0;
            for (var k = 0; k < taps.Length; k++)
            {
                ai += taps[k] * mi[o + k];
                aq += taps[k] * mq[o + k];
            }
            oi[j] = ai;
            oq[j] = aq;
        }
        return (oi, oq, fs / d);
    }

    private static float[] Lowpass(double cutoff, int length)
    {
        var h = new float[length];
        var mid = (length - 1) / 2.0;
        double sum = 0;
        for (var k = 0; k < length; k++)
        {
            var x = k - mid;
            var sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
            var w = 0.54 - 0.46 * Math.Cos(2 * Math.PI * k / (length - 1));
            h[k] = (float)(sinc * w);
            sum += h[k];
        }
        for (var k = 0; k < length; k++) h[k] = (float)(h[k] / sum);
        return h;
    }

    /// <summary>The stretches (at least 40 ms) where the signal is within 10 dB of its usual level.</summary>
    private static List<(int Start, int Length)> OnAir(float[] zi, float[] zq, double rate)
    {
        var block = Math.Max(1, (int)(rate * 0.005));
        var blocks = zi.Length / block;
        var runs = new List<(int, int)>();
        if (blocks == 0) return runs;
        var power = new double[blocks];
        for (var b = 0; b < blocks; b++)
        {
            double s = 0;
            for (var i = b * block; i < (b + 1) * block; i++) s += (double)zi[i] * zi[i] + (double)zq[i] * zq[i];
            power[b] = s / block;
        }
        var reference = power.Order().ElementAt((int)(blocks * 0.9));
        var minimum = (int)(rate * 0.04);
        var startBlock = -1;
        for (var b = 0; b <= blocks; b++)
        {
            var on = b < blocks && power[b] > reference / 10;
            if (on && startBlock < 0) startBlock = b;
            if (!on && startBlock >= 0)
            {
                var length = (b - startBlock) * block;
                if (length >= minimum) runs.Add((startBlock * block, length));
                startBlock = -1;
            }
        }
        return runs;
    }

    /// <summary>Instantaneous frequency in Hz (FM discriminator).</summary>
    private static float[] Demodulate(float[] zi, float[] zq, int start, int length, double rate)
    {
        var f = new float[length];
        var scale = rate / (2 * Math.PI);
        for (var i = 1; i < length; i++)
        {
            var a = start + i;
            var re = (double)zi[a] * zi[a - 1] + (double)zq[a] * zq[a - 1];
            var im = (double)zq[a] * zi[a - 1] - (double)zi[a] * zq[a - 1];
            f[i] = (float)(Math.Atan2(im, re) * scale);
        }
        if (length > 1) f[0] = f[1];
        return f;
    }

    private static double[] MovingAverage(float[] x, int width) => MovingAverage(Array.ConvertAll(x, v => (double)v), width);

    /// <summary>Centred moving average; the ends average what's there.</summary>
    private static double[] MovingAverage(double[] x, int width)
    {
        if (width <= 1) return (double[])x.Clone();
        var prefix = new double[x.Length + 1];
        for (var i = 0; i < x.Length; i++) prefix[i + 1] = prefix[i] + x[i];
        var result = new double[x.Length];
        var half = width / 2;
        for (var i = 0; i < x.Length; i++)
        {
            var lo = Math.Max(0, i - half);
            var hi = Math.Min(x.Length, i - half + width);
            result[i] = (prefix[hi] - prefix[lo]) / Math.Max(1, hi - lo);
        }
        return result;
    }

    private static double Median(double[] x, int from, int to)
    {
        var part = x[from..Math.Max(from + 1, to)];
        Array.Sort(part);
        return part[part.Length / 2];
    }
}
