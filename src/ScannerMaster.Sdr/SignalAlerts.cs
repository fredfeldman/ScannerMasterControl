using System.Globalization;

namespace ScannerMaster.Sdr;

/// <summary>What is worth an alert.</summary>
/// <param name="NewSignals">A new signal: not in the user's lists, not ignored.</param>
/// <param name="GoneSignals">A signal that was on all the time has gone quiet (a control channel or link down).</param>
/// <param name="MinSnrDb">Signals weaker than this are left out.</param>
/// <param name="Bands">Band names to watch (as the band plan names them, any case); empty for all.</param>
/// <param name="MinOnVisits">Times a signal must have been seen before it counts as new (drops one-off blips).</param>
/// <param name="GoneAfter">How long a continuous signal must be missing before it counts as gone.</param>
public sealed record AlertRules(bool NewSignals = true, bool GoneSignals = true, double MinSnrDb = 15, IReadOnlyList<string>? Bands = null,
    int MinOnVisits = 3, TimeSpan GoneAfter = default)
{
    public TimeSpan GoneAfterOrDefault => GoneAfter > TimeSpan.Zero ? GoneAfter : TimeSpan.FromMinutes(2);

    /// <summary>True when the signal is strong enough and in a watched band.</summary>
    public bool Watches(CandidateInfo c) =>
        c.SnrDb >= MinSnrDb && (Bands is not { Count: > 0 } bands || bands.Any(b => string.Equals(b.Trim(), c.Band, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Reads a band list typed as "800 MHz, UHF; VHF high".</summary>
    public static IReadOnlyList<string> ParseBands(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public enum AlertKind { New, Gone, Back }

public sealed record SignalAlert(AlertKind Kind, CandidateInfo Signal, DateTime Time)
{
    public string Mhz => (Signal.ChannelHz / 1e6).ToString("0.0000###", CultureInfo.InvariantCulture);

    public override string ToString() => Kind switch
    {
        AlertKind.New => $"{Time:HH:mm:ss} new: {Mhz} MHz ({Signal.Band}, SNR {Signal.SnrDb:0} dB)",
        AlertKind.Gone => $"{Time:HH:mm:ss} gone quiet: {Mhz} MHz ({Signal.Band}, last heard {Signal.LastSeen:HH:mm:ss})",
        _ => $"{Time:HH:mm:ss} back: {Mhz} MHz ({Signal.Band})",
    };
}

/// <summary>
/// Watches the finder's signals and raises each alert once: a new signal the first time it passes the rules
/// (remembered until <see cref="Forget"/>, so repeated sweeps of a band don't raise it again), and a
/// continuous signal when it has been missing for <see cref="AlertRules.GoneAfter"/>, then again when it
/// comes back.
/// </summary>
public sealed class SignalAlerts
{
    private readonly HashSet<long> _announced = [];
    private readonly HashSet<long> _continuous = [];
    private readonly HashSet<long> _gone = [];

    public AlertRules Rules { get; set; } = new();

    /// <summary>The alerts the latest signals call for. <paramref name="now"/> is the time of the latest row.</summary>
    public IReadOnlyList<SignalAlert> Check(IReadOnlyList<CandidateInfo> signals, DateTime now)
    {
        var alerts = new List<SignalAlert>();
        foreach (var c in signals)
        {
            if (Rules.NewSignals && c.Status == CandidateStatus.New && c.OnVisits >= Rules.MinOnVisits && Rules.Watches(c) && _announced.Add(c.ChannelHz))
                alerts.Add(new SignalAlert(AlertKind.New, c, now));

            if (c.Status == CandidateStatus.Ignored) continue;
            if (ContinuousSignals.IsContinuous(c)) _continuous.Add(c.ChannelHz);
            if (!_continuous.Contains(c.ChannelHz)) continue;
            var missing = !c.IsOn && now - c.LastSeen >= Rules.GoneAfterOrDefault;
            if (missing && _gone.Add(c.ChannelHz))
            {
                if (Rules.GoneSignals && Rules.Watches(c)) alerts.Add(new SignalAlert(AlertKind.Gone, c, now));
            }
            else if (c.IsOn && _gone.Remove(c.ChannelHz) && Rules.GoneSignals && Rules.Watches(c))
                alerts.Add(new SignalAlert(AlertKind.Back, c, now));
        }
        return alerts;
    }

    /// <summary>A new sweep: continuous signals are tracked afresh (what's new stays remembered).</summary>
    public void NewSweep()
    {
        _continuous.Clear();
        _gone.Clear();
    }

    /// <summary>Forgets which signals were already announced, so they can alert again.</summary>
    public void Forget()
    {
        _announced.Clear();
        NewSweep();
    }

    /// <summary>One line for a batch: "3 new signals: 851.0625, 851.1625, 851.2125 MHz".</summary>
    public static (string Title, string Text) Describe(IReadOnlyList<SignalAlert> alerts)
    {
        string List(IEnumerable<SignalAlert> a) =>
            string.Join(", ", a.Take(5).Select(x => x.Mhz)) + (a.Count() > 5 ? $" and {a.Count() - 5} more" : "") + " MHz";
        var parts = new List<string>();
        var news = alerts.Where(a => a.Kind == AlertKind.New).ToList();
        var gone = alerts.Where(a => a.Kind == AlertKind.Gone).ToList();
        var back = alerts.Where(a => a.Kind == AlertKind.Back).ToList();
        if (news.Count > 0) parts.Add($"{news.Count} new signal{(news.Count == 1 ? "" : "s")}: {List(news)}");
        if (gone.Count > 0) parts.Add($"{gone.Count} gone quiet: {List(gone)}");
        if (back.Count > 0) parts.Add($"{back.Count} back on the air: {List(back)}");
        var title = news.Count > 0 ? "New signals found" : gone.Count > 0 ? "A signal went quiet" : "A signal is back";
        return (title, string.Join(". ", parts) + ".");
    }
}
