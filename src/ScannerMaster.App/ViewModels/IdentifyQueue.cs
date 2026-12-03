using ScannerMaster.Sdr;

namespace ScannerMaster.App.ViewModels;

/// <summary>
/// Picks the found signals for a scanner to listen to one after another (Identify all): those not yet
/// identified, signals on the air right now first (the scanner hears them at once), then the busiest.
/// A signal where nothing was heard goes to the back and is tried again, up to <see cref="MaxAttempts"/> times.
/// </summary>
public sealed class IdentifyQueue(IReadOnlyCollection<long>? only = null)
{
    public const int MaxAttempts = 3;

    private readonly Dictionary<long, int> _attempts = [];
    private readonly HashSet<long>? _only = only is null ? null : [.. only];

    /// <summary>The signals listened to so far (each counted once).</summary>
    public int Tried => _attempts.Count;

    public int AttemptsAt(long hz) => _attempts.GetValueOrDefault(hz);

    /// <summary>A scanner heard something there: its tone, a digital signal, or the squelch opening.</summary>
    public static bool WasHeard(CandidateRow r) =>
        r.Tone.Length > 0 || r.Digital || r.Heard.StartsWith("Heard ", StringComparison.Ordinal);

    /// <summary>Whether a signal is one to identify at all (not counting what was already heard or tried).</summary>
    public bool Wants(CandidateRow r) =>
        r.Info.Status != CandidateStatus.Ignored
        && r.Info.BandwidthHz < 150_000                    // broadcast FM and TV: nothing for a scanner to tell
        && (_only is null ? r.Info.Status == CandidateStatus.New : _only.Contains(r.ChannelHz));

    /// <summary>The next signal to listen to, or null when there's none left.</summary>
    public CandidateRow? Next(IEnumerable<CandidateRow> rows) =>
        rows.Where(r => Wants(r) && !WasHeard(r) && AttemptsAt(r.ChannelHz) < MaxAttempts)
            .OrderBy(r => AttemptsAt(r.ChannelHz))
            .ThenByDescending(r => r.Info.IsOn)
            .ThenByDescending(r => r.Info.Duty)
            .ThenBy(r => r.ChannelHz)
            .FirstOrDefault();

    public void Attempted(CandidateRow r) => _attempts[r.ChannelHz] = AttemptsAt(r.ChannelHz) + 1;

    /// <summary>The wanted signals still waiting (not heard, tries left).</summary>
    public int Remaining(IEnumerable<CandidateRow> rows) =>
        rows.Count(r => Wants(r) && !WasHeard(r) && AttemptsAt(r.ChannelHz) < MaxAttempts);
}
