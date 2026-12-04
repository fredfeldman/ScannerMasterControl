namespace ScannerMaster.Sdr;

/// <summary>What a signal that's on almost all the time probably is.</summary>
public enum ContinuousKind
{
    /// <summary>Not on all the time (or not watched long enough to tell).</summary>
    None,
    /// <summary>Steady, narrow (6-30 kHz) and in a land-mobile band: probably a trunked system's control channel.</summary>
    ControlChannel,
    /// <summary>On all the time but not clearly a control channel: a data link, paging, telemetry or a repeater carrier.</summary>
    Data,
    /// <summary>Narrower than a voice channel: a birdie from the receiver or an unmodulated carrier.</summary>
    Carrier,
    /// <summary>A broadcast that never stops: FM or TV, weather radio.</summary>
    Broadcast,
}

/// <summary>Sorts out signals that are on almost all the time.</summary>
public static class ContinuousSignals
{
    /// <summary>Visits needed before a signal can count as continuous.</summary>
    public const int MinVisits = 10;

    /// <summary>Share of visits it must be on for.</summary>
    public const double MinDuty = 0.9;

    /// <summary>Spread (standard deviation) of its level, in dB, up to which it counts as steady.</summary>
    public const float SteadyDb = 3;

    // Services that are on all the time anyway, or where trunking isn't used.
    private static readonly string[] BroadcastServices = ["FM broadcast", "Weather", "TV"];
    private static readonly string[] NotTrunked = ["Aviation", "Military aviation", "CB", "Amateur", "Marine", "FRS/GMRS"];

    public static bool IsContinuous(CandidateInfo c) => c.Visits >= MinVisits && c.Duty >= MinDuty;

    /// <summary>
    /// What a continuous signal probably is, from its width, how steady its level is, and the band it's in.
    /// <paramref name="binHz"/> is the sweep's bin width (a signal no wider than about one bin is a carrier).
    /// </summary>
    public static ContinuousKind Classify(CandidateInfo c, double binHz)
    {
        if (!IsContinuous(c)) return ContinuousKind.None;
        if (c.BandwidthHz >= 150_000 || BroadcastServices.Any(s => c.Service.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
            return ContinuousKind.Broadcast;
        if (c.BandwidthHz < Math.Max(1.5 * binHz, 4_000)) return ContinuousKind.Carrier;
        var steady = c.LevelSpreadDb < 0 || c.LevelSpreadDb <= SteadyDb;   // unknown (older saved sweeps): don't hold it against it
        var landMobile = c.ChannelHz >= 136_000_000 && !NotTrunked.Any(s => c.Service.StartsWith(s, StringComparison.OrdinalIgnoreCase));
        return steady && landMobile && c.BandwidthHz <= 30_000 ? ContinuousKind.ControlChannel : ContinuousKind.Data;
    }

    /// <summary>The hint shown for each kind, or null for <see cref="ContinuousKind.None"/>.</summary>
    public static string? Hint(ContinuousKind kind) => kind switch
    {
        ContinuousKind.ControlChannel => "Continuous and steady: likely a trunking control channel",
        ContinuousKind.Data => "Continuous: data, paging or a repeater carrier?",
        ContinuousKind.Carrier => "Continuous and very narrow: a birdie or a carrier?",
        ContinuousKind.Broadcast => "Continuous broadcast",
        _ => null,
    };

    /// <summary>How far from a control channel its voice channels are looked for: wider in the higher bands.</summary>
    public static long SystemSpanHz(long hz) => hz < 300_000_000 ? 1_000_000 : hz < 600_000_000 ? 2_000_000 : 5_000_000;

    /// <summary>
    /// Groups likely control channels with the signals that come and go near them (same band, within
    /// <see cref="SystemSpanHz"/>) into possible trunked systems, numbered by frequency. Control channels of
    /// the same band within that span of each other go in one system (alternate or neighbouring sites).
    /// Each other signal goes with its nearest system.
    /// </summary>
    public static IReadOnlyList<TrunkedSystem> FindSystems(IReadOnlyList<CandidateInfo> signals, double binHz)
    {
        var controls = signals.Where(c => Classify(c, binHz) == ContinuousKind.ControlChannel && c.Status != CandidateStatus.Ignored)
            .OrderBy(c => c.ChannelHz).ToList();
        var groups = new List<List<CandidateInfo>>();
        foreach (var c in controls)
        {
            if (groups.Count > 0 && groups[^1][^1] is var last && last.Band == c.Band && c.ChannelHz - last.ChannelHz <= SystemSpanHz(c.ChannelHz))
                groups[^1].Add(c);
            else groups.Add([c]);
        }
        var voices = groups.Select(_ => new List<long>()).ToList();
        foreach (var s in signals)
        {
            if (IsContinuous(s) || s.Status == CandidateStatus.Ignored || s.BandwidthHz > 30_000) continue;
            var best = -1;
            long bestDistance = long.MaxValue;
            for (var g = 0; g < groups.Count; g++)
            {
                if (groups[g][0].Band != s.Band) continue;
                var distance = groups[g].Min(c => Math.Abs(c.ChannelHz - s.ChannelHz));
                if (distance <= SystemSpanHz(s.ChannelHz) && distance < bestDistance) (best, bestDistance) = (g, distance);
            }
            if (best >= 0) voices[best].Add(s.ChannelHz);
        }
        return groups.Select((g, i) => new TrunkedSystem(i + 1, g[0].Band, [.. g.Select(c => c.ChannelHz)], [.. voices[i].Order()])).ToList();
    }
}

/// <summary>A possible trunked system: its likely control channel(s) and the signals that come and go near them.</summary>
public sealed record TrunkedSystem(int Number, string Band, IReadOnlyList<long> ControlHz, IReadOnlyList<long> VoiceHz)
{
    public string Name => $"System {Number}";

    public bool Contains(long hz) => ControlHz.Contains(hz) || VoiceHz.Contains(hz);

    /// <summary>"System 1 (800 MHz): control 851.0125, 3 other channels".</summary>
    public string Describe() =>
        $"{Name} ({Band}): control {string.Join(", ", ControlHz.Select(Mhz))}" +
        (VoiceHz.Count == 0 ? ", no other channels yet" : $", {VoiceHz.Count} other channel{(VoiceHz.Count == 1 ? "" : "s")}");

    public static string Mhz(long hz) => (hz / 1e6).ToString("0.0000###", System.Globalization.CultureInfo.InvariantCulture);

    public override string ToString() => $"{Name}: {string.Join(", ", ControlHz.Select(Mhz))}";
}
