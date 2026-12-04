using ScannerMaster.Sdr;
using Uniden.Simulator;
using Xunit;

namespace Uniden.Tests;

public class SignalAlertsTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 12, 0, 0);

    private static CandidateInfo Signal(long hz, float snr = 30, int onVisits = 5, int visits = 10, bool isOn = true, DateTime? lastSeen = null,
        string band = "800 MHz", CandidateStatus status = CandidateStatus.New) =>
        new(hz, hz, 10_000, -60, snr, T0, lastSeen ?? T0, 1, onVisits, visits, TimeSpan.FromSeconds(onVisits), isOn, band, "", "NFM", "", "", status);

    [Fact]
    public void A_new_signal_alerts_once_when_it_passes_the_rules()
    {
        var alerts = new SignalAlerts { Rules = new AlertRules(MinSnrDb: 15, Bands: AlertRules.ParseBands("800 MHz; uhf")) };
        Assert.Empty(alerts.Check([Signal(851_062_500, onVisits: 2)], T0));          // seen too few times yet
        var first = Assert.Single(alerts.Check([Signal(851_062_500)], T0));
        Assert.Equal(AlertKind.New, first.Kind);
        Assert.Contains("851.0625 MHz", first.ToString());
        Assert.Empty(alerts.Check([Signal(851_062_500)], T0));                       // once only
        alerts.NewSweep();
        Assert.Empty(alerts.Check([Signal(851_062_500)], T0));                       // a new sweep doesn't repeat it
        Assert.Empty(alerts.Check([Signal(851_100_000, snr: 10)], T0));              // too weak
        Assert.Empty(alerts.Check([Signal(155_340_000, band: "VHF high")], T0));     // band not watched
        Assert.Single(alerts.Check([Signal(460_000_000, band: "UHF")], T0));
        Assert.Empty(alerts.Check([Signal(851_200_000, status: CandidateStatus.Known)], T0));
        Assert.Empty(alerts.Check([Signal(851_300_000, status: CandidateStatus.Ignored)], T0));
        alerts.Forget();
        Assert.Single(alerts.Check([Signal(851_062_500)], T0));
    }

    [Fact]
    public void A_continuous_signal_that_goes_quiet_alerts_and_again_when_back()
    {
        var alerts = new SignalAlerts { Rules = new AlertRules(NewSignals: false, GoneAfter: TimeSpan.FromMinutes(2)) };
        Assert.Empty(alerts.Check([Signal(851_012_500, onVisits: 100, visits: 100)], T0));
        // Off for a minute: not yet.
        Assert.Empty(alerts.Check([Signal(851_012_500, onVisits: 100, visits: 130, isOn: false)], T0.AddMinutes(1)));
        var gone = Assert.Single(alerts.Check([Signal(851_012_500, onVisits: 100, visits: 200, isOn: false)], T0.AddMinutes(2)));
        Assert.Equal(AlertKind.Gone, gone.Kind);
        Assert.Empty(alerts.Check([Signal(851_012_500, onVisits: 100, visits: 210, isOn: false)], T0.AddMinutes(3)));
        Assert.Equal(AlertKind.Back, Assert.Single(alerts.Check([Signal(851_012_500, onVisits: 101, visits: 211, lastSeen: T0.AddMinutes(4))], T0.AddMinutes(4))).Kind);
        // Signals that come and go never count as gone.
        Assert.Empty(alerts.Check([Signal(851_062_500, onVisits: 3, visits: 100, isOn: false)], T0.AddMinutes(10)));
    }

    [Fact]
    public void Alerts_in_one_batch_are_described_together()
    {
        List<SignalAlert> batch =
        [
            .. Enumerable.Range(0, 7).Select(i => new SignalAlert(AlertKind.New, Signal(851_000_000 + i * 12_500), T0)),
            new(AlertKind.Gone, Signal(851_012_500), T0),
        ];
        var (title, text) = SignalAlerts.Describe(batch);
        Assert.Equal("New signals found", title);
        Assert.Equal("7 new signals: 851.0000, 851.0125, 851.0250, 851.0375, 851.0500 and 2 more MHz. 1 gone quiet: 851.0125 MHz.", text);
    }

    [Fact]
    public void A_simulated_sweep_alerts_on_its_new_signals()
    {
        var t = TimeSpan.Zero;
        var source = new SimulatedSpectrumSource(new SimulatedScanner("SDS200", () => t));
        var sweep = new SweepSettings(849_000_000, 854_000_000, 5_000);
        var finder = new SignalFinder(sweep);
        var alerts = new SignalAlerts { Rules = new AlertRules(MinSnrDb: 20) };
        var raised = new List<SignalAlert>();
        for (; t < TimeSpan.FromSeconds(90); t += TimeSpan.FromMilliseconds(250))
        {
            foreach (var row in source.Sweep(sweep, T0 + t)) finder.Process(row);
            if (t.Milliseconds == 0) raised.AddRange(alerts.Check(finder.Snapshot(), T0 + t));
        }
        // The control channel and the voice channels alert once each; the weak birdie (about 16 dB) doesn't.
        Assert.Contains(raised, a => a.Signal.ChannelHz == 851_012_500);
        Assert.Equal(raised.Count, raised.Select(a => a.Signal.ChannelHz).Distinct().Count());
        Assert.DoesNotContain(raised, a => Math.Abs(a.Signal.MeasuredHz - SimulatedSpectrumSource.BirdieHz(sweep)) <= 5_000);
        Assert.All(raised, a => Assert.Equal(AlertKind.New, a.Kind));
    }
}
