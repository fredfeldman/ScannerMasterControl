using System.Xml.Linq;
using ScannerMaster.Sdr;
using Uniden.Simulator;
using Xunit;

namespace Uniden.Tests;

public class SweepReportTests
{
    private static readonly DateTime T0 = new(2026, 12, 3, 12, 0, 0);

    private static (SignalFinder Finder, SweepSettings Sweep) Simulated(int seconds)
    {
        var t = TimeSpan.Zero;
        var source = new SimulatedSpectrumSource(new SimulatedScanner("SDS200", () => t));
        var sweep = new SweepSettings(849_000_000, 854_000_000, 5_000);
        var finder = new SignalFinder(sweep);
        for (; t < TimeSpan.FromSeconds(seconds); t += TimeSpan.FromMilliseconds(250))
            foreach (var row in source.Sweep(sweep, T0 + t)) finder.Process(row);
        return (finder, sweep);
    }

    private static SweepReportData Data(SignalFinder f, SweepSettings s, bool spectrum)
    {
        var signals = f.Snapshot().Select(c => new ReportSignal(c, Name: c.ChannelHz == 851_012_500 ? "Site <A> & \"control\"" : "")).ToList();
        return new SweepReportData("Sweep of 849-854 MHz", T0, T0.AddSeconds(90), "Simulated", s.StartHz, s.StopHz, s.BinHz, "United States",
            f.FirstRowTime!.Value, f.LastRowTime!.Value, signals)
        {
            Spectrum = spectrum ? new ReportSpectrum(f.Grid.StartHz, f.Grid.BinHz, f.Grid.Average, f.Grid.MaxHold) : null,
            Systems = ContinuousSignals.FindSystems(f.Snapshot(), s.BinHz),
            ComparisonSummary = "Against 2026-12-02 12:00: 1 new, 0 gone",
            RunLog = ["12:00-12:01 run 1: 4 signals"],
            Generated = T0.AddMinutes(2),
        };
    }

    [Fact]
    public void A_report_is_a_complete_page_with_every_section()
    {
        var (f, s) = Simulated(90);
        var html = SweepReport.ToHtml(Data(f, s, spectrum: true));

        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<title>Sweep of 849-854 MHz</title>", html);
        foreach (var section in new[] { "<h2>Spectrum</h2>", "<h2>Activity by hour</h2>", "<h2>Possible trunked systems</h2>",
                     "<h2>Compared with an earlier sweep</h2>", "<h2>Repeat runs</h2>", "<h2>Signals</h2>" })
            Assert.Contains(section, html);
        Assert.Contains("class=\"avg\"", html);
        Assert.Contains("class=\"max\"", html);
        Assert.Contains("System 1 (800 MHz): control 851.0125", html);
        // One table row per signal, with its activity bar.
        var rows = html.Split("<tr class=\"st-").Length - 1;
        Assert.Equal(f.Snapshot().Count, rows);
        Assert.Contains("<td class=\"f\">851.01250</td>", html);
        Assert.Contains("<svg class=\"act\"", html);
        // Self-contained: no scripts, no outside files.
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("http", html);
    }

    [Fact]
    public void Names_are_escaped_and_the_svg_is_well_formed()
    {
        var (f, s) = Simulated(30);
        var html = SweepReport.ToHtml(Data(f, s, spectrum: true));
        Assert.Contains("Site &lt;A&gt; &amp; &quot;control&quot;", html);
        Assert.DoesNotContain("Site <A>", html);
        // Every SVG parses as XML.
        var start = 0;
        while ((start = html.IndexOf("<svg", start, StringComparison.Ordinal)) >= 0)
        {
            var end = html.IndexOf("</svg>", start, StringComparison.Ordinal) + "</svg>".Length;
            XElement.Parse(html[start..end].Replace("&ndash;", "-"));
            start = end;
        }
    }

    [Fact]
    public void A_saved_sweep_without_a_spectrum_gets_a_signal_map()
    {
        var (f, s) = Simulated(30);
        var data = Data(f, s, spectrum: false) with { ComparisonSummary = "", RunLog = [] };
        var html = SweepReport.ToHtml(data);
        Assert.Contains("<h2>Signals found</h2>", html);
        Assert.DoesNotContain("class=\"avg\"", html);
        Assert.Equal(f.Snapshot().Count, html.Split("<line class=\"bar st-").Length - 1);
        Assert.DoesNotContain("<h2>Compared with an earlier sweep</h2>", html);
        Assert.DoesNotContain("<h2>Repeat runs</h2>", html);
    }

    [Fact]
    public void RadioReference_listings_get_their_own_column_only_when_there_are_some()
    {
        var (f, s) = Simulated(30);
        var data = Data(f, s, spectrum: false);
        Assert.DoesNotContain("<th>RadioReference</th>", SweepReport.ToHtml(data));
        var listed = data with { Signals = [.. data.Signals.Select((x, i) => i == 0 ? x with { Reference = "Sheriff Dispatch · FMN" } : x)] };
        var html = SweepReport.ToHtml(listed);
        Assert.Contains("<th>RadioReference</th>", html);
        Assert.Contains("<td>Sheriff Dispatch &#183; FMN</td>", html);
    }

    [Fact]
    public void What_the_SDR_heard_gets_its_own_column_only_when_there_is_some()
    {
        var (f, s) = Simulated(30);
        var data = Data(f, s, spectrum: false);
        Assert.DoesNotContain("<th>SDR heard</th>", SweepReport.ToHtml(data));
        var classified = data with { Signals = [.. data.Signals.Select((x, i) => i == 0 ? x with { Classified = "DMR repeater · colour code 1" } : x)] };
        var html = SweepReport.ToHtml(classified);
        Assert.Contains("<th>SDR heard</th>", html);
        Assert.Contains("<td>DMR repeater &#183; colour code 1</td>", html);
    }

    [Fact]
    public void Activity_by_hour_counts_transmissions_but_not_signals_on_all_the_time()
    {
        var watchedFrom = T0;
        var watchedTo = T0.AddHours(3);
        CandidateInfo Voice(long hz, params int[] minutes) =>
            new(hz, hz, 10_000, -60, 30, T0, T0, minutes.Length, minutes.Length, 100, TimeSpan.FromSeconds(10), false, "UHF", "", "NFM", "", "", CandidateStatus.New)
            {
                Periods = [.. minutes.Select(m => new OnPeriod(T0.AddMinutes(m), T0.AddMinutes(m).AddSeconds(10)))],
                Revisit = TimeSpan.FromSeconds(1),
            };
        var control = new CandidateInfo(460_000_000, 460_000_000, 10_000, -60, 30, T0, watchedTo, 1, 1000, 1000, TimeSpan.FromHours(3), true, "UHF", "", "NFM",
            "", "", CandidateStatus.New) { Periods = [new OnPeriod(T0, watchedTo)], Revisit = TimeSpan.FromSeconds(1) };
        var data = new SweepReportData("x", T0, watchedTo, "Simulated", 450_000_000, 470_000_000, 5_000, "United States", watchedFrom, watchedTo,
            [new(Voice(451_000_000, 5, 10, 70)), new(Voice(452_000_000, 130)), new(control)]);
        var html = SweepReport.ToHtml(data);
        Assert.Contains("<title>12:00 2 transmissions</title>", html);
        Assert.Contains("<title>13:00 1 transmission</title>", html);
        Assert.Contains("<title>14:00 1 transmission</title>", html);
        Assert.DoesNotContain("<title>15:00", html);   // not watched
    }
}
