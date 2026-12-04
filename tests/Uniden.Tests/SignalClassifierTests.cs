using ScannerMaster.Sdr;
using ScannerMaster.Sdr.Classify;
using Uniden.Simulator;
using Uniden.Protocol;
using Xunit;

namespace Uniden.Tests;

public class SignalClassifierTests
{
    private const long Target = 851_012_500;

    private static SignalClass Run(SyntheticSignal s, double rate = 1_000_000, int seed = 1) =>
        SignalClassifier.Classify(SyntheticIq.Make(s, Target, rate, seed: seed), Target);

    [Fact]
    public void P25ControlChannelWithItsNac()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.P25, Nac: 0x293, Duid: 7));
        Assert.Equal(SignalMode.P25, c.Mode);
        Assert.Equal("P25 control channel", c.Label);
        Assert.Equal(SubAudio.Nac(0x293), c.Tone);
        Assert.True(c.Digital);
        Assert.Equal(4, c.Levels);
        Assert.InRange(c.SymbolRate, 4780, 4820);
        Assert.InRange(c.DeviationHz, 1300, 2000);
    }

    [Fact]
    public void P25VoiceAtHackRfRateOffTuneAndWeak()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.P25, OffsetHz: 3200, SnrDb: 18, Nac: 0x1A5, Duid: 5), rate: 2_000_000, seed: 4);
        Assert.Equal("P25 voice", c.Label);
        Assert.Equal(SubAudio.Nac(0x1A5), c.Tone);
        Assert.InRange(c.OffsetHz, 2700, 3700);
        Assert.Contains("kHz off", c.Summary);
    }

    [Fact]
    public void DmrRepeaterWithItsColourCode()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Dmr, ColorCode: 7));
        Assert.Equal(SignalMode.Dmr, c.Mode);
        Assert.Equal("DMR repeater", c.Label);
        Assert.Equal("colour code 7", c.Note);
        Assert.Null(c.Tone);
    }

    [Fact]
    public void Nxdn48()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Nxdn48));
        Assert.Equal(SignalMode.Nxdn, c.Mode);
        Assert.Equal("NXDN48", c.Label);
        Assert.InRange(c.SymbolRate, 2380, 2420);
    }

    [Fact]
    public void TwoLevelFskControlChannel()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Fsk2, SymbolRate: 3600, DeviationHz: 2500));
        Assert.Equal(SignalMode.Fsk2, c.Mode);
        Assert.Contains("3600 baud", c.Label);
        Assert.Contains("Motorola", c.Label);
        Assert.Equal(2, c.Levels);
    }

    [Fact]
    public void FmVoiceWithCtcss()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.FmVoice, CtcssHz: 100.0));
        Assert.Equal(SignalMode.AnalogFm, c.Mode);
        Assert.Equal("Analog FM", c.Label);
        Assert.Equal(SubAudio.Ctcss(100.0), c.Tone);
        Assert.False(c.Digital);
    }

    [Fact]
    public void FmVoiceWithoutTone()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.FmVoice));
        Assert.Equal(SignalMode.AnalogFm, c.Mode);
        Assert.Null(c.Tone);
    }

    [Fact]
    public void QuietFmCarrierStillShowsItsTone()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.FmVoice, CtcssHz: 167.9, Speech: false));
        Assert.Equal("Analog FM (no speech heard)", c.Label);
        Assert.Equal(SubAudio.Ctcss(167.9), c.Tone);
    }

    [Fact]
    public void BareCarrier()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Carrier));
        Assert.Equal(SignalMode.Carrier, c.Mode);
        Assert.Null(c.Tone);
    }

    [Fact]
    public void AmVoice()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Am));
        Assert.Equal(SignalMode.Am, c.Mode);
    }

    [Fact]
    public void BroadcastFm()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.WideFm));
        Assert.Equal(SignalMode.WideFm, c.Mode);
        Assert.True(c.BandwidthHz > 60_000);
    }

    [Fact]
    public void NothingOnTheAir()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Noise));
        Assert.Equal(SignalMode.NothingHeard, c.Mode);
        Assert.Null(c.Digital);
        Assert.StartsWith("Nothing on the air", c.Summary);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(11)]
    public void SpeechIsNeverTakenForFsk(int seed)
    {
        Assert.Equal(SignalMode.AnalogFm, Run(new SyntheticSignal(SyntheticKind.FmVoice, CtcssHz: 123.0, SnrDb: 20), seed: seed).Mode);
        Assert.Equal(SignalMode.AnalogFm, Run(new SyntheticSignal(SyntheticKind.FmVoice, SnrDb: 35), seed: seed + 100).Mode);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void WeakP25StillReadsItsNac(int seed)
    {
        var c = Run(new SyntheticSignal(SyntheticKind.P25, OffsetHz: -1800, SnrDb: 14, Nac: 0xF7E), seed: seed);
        Assert.Equal("P25 control channel", c.Label);
        Assert.Equal(SubAudio.Nac(0xF7E), c.Tone);
    }

    [Fact]
    public async Task SimulatedSdrHearsWhatTheSimulatedSweepShows()
    {
        var t = TimeSpan.Zero;
        var scanner = new SimulatedScanner("SDS200", () => t);
        var sweep = new SweepSettings(88_000_000, 108_000_000, 25_000);
        var sdr = new SimulatedIqSource(scanner, sweep);
        var system = scanner.Lists.Where(l => l.Monitor).SelectMany(l => l.Systems).First(x => x.IsTrunked);

        var control = await sdr.CaptureAsync(system.SiteFrequencyHz, sweep, CancellationToken.None);
        Assert.Equal(IqSources.CenterFor(system.SiteFrequencyHz), control.CenterHz);
        var c = SignalClassifier.Classify(control, system.SiteFrequencyHz);
        Assert.Equal("P25 control channel", c.Label);
        Assert.Equal(SubAudio.Nac(SimulatedIqSource.NacFor(system)), c.Tone);

        var broadcast = await sdr.CaptureAsync(SimulatedSpectrumSource.BroadcastHz[0], sweep, CancellationToken.None);
        Assert.Equal(SignalMode.WideFm, SignalClassifier.Classify(broadcast, SimulatedSpectrumSource.BroadcastHz[0]).Mode);
        var birdie = SimulatedSpectrumSource.BirdieHz(sweep);
        Assert.Equal(SignalMode.Carrier, SignalClassifier.Classify(await sdr.CaptureAsync(birdie, sweep, CancellationToken.None), birdie).Mode);
        Assert.Equal(SyntheticKind.Noise, sdr.SignalAt(99_900_000).Kind);
    }

    [Fact]
    public void RecordingToolsAreAskedForTheRightSamples()
    {
        var gains = new SweepSettings(0, 1, 1, LnaDb: 20, VgaDb: 31, Amp: true);
        Assert.Equal("-r \"x.bin\" -f 850762500 -s 2000000 -n 3200000 -l 16 -g 30 -a 1",
            ToolIqSource.Arguments(SweepTool.HackrfSweep, IqSources.CenterFor(Target), 2_000_000, 3_200_000, gains, "x.bin"));
        Assert.Equal("-f 850762500 -s 1024000 -n 1638400 -g 20 \"x.bin\"",
            ToolIqSource.Arguments(SweepTool.RtlPower, IqSources.CenterFor(Target), 1_024_000, 1_638_400, gains, "x.bin"));
    }

    [Fact]
    public void DmrRadioOnOnlyPartOfTheTime()
    {
        var c = Run(new SyntheticSignal(SyntheticKind.Dmr, ColorCode: 3, OnFraction: 0.5));
        Assert.Equal(SignalMode.Dmr, c.Mode);
        Assert.Equal("colour code 3", c.Note);
    }
}
