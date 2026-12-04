using System.Globalization;
using System.Net;
using System.Text;

namespace ScannerMaster.Sdr;

/// <summary>One row of a report: the signal and what the user and the scanner added to it.</summary>
public sealed record ReportSignal(CandidateInfo Info, string Name = "", string Tone = "", string Heard = "", string System = "", string Change = "",
    bool Gone = false, string Reference = "", string Classified = "");

/// <summary>The spectrum to draw: the sweep grid's average and max hold, one value per bin (NaN where nothing was seen).</summary>
public sealed record ReportSpectrum(long StartHz, double BinHz, float[] Average, float[] MaxHold);

/// <summary>Everything a sweep report shows.</summary>
public sealed record SweepReportData(
    string Title,
    DateTime Started,
    DateTime? Ended,
    string Source,
    long StartHz,
    long StopHz,
    double BinHz,
    string BandPlan,
    DateTime WatchedFrom,
    DateTime WatchedTo,
    IReadOnlyList<ReportSignal> Signals)
{
    public ReportSpectrum? Spectrum { get; init; }
    public IReadOnlyList<TrunkedSystem> Systems { get; init; } = [];
    public string ComparisonSummary { get; init; } = "";
    public IReadOnlyList<string> RunLog { get; init; } = [];
    public string Program { get; init; } = "Scanner Master Control";
    public DateTime Generated { get; init; } = DateTime.Now;
}

/// <summary>
/// Writes a sweep as one self-contained HTML page (inline CSS and SVG, no scripts or outside files) to keep,
/// print or share: what was swept, the spectrum (or, for a saved sweep, a map of the signals found), activity
/// by hour, possible trunked systems, the comparison and repeat runs, and a table of the signals with when each was on.
/// </summary>
public static class SweepReport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string ToHtml(SweepReportData d)
    {
        var sb = new StringBuilder();
        var signals = d.Signals.OrderBy(s => s.Info.ChannelHz).ToList();
        var live = signals.Where(s => !s.Gone).ToList();
        sb.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n");
        sb.Append("<title>").Append(H(d.Title)).Append("</title>\n<style>\n").Append(Css).Append("</style>\n</head>\n<body>\n");

        sb.Append("<h1>").Append(H(d.Title)).Append("</h1>\n");
        sb.Append("<p class=\"sub\">").Append(H(Mhz(d.StartHz))).Append("&ndash;").Append(H(Mhz(d.StopHz))).Append(" MHz &middot; ")
            .Append(H(d.Started.ToString("yyyy-MM-dd HH:mm", Inv))).Append(" &middot; ").Append(H(d.Source)).Append("</p>\n");

        // Summary
        var watched = d.WatchedTo - d.WatchedFrom;
        sb.Append("<section class=\"cards\">\n");
        Card(sb, "Signals", live.Count.ToString(Inv));
        Card(sb, "New", live.Count(s => s.Info.Status == CandidateStatus.New).ToString(Inv));
        Card(sb, "In your lists", live.Count(s => s.Info.Status == CandidateStatus.Known).ToString(Inv));
        Card(sb, "On all the time", live.Count(s => ContinuousSignals.IsContinuous(s.Info)).ToString(Inv));
        Card(sb, "Watched", watched > TimeSpan.Zero ? Length(watched) : "&ndash;", raw: true);
        sb.Append("</section>\n");

        sb.Append("<table class=\"meta\">\n");
        Meta(sb, "Range", $"{Mhz(d.StartHz)} to {Mhz(d.StopHz)} MHz in {d.BinHz / 1000:0.###} kHz bins");
        Meta(sb, "Watched", watched > TimeSpan.Zero
            ? $"{d.WatchedFrom:yyyy-MM-dd HH:mm:ss} to {d.WatchedTo:yyyy-MM-dd HH:mm:ss}"
            : d.Started.ToString("yyyy-MM-dd HH:mm:ss", Inv));
        Meta(sb, "Source", d.Source);
        Meta(sb, "Band plan", d.BandPlan);
        sb.Append("</table>\n");

        // Spectrum or signal map
        sb.Append("<h2>").Append(d.Spectrum is null ? "Signals found" : "Spectrum").Append("</h2>\n");
        sb.Append(d.Spectrum is { } sp ? SpectrumSvg(d, sp, live) : SignalMapSvg(d, live));
        sb.Append("<p class=\"legend\">");
        if (d.Spectrum is not null)
            sb.Append("<span class=\"k avg\"></span>average <span class=\"k max\"></span>max hold &nbsp; ");
        sb.Append("<span class=\"k st-New\"></span>new <span class=\"k st-Known\"></span>in your lists <span class=\"k st-Ignored\"></span>ignored</p>\n");

        // Activity by hour
        if (ByHourSvg(d, live) is { } hours)
        {
            sb.Append("<h2>Activity by hour</h2>\n").Append(hours);
            sb.Append("<p class=\"legend\">Transmissions starting in each hour of the day, all signals together (not counting those on all the time). Hours not watched are left blank.</p>\n");
        }

        if (d.Systems.Count > 0)
        {
            sb.Append("<h2>Possible trunked systems</h2>\n<ul>\n");
            foreach (var s in d.Systems) sb.Append("<li>").Append(H(s.Describe())).Append("</li>\n");
            sb.Append("</ul>\n<p class=\"legend\">A likely control channel is on all the time, at a steady level, 6&ndash;30 kHz wide, in a land-mobile band; the other channels come and go near it. Confirm with a scanner.</p>\n");
        }

        if (d.ComparisonSummary.Length > 0)
            sb.Append("<h2>Compared with an earlier sweep</h2>\n<p>").Append(H(d.ComparisonSummary)).Append("</p>\n");

        if (d.RunLog.Count > 0)
        {
            sb.Append("<h2>Repeat runs</h2>\n<ul class=\"runs\">\n");
            foreach (var line in d.RunLog) sb.Append("<li>").Append(H(line)).Append("</li>\n");
            sb.Append("</ul>\n");
        }

        // Table
        var hasTone = signals.Any(s => s.Tone.Length > 0);
        var hasHeard = signals.Any(s => s.Heard.Length > 0);
        var hasSystem = signals.Any(s => s.System.Length > 0);
        var hasChange = signals.Any(s => s.Change.Length > 0);
        var hasReference = signals.Any(s => s.Reference.Length > 0);
        var hasClassified = signals.Any(s => s.Classified.Length > 0);
        sb.Append("<h2>Signals</h2>\n<table class=\"sig\">\n<thead><tr><th>MHz</th><th>Name</th>");
        if (hasReference) sb.Append("<th>RadioReference</th>");
        if (hasClassified) sb.Append("<th>SDR heard</th>");
        sb.Append("<th>Status</th>");
        if (hasChange) sb.Append("<th>Change</th>");
        if (hasSystem) sb.Append("<th>System</th>");
        sb.Append("<th>Band</th><th>Mode</th>");
        if (hasTone) sb.Append("<th>Tone</th>");
        sb.Append("<th class=\"n\">Width</th><th class=\"n\">Peak</th><th class=\"n\">SNR</th><th class=\"n\">Busy</th><th>When on</th><th class=\"n\">On for</th><th>Last seen</th>");
        if (hasHeard) sb.Append("<th>Scanner heard</th>");
        sb.Append("<th>Hint</th></tr></thead>\n<tbody>\n");
        foreach (var s in signals)
        {
            var c = s.Info;
            sb.Append("<tr class=\"st-").Append(c.Status).Append(s.Gone ? " gone" : "").Append("\">");
            sb.Append("<td class=\"f\">").Append(H((c.ChannelHz / 1e6).ToString("0.00000", Inv))).Append("</td>");
            sb.Append("<td>").Append(H(s.Name.Length > 0 ? s.Name : c.SuggestedName)).Append("</td>");
            if (hasReference) sb.Append("<td>").Append(H(s.Reference)).Append("</td>");
            if (hasClassified) sb.Append("<td>").Append(H(s.Classified)).Append("</td>");
            sb.Append("<td class=\"nw\"><span class=\"dot\"></span>").Append(H(c.Status.ToString())).Append("</td>");
            if (hasChange) sb.Append("<td>").Append(H(s.Change)).Append("</td>");
            if (hasSystem) sb.Append("<td class=\"nw\">").Append(H(s.System)).Append("</td>");
            sb.Append("<td class=\"nw\">").Append(H(c.Band)).Append("</td><td>").Append(H(c.Modulation)).Append("</td>");
            if (hasTone) sb.Append("<td>").Append(H(s.Tone)).Append("</td>");
            sb.Append("<td class=\"n\">").Append(H($"{c.BandwidthHz / 1000:0.#} kHz")).Append("</td>");
            sb.Append("<td class=\"n\">").Append(H(c.PeakDb.ToString("0", Inv))).Append("</td>");
            sb.Append("<td class=\"n\">").Append(H(c.SnrDb.ToString("0", Inv))).Append("</td>");
            sb.Append("<td class=\"n\">").Append(H($"{c.Duty * 100:0}%")).Append("</td>");
            sb.Append("<td>").Append(ActivitySvg(c, d.WatchedFrom, d.WatchedTo)).Append("</td>");
            sb.Append("<td class=\"n\">").Append(Length(c.OnTime)).Append("</td>");
            sb.Append("<td class=\"n\">").Append(H(c.LastSeen.ToString(c.LastSeen.Date == d.WatchedTo.Date ? "HH:mm:ss" : "yyyy-MM-dd HH:mm", Inv))).Append("</td>");
            if (hasHeard) sb.Append("<td>").Append(H(s.Heard)).Append("</td>");
            sb.Append("<td>").Append(H(c.Hint)).Append("</td></tr>\n");
        }
        sb.Append("</tbody>\n</table>\n");
        if (signals.Count == 0) sb.Append("<p>No signals.</p>\n");

        sb.Append("<footer>Made by ").Append(H(d.Program)).Append(" on ").Append(H(d.Generated.ToString("yyyy-MM-dd HH:mm", Inv)))
            .Append(". Levels are the receiver's dB, not calibrated. Times are local.</footer>\n</body>\n</html>\n");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ pieces

    private const int W = 1000, H0 = 260, Left = 44, Right = 24, Bottom = 24, Top = 22;
    private const int PlotRight = W - Right;

    private static string SpectrumSvg(SweepReportData d, ReportSpectrum sp, IReadOnlyList<ReportSignal> signals)
    {
        var cols = Math.Min(PlotRight - Left, sp.Average.Length);
        var avg = new float[cols];
        var max = new float[cols];
        for (var x = 0; x < cols; x++)
        {
            var a = (int)((long)x * sp.Average.Length / cols);
            var b = Math.Max(a + 1, (int)((long)(x + 1) * sp.Average.Length / cols));
            double sum = 0;
            var n = 0;
            var m = float.NaN;
            for (var i = a; i < b && i < sp.Average.Length; i++)
            {
                if (!float.IsNaN(sp.Average[i])) { sum += sp.Average[i]; n++; }
                if (i < sp.MaxHold.Length && !float.IsNaN(sp.MaxHold[i]) && (float.IsNaN(m) || sp.MaxHold[i] > m)) m = sp.MaxHold[i];
            }
            avg[x] = n > 0 ? (float)(sum / n) : float.NaN;
            max[x] = m;
        }
        var seen = avg.Concat(max).Where(v => !float.IsNaN(v)).OrderBy(v => v).ToList();
        if (seen.Count == 0) return SignalMapSvg(d, signals);
        var lo = Math.Floor((seen[(int)(seen.Count * 0.02)] - 5) / 10) * 10;
        var hi = Math.Ceiling((seen[^1] + 3) / 10) * 10;
        if (hi - lo < 20) hi = lo + 20;
        double Y(double db) => Top + (H0 - Top - Bottom) * (1 - (db - lo) / (hi - lo));
        double X(int col) => Left + (PlotRight - Left) * (col + 0.5) / cols;

        var sb = new StringBuilder();
        sb.Append(SvgOpen("Spectrum: average and max hold"));
        for (var db = lo; db <= hi; db += 10)
            sb.Append(Inv, $"<line class=\"grid\" x1=\"{Left}\" x2=\"{PlotRight}\" y1=\"{Y(db):0.#}\" y2=\"{Y(db):0.#}\"/><text class=\"ax\" x=\"{Left - 4}\" y=\"{Y(db) + 4:0.#}\" text-anchor=\"end\">{db:0}</text>");
        FrequencyAxis(sb, d.StartHz, d.StopHz);
        sb.Append(Polyline("max", max, X, Y));
        sb.Append(Polyline("avg", avg, X, Y));
        Marks(sb, d, signals);
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    /// <summary>For a saved sweep (no spectrum kept): a line per signal, as tall as its SNR.</summary>
    private static string SignalMapSvg(SweepReportData d, IReadOnlyList<ReportSignal> signals)
    {
        var sb = new StringBuilder();
        sb.Append(SvgOpen("Signals found, by frequency; height is the signal-to-noise ratio"));
        var top = Math.Max(20, Math.Ceiling(signals.Select(s => (double)s.Info.SnrDb).DefaultIfEmpty(20).Max() / 10) * 10);
        double Y(double snr) => Top + (H0 - Top - Bottom) * (1 - Math.Clamp(snr, 0, top) / top);
        for (var v = 0.0; v <= top; v += 10)
            sb.Append(Inv, $"<line class=\"grid\" x1=\"{Left}\" x2=\"{PlotRight}\" y1=\"{Y(v):0.#}\" y2=\"{Y(v):0.#}\"/><text class=\"ax\" x=\"{Left - 4}\" y=\"{Y(v) + 4:0.#}\" text-anchor=\"end\">{v:0}</text>");
        sb.Append(Inv, $"<text class=\"ax\" x=\"{Left + 6}\" y=\"{Top - 8}\">SNR dB</text>");
        FrequencyAxis(sb, d.StartHz, d.StopHz);
        foreach (var s in signals)
        {
            var x = XHz(d, s.Info.ChannelHz);
            sb.Append(Inv, $"<line class=\"bar st-{s.Info.Status}\" x1=\"{x:0.#}\" x2=\"{x:0.#}\" y1=\"{Y(0):0.#}\" y2=\"{Y(s.Info.SnrDb):0.#}\"><title>{H(Label(s))}</title></line>");
        }
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    private static double XHz(SweepReportData d, long hz) => Left + (PlotRight - Left) * (double)(hz - d.StartHz) / Math.Max(1, d.StopHz - d.StartHz);

    private static void Marks(StringBuilder sb, SweepReportData d, IReadOnlyList<ReportSignal> signals)
    {
        foreach (var s in signals)
        {
            var x = XHz(d, s.Info.ChannelHz);
            sb.Append(Inv, $"<rect class=\"mark st-{s.Info.Status}\" x=\"{x - 1.5:0.#}\" y=\"4\" width=\"3\" height=\"8\"><title>{H(Label(s))}</title></rect>");
        }
    }

    private static string Label(ReportSignal s) =>
        $"{s.Info.ChannelHz / 1e6:0.00000} MHz {(s.Name.Length > 0 ? s.Name : s.Info.SuggestedName)} ({s.Info.Status}, SNR {s.Info.SnrDb:0} dB, {s.Info.Duty:P0} busy)";

    private static void FrequencyAxis(StringBuilder sb, long startHz, long stopHz)
    {
        var span = Math.Max(1, stopHz - startHz);
        double[] steps = [1_000, 2_000, 5_000, 10_000, 25_000, 50_000, 100_000, 250_000, 500_000, 1e6, 2e6, 5e6, 10e6, 25e6, 50e6, 100e6, 250e6, 500e6, 1e9];
        var step = steps.FirstOrDefault(s => span / s <= 10, 1e9);
        var y = H0 - Bottom;
        sb.Append(Inv, $"<line class=\"axis\" x1=\"{Left}\" x2=\"{PlotRight}\" y1=\"{y}\" y2=\"{y}\"/>");
        for (var f = Math.Ceiling(startHz / step) * step; f <= stopHz; f += step)
        {
            var x = Left + (PlotRight - Left) * (f - startHz) / span;
            var label = (f / 1e6).ToString(step >= 1e6 ? "0" : step >= 100_000 ? "0.0" : step >= 10_000 ? "0.00" : "0.000", Inv);
            sb.Append(Inv, $"<line class=\"axis\" x1=\"{x:0.#}\" x2=\"{x:0.#}\" y1=\"{y}\" y2=\"{y + 4}\"/><text class=\"ax\" x=\"{x:0.#}\" y=\"{y + 16}\" text-anchor=\"middle\">{label}</text>");
        }
    }

    private static string Polyline(string cls, float[] values, Func<int, double> x, Func<double, double> y)
    {
        var sb = new StringBuilder();
        var open = false;
        for (var i = 0; i < values.Length; i++)
        {
            if (float.IsNaN(values[i]))
            {
                if (open) sb.Append("\"/>");
                open = false;
                continue;
            }
            if (!open) sb.Append("<polyline class=\"").Append(cls).Append("\" points=\"");
            else sb.Append(' ');
            sb.Append(Inv, $"{x(i):0.#},{y(values[i]):0.#}");
            open = true;
        }
        if (open) sb.Append("\"/>");
        return sb.ToString();
    }

    private static string? ByHourSvg(SweepReportData d, IReadOnlyList<ReportSignal> signals)
    {
        if (d.WatchedTo <= d.WatchedFrom) return null;
        var calls = new int[24];
        double[]? watched = null;
        foreach (var s in signals.Where(s => !ContinuousSignals.IsContinuous(s.Info)))
        {
            var minimum = s.Info.Revisit > TimeSpan.Zero ? s.Info.Revisit : TimeSpan.FromSeconds(1);
            var (busy, c) = ActivityProfile.ByHour(s.Info.Periods, d.WatchedFrom, d.WatchedTo, minimum);
            watched ??= busy;
            for (var i = 0; i < 24; i++) calls[i] += c[i];
        }
        watched ??= ActivityProfile.ByHour([], d.WatchedFrom, d.WatchedTo, TimeSpan.FromSeconds(1)).Busy;
        if (calls.Sum() == 0) return null;
        const int w = 1000, h = 150, left = 44, bottom = 22, right = 24;
        var top = Math.Max(1, calls.Max());
        var sb = new StringBuilder();
        sb.Append(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {w} {h}\" role=\"img\" aria-label=\"Transmissions starting in each hour of the day\">");
        var cell = (w - left - right) / 24.0;
        for (var hr = 0; hr < 24; hr++)
        {
            var x = left + hr * cell;
            if (!double.IsNaN(watched[hr]))
            {
                var bh = (h - bottom - 20) * calls[hr] / (double)top;
                sb.Append(Inv, $"<rect class=\"hour\" x=\"{x + 2:0.#}\" y=\"{h - bottom - bh:0.#}\" width=\"{cell - 4:0.#}\" height=\"{bh:0.#}\"><title>{hr:00}:00 {calls[hr]} transmission{(calls[hr] == 1 ? "" : "s")}</title></rect>");
                if (calls[hr] > 0)
                    sb.Append(Inv, $"<text class=\"ax\" x=\"{x + cell / 2:0.#}\" y=\"{h - bottom - bh - 3:0.#}\" text-anchor=\"middle\">{calls[hr]}</text>");
            }
            if (hr % 3 == 0)
                sb.Append(Inv, $"<text class=\"ax\" x=\"{x + cell / 2:0.#}\" y=\"{h - 6}\" text-anchor=\"middle\">{hr:00}</text>");
        }
        sb.Append(Inv, $"<line class=\"axis\" x1=\"{left}\" x2=\"{w - right}\" y1=\"{h - bottom}\" y2=\"{h - bottom}\"/>");
        sb.Append("</svg>\n");
        return sb.ToString();
    }

    /// <summary>A small bar of when the signal was on over the watched time.</summary>
    private static string ActivitySvg(CandidateInfo c, DateTime from, DateTime to)
    {
        const int cells = 120;
        if (to <= from || c.Periods.Count == 0) return "";
        var minimum = c.Revisit > TimeSpan.Zero ? c.Revisit : TimeSpan.FromSeconds(1);
        var line = ActivityProfile.Timeline(c.Periods, from, to, cells, minimum);
        var sb = new StringBuilder("<svg class=\"act\" viewBox=\"0 0 120 10\" preserveAspectRatio=\"none\" aria-hidden=\"true\"><rect class=\"bg\" width=\"120\" height=\"10\"/>");
        for (var i = 0; i < cells; i++)
        {
            if (line[i] <= 0) continue;
            var j = i;
            while (j + 1 < cells && line[j + 1] > 0) j++;
            sb.Append(Inv, $"<rect class=\"on\" x=\"{i}\" width=\"{j - i + 1}\" height=\"10\"/>");
            i = j;
        }
        return sb.Append("</svg>").ToString();
    }

    private static string SvgOpen(string label) =>
        string.Create(Inv, $"<svg class=\"chart\" viewBox=\"0 0 {W} {H0}\" role=\"img\" aria-label=\"{H(label)}\">");

    private static void Card(StringBuilder sb, string label, string value, bool raw = false) =>
        sb.Append("<div class=\"card\"><div class=\"v\">").Append(raw ? value : H(value)).Append("</div><div class=\"l\">").Append(H(label)).Append("</div></div>\n");

    private static void Meta(StringBuilder sb, string label, string value) =>
        sb.Append("<tr><th>").Append(H(label)).Append("</th><td>").Append(H(value)).Append("</td></tr>\n");

    private static string Mhz(long hz) => (hz / 1e6).ToString("0.###", Inv);

    private static string Length(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", Inv) : t.ToString(@"m\:ss", Inv);

    private static string H(string s) => WebUtility.HtmlEncode(s);

    private const string Css = """
        :root { --bg:#fff; --fg:#1d2330; --muted:#5b6475; --line:#d9dee7; --panel:#f5f7fa;
                --new:#1f9d55; --known:#2f6fd6; --ignored:#9aa3b2; --avg:#1f9d55; --max:#e07b12; --act:#2f6fd6; }
        @media (prefers-color-scheme: dark) {
          :root { --bg:#14181f; --fg:#e4e8ef; --muted:#9aa3b2; --line:#2c3340; --panel:#1c212b;
                  --new:#45c97a; --known:#6fa8ff; --ignored:#6b7383; --avg:#45c97a; --max:#f0a040; --act:#6fa8ff; }
        }
        body { margin: 24px auto; max-width: 1180px; padding: 0 16px; background: var(--bg); color: var(--fg);
               font: 14px/1.45 "Segoe UI", system-ui, sans-serif; }
        h1 { font-size: 22px; margin: 0; }
        h2 { font-size: 16px; margin: 26px 0 8px; }
        .sub, .legend, footer { color: var(--muted); }
        .legend { font-size: 12px; margin: 4px 0; }
        .cards { display: flex; gap: 10px; flex-wrap: wrap; margin: 16px 0; }
        .card { background: var(--panel); border: 1px solid var(--line); border-radius: 6px; padding: 8px 14px; min-width: 110px; }
        .card .v { font-size: 20px; font-weight: 600; font-variant-numeric: tabular-nums; }
        .card .l { color: var(--muted); font-size: 12px; }
        table { border-collapse: collapse; }
        .meta th { text-align: left; font-weight: 600; padding: 2px 14px 2px 0; color: var(--muted); }
        .meta td { padding: 2px 0; }
        .sig { width: 100%; font-size: 13px; }
        .sig th, .sig td { border-bottom: 1px solid var(--line); padding: 4px 8px 4px 0; text-align: left; vertical-align: middle; }
        .sig th { position: sticky; top: 0; background: var(--bg); font-weight: 600; }
        .sig .n { text-align: right; font-variant-numeric: tabular-nums; white-space: nowrap; }
        .sig .nw { white-space: nowrap; }
        .sig .f { font-weight: 600; font-variant-numeric: tabular-nums; }
        .sig tr.gone { color: var(--muted); font-style: italic; }
        .dot { display: inline-block; width: 8px; height: 8px; border-radius: 50%; margin-right: 6px; background: var(--ignored); }
        tr.st-New .dot { background: var(--new); } tr.st-Known .dot { background: var(--known); }
        svg.chart { width: 100%; height: auto; display: block; background: var(--panel); border: 1px solid var(--line); border-radius: 6px; }
        svg .grid { stroke: var(--line); stroke-width: 1; }
        svg .axis { stroke: var(--muted); stroke-width: 1; }
        svg .ax { fill: var(--muted); font-size: 11px; }
        svg .avg { fill: none; stroke: var(--avg); stroke-width: 1.2; }
        svg .max { fill: none; stroke: var(--max); stroke-width: 1; opacity: .8; }
        svg .bar { stroke-width: 2; }
        svg .hour { fill: var(--act); opacity: .85; }
        svg .st-New { stroke: var(--new); fill: var(--new); } svg .st-Known { stroke: var(--known); fill: var(--known); }
        svg .st-Ignored { stroke: var(--ignored); fill: var(--ignored); }
        svg.act { width: 130px; height: 10px; display: block; }
        svg.act .bg { fill: var(--line); } svg.act .on { fill: var(--act); }
        .k { display: inline-block; width: 12px; height: 3px; vertical-align: middle; margin: 0 4px 0 10px; }
        .k.avg { background: var(--avg); } .k.max { background: var(--max); }
        .k.st-New { background: var(--new); height: 10px; width: 3px; } .k.st-Known { background: var(--known); height: 10px; width: 3px; }
        .k.st-Ignored { background: var(--ignored); height: 10px; width: 3px; }
        .runs { font-variant-numeric: tabular-nums; }
        footer { margin: 28px 0 10px; font-size: 12px; }
        @media print { body { margin: 0; max-width: none; } .sig th { position: static; } }

        """;
}
