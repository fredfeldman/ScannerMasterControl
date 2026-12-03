namespace ScannerMaster.Sdr;

/// <summary>Why the finder thinks the receiver is overloaded, for the warning shown to the user.</summary>
public sealed record OverloadWarning(string Reason)
{
    public string Message => $"Possible overload: {Reason}. Lower the gain (and turn the HackRF amp off) until this goes away; an overloaded receiver shows signals that aren't there.";
}

/// <summary>
/// Watches recent rows for the two signs of a receiver with too much gain: levels near the top of the
/// converter's range (clipping), and many strong narrow peaks packed close together (mixing products
/// of strong local signals). A warning starts when a quarter of the last rows show either sign, and
/// clears when fewer than one in ten do, so it doesn't flicker.
/// </summary>
public sealed class OverloadMonitor
{
    /// <summary>
    /// dB (relative to full scale) at or above which a bin counts as clipping. A full-scale tone reads about
    /// -6 dB after the Hann window in the app's own FFT; hackrf_sweep and rtl_power use similar scales [verify].
    /// </summary>
    public const float ClipDb = -10;

    /// <summary>Strong (20 dB above the floor) narrow peaks per MHz in one row that count as crowded.</summary>
    public const double CrowdedPerMHz = 8;

    private const int Window = 40;
    private readonly Queue<Sign> _recent = new();
    private int _clipped, _crowded;

    private enum Sign { None, Clipped, Crowded }

    public OverloadWarning? Warning { get; private set; }

    public void Observe(SpectrumRow row, IReadOnlyList<SignalFinder.Detection> detections, Func<double, float> floorAt)
    {
        var sign = Sign.None;
        foreach (var v in row.Db)
            if (v >= ClipDb)
            {
                sign = Sign.Clipped;
                break;
            }
        var spanMHz = (row.EndHz - row.StartHz) / 1e6;
        if (sign == Sign.None && spanMHz >= 0.5)
        {
            var strong = 0;
            foreach (var d in detections)
                if (d.BandwidthHz < 150_000 && floorAt(d.CenterHz) is var f && !float.IsNaN(f) && d.PeakDb - f >= 20) strong++;
            if (strong / spanMHz >= CrowdedPerMHz) sign = Sign.Crowded;
        }
        Add(sign);
        var flagged = _clipped + _crowded;
        if (_recent.Count < 8) return;   // too little to judge yet
        if (Warning is null && flagged * 4 >= _recent.Count)
            Warning = new OverloadWarning(_clipped >= _crowded
                ? "levels are at the top of the receiver's range"
                : "many strong signals are packed close together");
        else if (Warning is not null && flagged * 10 < _recent.Count)
            Warning = null;
    }

    private void Add(Sign sign)
    {
        _recent.Enqueue(sign);
        if (sign == Sign.Clipped) _clipped++;
        if (sign == Sign.Crowded) _crowded++;
        if (_recent.Count <= Window) return;
        var old = _recent.Dequeue();
        if (old == Sign.Clipped) _clipped--;
        if (old == Sign.Crowded) _crowded--;
    }
}
