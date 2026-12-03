using Uniden.Protocol;

namespace Uniden.Session;

/// <summary>What a scanner made of one frequency while it was held there.</summary>
/// <param name="FrequencyHz">The frequency asked for.</param>
/// <param name="SubAudio">The tone, DCS code or NAC reported most often, if any.</param>
/// <param name="Modulation">The modulation the scanner showed (e.g. "NFM", "AM").</param>
/// <param name="Digital">The scanner decoded digital voice or data there (P25 status, or a NAC).</param>
/// <param name="HeardFor">How long the squelch was open.</param>
/// <param name="BestRssiDbm">Strongest signal while it was open.</param>
/// <param name="Snapshots">Status reports on the right frequency.</param>
/// <param name="ElsewhereHz">A frequency the scanner reported instead, when it never showed the one asked for.</param>
public sealed record ListenResult(
    long FrequencyHz,
    SubAudio? SubAudio,
    string? Modulation,
    bool Digital,
    TimeSpan HeardFor,
    int? BestRssiDbm,
    int Snapshots,
    long? ElsewhereHz)
{
    public bool Heard => HeardFor > TimeSpan.Zero;

    /// <summary>One line for the user, e.g. "Heard 12 s · CTCSS 156.7 · NFM · -61 dBm".</summary>
    public string Summary
    {
        get
        {
            if (Snapshots == 0)
                return ElsewhereHz is { } other
                    ? $"The scanner stayed on {other / 1e6:0.0000} MHz; it may not support tuning from the PC."
                    : "No status from the scanner.";
            var parts = new List<string> { Heard ? $"Heard {HeardFor.TotalSeconds:0} s" : "Nothing heard" };
            if (SubAudio is { } s) parts.Add(s.ToString());
            if (Digital) parts.Add(SubAudio?.Kind == SubAudioKind.Nac ? "P25" : "digital");
            if (!string.IsNullOrWhiteSpace(Modulation)) parts.Add(Modulation!);
            if (BestRssiDbm is { } r) parts.Add($"{r} dBm");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Collects what the scanner reports while held on one frequency: how long the squelch is open, the
/// sub-audio it detects, whether it decodes digital, and the signal strength. Status reports for another
/// frequency (the scanner hasn't moved yet, or can't be tuned) are left out.
/// </summary>
public sealed class ListenObserver(long frequencyHz, long toleranceHz = 3_000)
{
    private readonly Dictionary<SubAudio, int> _seen = [];
    private DateTimeOffset? _lastOpen;
    private TimeSpan _heard;
    private int _snapshots;
    private string? _modulation;
    private bool _digital;
    private int? _rssi;
    private long? _elsewhere;

    public long FrequencyHz => frequencyHz;

    public void Observe(ScannerInfo info)
    {
        if (info.FrequencyHz is not { } hz || Math.Abs(hz - frequencyHz) > toleranceHz)
        {
            if (info.FrequencyHz is { } other) _elsewhere = other;
            _lastOpen = null;
            return;
        }
        _snapshots++;
        if (!string.IsNullOrWhiteSpace(info.Modulation)) _modulation = info.Modulation!.Trim();
        var sub = info.DetectedSubAudio;
        if (sub is { } s) _seen[s] = _seen.GetValueOrDefault(s) + 1;
        if (sub?.Kind == SubAudioKind.Nac || info.P25Status is { Length: > 0 } p && !p.Equals("None", StringComparison.OrdinalIgnoreCase)) _digital = true;

        if (info.IsReceiving)
        {
            if (_lastOpen is { } last)
            {
                var gap = info.Received - last;
                if (gap > TimeSpan.Zero) _heard += gap < TimeSpan.FromSeconds(2) ? gap : TimeSpan.FromSeconds(2);
            }
            _lastOpen = info.Received;
            if (info.Rssi is { } r && (_rssi is null || r > _rssi)) _rssi = r;
        }
        else _lastOpen = null;
    }

    /// <summary>The same sub-audio reported at least this many times: enough to stop listening early.</summary>
    public bool Settled(int times = 3) => _seen.Values.Any(n => n >= times);

    public ListenResult Result => new(
        frequencyHz,
        _seen.Count == 0 ? null : _seen.MaxBy(kv => kv.Value).Key,
        _modulation,
        _digital,
        _heard,
        _rssi,
        _snapshots,
        _snapshots == 0 ? _elsewhere : null);
}

/// <summary>Holds a connected scanner on a frequency and listens to what it reports.</summary>
public static class FrequencyListener
{
    /// <summary>
    /// Sends QSH (see <see cref="UnidenCommands.QuickSearchHold"/>), then gathers status reports for up to
    /// <paramref name="duration"/>, stopping early once the same tone or NAC has been seen several times.
    /// The scanner is left holding on the frequency so the user can carry on listening.
    /// Throws <see cref="ScannerCommandException"/> if the scanner refuses QSH.
    /// </summary>
    /// <param name="modulation">Sent only to bridged (non-SDS) scanners; null for an SDS.</param>
    public static async Task<ListenResult> ListenAsync(ScannerSession session, long hz, string? modulation, TimeSpan duration,
        IProgress<ListenResult>? progress = null, CancellationToken ct = default)
    {
        var observer = new ListenObserver(hz);
        var lastReport = DateTimeOffset.MinValue;
        void OnStatus(ScannerInfo info)
        {
            lock (observer)
            {
                observer.Observe(info);
                lastReport = info.Received;
            }
        }

        await session.QueryPlainAsync(UnidenCommands.QuickSearchHold(hz, modulation), ct).ConfigureAwait(false);
        var start = DateTimeOffset.UtcNow;
        session.StatusReceived += OnStatus;
        try
        {
            while (DateTimeOffset.UtcNow - start < duration)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                // Without status pushes (or when they stall), ask.
                if (DateTimeOffset.UtcNow - lastReport > TimeSpan.FromSeconds(1)) await session.GetScannerInfoAsync(ct).ConfigureAwait(false);
                ListenResult now;
                bool settled;
                lock (observer)
                {
                    now = observer.Result;
                    settled = observer.Settled();
                }
                progress?.Report(now);
                if (settled && DateTimeOffset.UtcNow - start > TimeSpan.FromSeconds(3)) break;
            }
        }
        finally
        {
            session.StatusReceived -= OnStatus;
        }
        lock (observer) return observer.Result;
    }
}
