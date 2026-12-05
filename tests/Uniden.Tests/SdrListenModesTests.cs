using ScannerMaster.Sdr.Classify;
using ScannerMaster.Sdr.Listen;
using Uniden.Protocol;
using Xunit;

namespace Uniden.Tests;

/// <summary>SSB, CW, fine tuning, filter widths and the CTCSS/DCS detector and tone squelch.</summary>
public class SdrListenModesTests
{
    private const long Target = 14_230_000;
    private const double Rate = 1_024_000;
    private static readonly long Center = IqSources.CenterFor(Target);

    /// <summary>A carrier at <paramref name="offsetHz"/> from the target, frequency-modulated by <paramref name="deviation"/>, with a little noise.</summary>
    private static IqCapture Make(double seconds, double offsetHz, Func<double, double>? deviation = null, int seed = 1)
    {
        var random = new Random(seed);
        var n = (int)(Rate * seconds);
        var i = new float[n];
        var q = new float[n];
        var phase = 0.0;
        for (var k = 0; k < n; k++)
        {
            var t = k / Rate;
            phase += 2 * Math.PI * (Target - Center + offsetHz + (deviation?.Invoke(t) ?? 0)) / Rate;
            if (phase > Math.PI) phase -= 2 * Math.PI;
            i[k] = (float)(0.5 * Math.Cos(phase) + 0.002 * (random.NextDouble() - 0.5));
            q[k] = (float)(0.5 * Math.Sin(phase) + 0.002 * (random.NextDouble() - 0.5));
        }
        return new IqCapture(i, q, Rate, Center);
    }

    private static float[] Run(Demodulator d, IqCapture c, int blockSize = 32_768)
    {
        var output = new List<float>();
        for (var at = 0; at < c.Length; at += blockSize)
        {
            var n = Math.Min(blockSize, c.Length - at);
            output.AddRange(d.Process(new IqCapture(c.I.AsSpan(at, n).ToArray(), c.Q.AsSpan(at, n).ToArray(), c.SampleRate, c.CenterHz)));
        }
        return [.. output];
    }

    /// <summary>The strongest audio frequency after the first half second, to the nearest 10 Hz.</summary>
    private static double Pitch(float[] audio)
    {
        var x = audio.AsSpan(Demodulator.AudioRate / 2).ToArray();
        var best = 0.0;
        var bestPower = 0.0;
        for (var hz = 100.0; hz <= 3_000; hz += 10)
        {
            double re = 0, im = 0;
            for (var k = 0; k < x.Length; k++)
            {
                var a = 2 * Math.PI * hz * k / Demodulator.AudioRate;
                re += x[k] * Math.Cos(a);
                im += x[k] * Math.Sin(a);
            }
            var p = re * re + im * im;
            if (p > bestPower) (best, bestPower) = (hz, p);
        }
        return best;
    }

    private static double Rms(float[] audio) =>
        Math.Sqrt(audio.Skip(Demodulator.AudioRate / 2).Select(v => (double)v * v).DefaultIfEmpty().Average());

    [Theory]
    [InlineData(ListenMode.Usb, 1_000, 1_000)]
    [InlineData(ListenMode.Lsb, -1_200, 1_200)]
    [InlineData(ListenMode.Cw, 0, 700)]
    [InlineData(ListenMode.Cw, 100, 800)]
    public void Sideband_and_cw_carriers_come_out_at_their_pitch(ListenMode mode, double offsetHz, double pitch)
    {
        var audio = Run(new Demodulator(mode, Rate, Target - Center) { SquelchDb = 0 }, Make(1.2, offsetHz));
        Assert.Equal(pitch, Pitch(audio), 10.0);
        Assert.True(Rms(audio) > 0.1, $"too quiet: {Rms(audio)}");
    }

    [Fact]
    public void The_other_sideband_is_cut()
    {
        var right = Rms(Run(new Demodulator(ListenMode.Usb, Rate, Target - Center) { SquelchDb = 0 }, Make(1.0, 1_000)));
        // The AGC brings anything up, so compare with a second, wanted carrier present: the unwanted one must be far below it.
        var both = Make(1.0, 1_000);
        var other = Make(1.0, -1_500, seed: 2);
        for (var k = 0; k < both.Length; k++)
        {
            both.I[k] += other.I[k];
            both.Q[k] += other.Q[k];
        }
        var audio = Run(new Demodulator(ListenMode.Usb, Rate, Target - Center) { SquelchDb = 0 }, both);
        Assert.Equal(1_000, Pitch(audio), 10.0);
        Assert.True(right > 0.1);
    }

    [Fact]
    public void Fine_tuning_moves_the_pitch()
    {
        var d = new Demodulator(ListenMode.Usb, Rate, Target - Center) { SquelchDb = 0 };
        d.ShiftHz += 200;   // tuned 200 Hz higher: a carrier 1 kHz up is heard at 800 Hz
        Assert.Equal(800, Pitch(Run(d, Make(1.2, 1_000))), 10.0);
    }

    [Fact]
    public void A_narrow_fm_filter_still_passes_the_voice()
    {
        var iq = Make(1.2, 0, t => 1_500 * Math.Sin(2 * Math.PI * 1_000 * t));
        var d = new Demodulator(ListenMode.Fm, Rate, Target - Center, new ListenOptions(FilterHz: 9_000)) { SquelchDb = 0 };
        Assert.Equal(1_000, Pitch(Run(d, iq)), 10.0);
    }

    [Fact]
    public void Every_dcs_word_decodes_to_its_code_either_way_up()
    {
        foreach (var code in SubAudio.DcsCodes)
        {
            var word = Dcs.Word(code);
            // The receiver's register holds the first bit sent in its top bit.
            uint register = 0;
            for (var k = 0; k < 23; k++) register = (register << 1) | (uint)((word >> k) & 1);
            Assert.Equal(code, Dcs.Decode(register));
            Assert.Equal(code, Dcs.Decode(~register & 0x7FFFFF));
        }
    }

    [Theory]
    [InlineData(100.0)]
    [InlineData(67.0)]
    [InlineData(254.1)]
    public void A_ctcss_tone_is_heard_and_the_tone_squelch_follows_it(double hz)
    {
        Func<double, double> voice = t => 2_000 * Math.Sin(2 * Math.PI * 900 * t) + 600 * Math.Sin(2 * Math.PI * hz * t);
        var iq = Make(2.0, 0, voice);

        var d = new Demodulator(ListenMode.Fm, Rate, Target - Center) { SquelchDb = 6, ToneSquelch = SubAudio.Ctcss(hz) };
        var heard = Run(d, iq);
        Assert.Equal(SubAudio.Ctcss(hz), d.DetectedTone);
        Assert.True(d.IsOpen);
        Assert.True(Rms(heard) > 0.1);

        var other = new Demodulator(ListenMode.Fm, Rate, Target - Center) { SquelchDb = 6, ToneSquelch = SubAudio.Ctcss(hz == 100.0 ? 103.5 : 100.0) };
        var muted = Run(other, iq);
        Assert.True(other.CarrierOpen);
        Assert.False(other.IsOpen);
        Assert.Equal(0, Rms(muted));
    }

    [Theory]
    [InlineData(23, false)]
    [InlineData(754, false)]
    [InlineData(134, true)]
    public void A_dcs_code_is_heard(int code, bool inverted)
    {
        var word = Dcs.Word(code);
        double Bit(double t)
        {
            var n = (int)(t * 134.4);
            var b = (word >> (n % 23)) & 1;
            return (b == 1) ^ inverted ? 1 : -1;
        }
        var iq = Make(2.0, 0, t => 2_000 * Math.Sin(2 * Math.PI * 900 * t) + 500 * Bit(t));
        var d = new Demodulator(ListenMode.Fm, Rate, Target - Center) { SquelchDb = 6, ToneSquelch = SubAudio.Dcs(code) };
        var audio = Run(d, iq);
        Assert.Equal(SubAudioKind.Dcs, d.DetectedTone?.Kind);
        Assert.True(d.IsOpen, $"heard {d.DetectedTone}");   // the tone squelch accepts the code (or its twin)
        Assert.True(Rms(audio) > 0.1);
        if (code == 23) Assert.Equal(SubAudio.Dcs(23), d.DetectedTone);
    }

    [Fact]
    public void No_tone_is_reported_without_one()
    {
        var d = new Demodulator(ListenMode.Fm, Rate, Target - Center) { SquelchDb = 6 };
        Run(d, Make(2.0, 0, t => 2_000 * Math.Sin(2 * Math.PI * 900 * t)));
        Assert.Null(d.DetectedTone);
        Assert.True(d.IsOpen);
    }
}
