namespace ScannerMaster.Sdr;

/// <summary>The part of a sweep shown on screen (zoomed in, or the whole range).</summary>
public readonly record struct FrequencyWindow(double StartHz, double StopHz)
{
    public double SpanHz => StopHz - StartHz;
    public double CenterHz => (StartHz + StopHz) / 2;

    public bool Contains(double hz) => hz >= StartHz && hz <= StopHz;

    public static FrequencyWindow Of(SpectrumGrid grid) => new(grid.StartHz, grid.StopHz);

    /// <summary>
    /// Keeps the window inside <paramref name="limit"/> and at least <paramref name="minSpanHz"/> wide,
    /// moving it rather than shrinking it where it can.
    /// </summary>
    public FrequencyWindow Within(FrequencyWindow limit, double minSpanHz)
    {
        var span = Math.Clamp(SpanHz, Math.Min(minSpanHz, limit.SpanHz), limit.SpanHz);
        var start = StartHz + (SpanHz - span) / 2;
        start = Math.Clamp(start, limit.StartHz, limit.StopHz - span);
        return new FrequencyWindow(start, start + span);
    }

    /// <summary>Zooms by <paramref name="factor"/> (below 1 zooms in) keeping <paramref name="atHz"/> at the same place on screen.</summary>
    public FrequencyWindow ZoomAt(double atHz, double factor, FrequencyWindow limit, double minSpanHz)
    {
        var span = Math.Clamp(SpanHz * factor, Math.Min(minSpanHz, limit.SpanHz), limit.SpanHz);
        var at = Math.Clamp(atHz, StartHz, StopHz);
        var fraction = SpanHz > 0 ? (at - StartHz) / SpanHz : 0.5;
        var start = at - fraction * span;
        return new FrequencyWindow(start, start + span).Within(limit, minSpanHz);
    }

    /// <summary>The window from <paramref name="aHz"/> to <paramref name="bHz"/> in either order.</summary>
    public static FrequencyWindow Between(double aHz, double bHz, FrequencyWindow limit, double minSpanHz) =>
        new FrequencyWindow(Math.Min(aHz, bHz), Math.Max(aHz, bHz)).Within(limit, minSpanHz);
}
