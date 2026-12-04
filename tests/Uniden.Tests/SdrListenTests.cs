using System.Diagnostics;
using ScannerMaster.App.ViewModels;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.Classify;
using ScannerMaster.Sdr.Listen;
using Uniden.Simulator;
using Xunit;

namespace Uniden.Tests;

public class SdrListenTests
{
    private const long Target = 153_890_000;
    private static readonly long Center = IqSources.CenterFor(Target);

    /// <summary>
    /// A signal 250 kHz above the centre, with <paramref name="amplitude"/> and <paramref name="deviation"/> (Hz) as
    /// functions of time, and noise for <paramref name="snrDb"/> in a 12.5 kHz channel when the amplitude is 1.
    /// </summary>
    private static IqCapture Make(double rate, double seconds, Func<double, double> amplitude, Func<double, double> deviation, double snrDb = 40, int seed = 1)
    {
        var random = new Random(seed);
        var n = (int)(rate * seconds);
        var i = new float[n];
        var q = new float[n];
        var sigma = Math.Sqrt(rate / (12_500 * 2 * Math.Pow(10, snrDb / 10)));
        var phase = 0.0;
        for (var k = 0; k < n; k++)
        {
            var t = k / rate;
            phase += 2 * Math.PI * (Target - Center + deviation(t)) / rate;
            if (phase > Math.PI) phase -= 2 * Math.PI;
            var a = amplitude(t);
            i[k] = (float)(a * Math.Cos(phase) + sigma * Gaussian(random));
            q[k] = (float)(a * Math.Sin(phase) + sigma * Gaussian(random));
        }
        return new IqCapture(i, q, rate, Center);
    }

    private static double Gaussian(Random r) => Math.Sqrt(-2 * Math.Log(1.0 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    private static IEnumerable<IqCapture> Blocks(IqCapture c, int size)
    {
        for (var at = 0; at < c.Length; at += size)
        {
            var n = Math.Min(size, c.Length - at);
            yield return new IqCapture(c.I.AsSpan(at, n).ToArray(), c.Q.AsSpan(at, n).ToArray(), c.SampleRate, c.CenterHz);
        }
    }

    private static float[] Run(Demodulator d, IqCapture c, int blockSize) => Blocks(c, blockSize).SelectMany(d.Process).ToArray();

    /// <summary>The amplitude of a tone at <paramref name="hz"/> in the audio after the first 0.3 s.</summary>
    private static double ToneLevel(float[] audio, double hz)
    {
        var x = audio.AsSpan((int)(0.3 * Demodulator.AudioRate)).ToArray();
        double re = 0, im = 0;
        for (var k = 0; k < x.Length; k++)
        {
            var a = 2 * Math.PI * hz * k / Demodulator.AudioRate;
            re += x[k] * Math.Cos(a);
            im += x[k] * Math.Sin(a);
        }
        return 2 * Math.Sqrt(re * re + im * im) / x.Length;
    }

    [Theory]
    [InlineData(2_000_000)]
    [InlineData(1_000_000)]
    [InlineData(1_024_000)]
    public void FmGivesTheVoiceWithoutTheCtcssTone(double rate)
    {
        var iq = Make(rate, 1.2, _ => 1, t => 2000 * Math.Sin(2 * Math.PI * 1000 * t) + 600 * Math.Sin(2 * Math.PI * 100 * t));
        var audio = Run(new Demodulator(ListenMode.Fm, rate, Target - Center) { SquelchDb = 0 }, iq, 50_000);
        Assert.InRange(audio.Length, 1.2 * Demodulator.AudioRate - 200, 1.2 * Demodulator.AudioRate + 10);
        Assert.InRange(ToneLevel(audio, 1000), 0.4, 0.6);
        Assert.True(ToneLevel(audio, 100) < 0.01, $"CTCSS left: {ToneLevel(audio, 100)}");
    }

    [Fact]
    public void AmGivesTheVoice()
    {
        var iq = Make(1_000_000, 1.2, t => 1 + 0.5 * Math.Sin(2 * Math.PI * 800 * t), _ => 0);
        var audio = Run(new Demodulator(ListenMode.Am, 1_000_000, Target - Center) { SquelchDb = 0 }, iq, 8192);
        Assert.InRange(ToneLevel(audio, 800), 0.3, 0.5);
    }

    [Fact]
    public void WideFmGivesTheProgramme()
    {
        var iq = Make(2_000_000, 1.2, _ => 1, t => 50_000 * Math.Sin(2 * Math.PI * 1000 * t));
        var audio = Run(new Demodulator(ListenMode.WideFm, 2_000_000, Target - Center) { SquelchDb = 0 }, iq, 131_072);
        Assert.InRange(ToneLevel(audio, 1000), 0.5, 0.7);
    }

    [Fact]
    public void BlockSizesDontChangeTheSound()
    {
        var iq = Make(1_000_000, 0.6, _ => 1, t => 2500 * Math.Sin(2 * Math.PI * 700 * t), snrDb: 25);
        var whole = Run(new Demodulator(ListenMode.Fm, 1_000_000, Target - Center) { SquelchDb = 0 }, iq, iq.Length);
        var random = new Random(5);
        var d = new Demodulator(ListenMode.Fm, 1_000_000, Target - Center) { SquelchDb = 0 };
        var pieces = new List<float>();
        for (var at = 0; at < iq.Length;)
        {
            var n = Math.Min(random.Next(300, 40_000), iq.Length - at);
            pieces.AddRange(d.Process(new IqCapture(iq.I.AsSpan(at, n).ToArray(), iq.Q.AsSpan(at, n).ToArray(), iq.SampleRate, iq.CenterHz)));
            at += n;
        }
        Assert.InRange(pieces.Count, whole.Length - 1, whole.Length + 1);
        var worst = Enumerable.Range(0, Math.Min(whole.Length, pieces.Count)).Max(k => Math.Abs(whole[k] - pieces[k]));
        Assert.True(worst < 2e-3, $"differs by {worst}");
    }

    [Theory]
    [InlineData(2_000_000, SyntheticKind.FmVoice, ListenMode.Fm)]
    [InlineData(1_000_000, SyntheticKind.FmVoice, ListenMode.Fm)]
    [InlineData(1_024_000, SyntheticKind.Am, ListenMode.Am)]
    [InlineData(1_000_000, SyntheticKind.P25, ListenMode.Fm)]
    public void SignalOverNoiseIsMeasuredInTheChannel(double rate, SyntheticKind kind, ListenMode mode)
    {
        var signal = SyntheticIq.Make(new SyntheticSignal(kind, SnrDb: 15), Target, rate, 0.6, seed: 2);
        var d = new Demodulator(mode, rate, Target - signal.CenterHz);
        Run(d, signal, 32_768);
        Assert.InRange(d.SnrDb, 13, 17.5);

        var noise = SyntheticIq.Make(new SyntheticSignal(SyntheticKind.Noise), Target, rate, 0.6, seed: 3);
        d = new Demodulator(mode, rate, Target - noise.CenterHz);
        var audio = Run(d, noise, 32_768);
        Assert.True(d.SnrDb < 1.5, $"noise read as {d.SnrDb} dB");
        Assert.False(d.IsOpen);
        Assert.All(audio, a => Assert.Equal(0f, a));
    }

    [Fact]
    public void SquelchOpensForATransmissionAndClosesAfterIt()
    {
        const double Rate = 1_000_000;
        // Nothing for a second, a transmission (20 dB) for a second, then nothing again.
        var iq = Make(Rate, 3, t => t is >= 1 and < 2 ? 1 : 0, t => 2000 * Math.Sin(2 * Math.PI * 600 * t), snrDb: 20);
        var d = new Demodulator(ListenMode.Fm, Rate, Target - Center) { SquelchDb = 8 };
        var states = Blocks(iq, 50_000).Select(b => (Audio: d.Process(b), d.IsOpen)).ToList();   // 50 ms each
        Assert.All(states.Take(20), s => Assert.False(s.IsOpen));
        Assert.All(states.Take(20), s => Assert.All(s.Audio, a => Assert.Equal(0f, a)));
        Assert.True(states[21].IsOpen, "opens within 100 ms");
        Assert.All(states.Skip(21).Take(19), s => Assert.True(s.IsOpen));
        Assert.Contains(states.Skip(21).Take(19), s => s.Audio.Any(a => Math.Abs(a) > 0.1));
        var closed = states.FindIndex(40, s => !s.IsOpen);
        Assert.InRange(closed, 41, 52);
        Assert.All(states.Skip(closed), s => Assert.False(s.IsOpen));
    }

    [Fact]
    public void RecorderKeepsOneFilePerTransmission()
    {
        var folder = Directory.CreateTempSubdirectory("smc-sdrrec-");
        try
        {
            var time = new DateTime(2026, 12, 4, 21, 5, 0);
            using var recorder = new TransmissionRecorder(folder.FullName, 153_890_000, () => time);
            var tone = Enumerable.Range(0, 800).Select(k => (float)(0.5 * Math.Sin(k * 0.3))).ToArray();   // 50 ms
            var silence = new float[800];
            void Feed(double seconds, bool open)
            {
                for (var k = 0; k < (int)Math.Round(seconds * 20); k++) recorder.Add(open ? tone : silence, open);
            }

            Feed(1, false);
            Assert.Null(recorder.Recording);
            Feed(1, true);
            Assert.NotNull(recorder.Recording);
            Feed(1, false);                       // a pause within the hang time
            Feed(1, true);
            Feed(3, false);                       // over: the file ends
            Assert.Null(recorder.Recording);
            var first = Assert.Single(recorder.Saved);
            Assert.Equal(Path.Combine(folder.FullName, "2026-12-04", "210500_153.89000.wav"), first);
            var bytes = File.ReadAllBytes(first);
            Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(bytes, 8, 4));
            Assert.Equal(16_000, BitConverter.ToInt32(bytes, 24));
            var dataBytes = BitConverter.ToInt32(bytes, 40);
            Assert.Equal(bytes.Length - 44, dataBytes);
            Assert.Equal(BitConverter.ToInt32(bytes, 4), 36 + dataBytes);
            // Two seconds of sound, the second of quiet between, and a quarter second after.
            Assert.Equal((int)(3.25 * 16_000) * 2, dataBytes);

            Feed(0.2, true);                      // a click: not kept
            Feed(3, false);
            Assert.Single(recorder.Saved);

            Feed(0.6, true);                      // the same second: a second file next to the first
            recorder.End();
            Assert.Equal(2, recorder.Saved.Count);
            Assert.EndsWith("210500_153.89000_2.wav", recorder.Saved[1]);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SimulatedSdrStreamsInRealTime()
    {
        var scanner = new SimulatedScanner("SDS200", () => TimeSpan.Zero);
        var sweep = new SweepSettings(88_000_000, 108_000_000, 25_000);
        var sdr = new SimulatedIqSource(scanner, sweep);
        var station = SimulatedSpectrumSource.BroadcastHz[0];
        var d = new Demodulator(ListenMode.WideFm, 1_000_000, IqSources.TuneBelowHz);
        var clock = Stopwatch.StartNew();
        var blocks = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var block in sdr.StreamAsync(station, sweep, cts.Token))
        {
            Assert.Equal(IqSources.CenterFor(station), block.CenterHz);
            Assert.Equal(50_000, block.Length);
            d.Process(block);
            if (++blocks == 12) break;
        }
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(0.5), $"took {clock.Elapsed}");
        Assert.True(d.IsOpen);
        Assert.True(d.SnrDb > 20, $"{d.SnrDb} dB");
    }

    [Fact]
    public void RecordingToolsStreamToTheirOutput()
    {
        var gains = new SweepSettings(0, 1, 1, LnaDb: 20, VgaDb: 31, Amp: true);
        Assert.Equal("-r - -f 153640000 -s 2000000 -l 16 -g 30 -a 1",
            ToolIqSource.Arguments(SweepTool.HackrfSweep, Center, 2_000_000, null, gains, "-"));
        Assert.Equal("-f 153640000 -s 1024000 -g 20 -",
            ToolIqSource.Arguments(SweepTool.RtlPower, Center, 1_024_000, null, gains, "-"));
    }

    private static CandidateRow Row(string modulation, double widthHz = 10_000, string classified = "")
    {
        var now = new DateTime(2026, 12, 4, 12, 0, 0);
        return new CandidateRow(new CandidateInfo(Target, Target, widthHz, -40, 20, now, now, 1, 1, 1, TimeSpan.Zero, true, "", "", modulation, "", "", CandidateStatus.New))
        {
            Classified = classified,
        };
    }

    [Fact]
    public void AutoModeFollowsWhatIsKnownOfTheSignal()
    {
        Assert.Equal(ListenMode.Am, SignalFinderViewModel.ModeFor("Auto", Row("AM")));
        Assert.Equal(ListenMode.WideFm, SignalFinderViewModel.ModeFor("Auto", Row("WFM")));
        Assert.Equal(ListenMode.WideFm, SignalFinderViewModel.ModeFor("Auto", Row("", widthHz: 180_000)));
        Assert.Equal(ListenMode.Fm, SignalFinderViewModel.ModeFor("Auto", Row("NFM")));
        Assert.Equal(ListenMode.Am, SignalFinderViewModel.ModeFor("Auto", Row("NFM", classified: "AM")));
        Assert.Equal(ListenMode.Fm, SignalFinderViewModel.ModeFor("Auto", Row("AM", classified: "Analog FM · CTCSS 100.0")));
        Assert.Equal(ListenMode.Am, SignalFinderViewModel.ModeFor("Auto", Row("AM", classified: "Nothing on the air")));
        Assert.Equal(ListenMode.Fm, SignalFinderViewModel.ModeFor("FM", Row("AM")));
        Assert.Equal(ListenMode.WideFm, SignalFinderViewModel.ModeFor("Wide FM", Row("NFM")));
    }
}
