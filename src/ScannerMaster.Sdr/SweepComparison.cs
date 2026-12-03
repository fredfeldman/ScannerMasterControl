using System.Globalization;

namespace ScannerMaster.Sdr;

public enum ChangeKind { Same, New, Gone, Changed, NotCovered }

/// <summary>A signal as one side of a comparison: what the finder measured plus its tone, if known.</summary>
public sealed record ComparedSignal(CandidateInfo Info, string Tone = "");

/// <summary>How one signal differs between an earlier sweep and this one.</summary>
public sealed record SignalChange(ChangeKind Kind, long ChannelHz, ComparedSignal? Before, ComparedSignal? After, string Note)
{
    /// <summary>For the grid: "New", "Gone", "Busier: 10 % → 45 %", or "" when nothing changed.</summary>
    public string Label => Kind switch
    {
        ChangeKind.New => "New",
        ChangeKind.Gone => "Gone",
        ChangeKind.Changed => Note,
        ChangeKind.NotCovered => "Outside the other sweep",
        _ => "",
    };
}

/// <summary>A comparison's changes (by frequency) and how many of each.</summary>
public sealed record SweepComparisonResult(IReadOnlyList<SignalChange> Changes)
{
    public int Count(ChangeKind kind) => Changes.Count(c => c.Kind == kind);

    public string Summary => $"{Count(ChangeKind.New)} new, {Count(ChangeKind.Gone)} gone, {Count(ChangeKind.Changed)} changed, {Count(ChangeKind.Same)} the same";
}

/// <summary>
/// Compares the signals of two sweeps over the range both covered: which are new, which are gone, and
/// which changed. Levels are compared by SNR (gain and receivers differ between sweeps, the noise floor
/// moves with them), busyness only when both sweeps visited the signal enough to tell, and tones when
/// both have one.
/// </summary>
public static class SweepComparison
{
    /// <summary>SNR change that counts as stronger or weaker.</summary>
    public const double LevelDb = 6;

    /// <summary>Visits each side needs before its busyness is compared.</summary>
    public const int MinVisits = 10;

    public static SweepComparisonResult Compare(
        IReadOnlyList<ComparedSignal> before, (long StartHz, long StopHz, double BinHz) beforeRange,
        IReadOnlyList<ComparedSignal> after, (long StartHz, long StopHz, double BinHz) afterRange)
    {
        var lo = Math.Max(beforeRange.StartHz, afterRange.StartHz);
        var hi = Math.Min(beforeRange.StopHz, afterRange.StopHz);
        var tolerance = Math.Max(3_000, Math.Max(beforeRange.BinHz, afterRange.BinHz));
        bool Covered(long hz) => hz >= lo && hz <= hi;

        // Pair the closest signals first, each used once.
        var pairs = new List<(int B, int A, long Distance)>();
        for (var b = 0; b < before.Count; b++)
            for (var a = 0; a < after.Count; a++)
            {
                var d = Math.Abs(before[b].Info.ChannelHz - after[a].Info.ChannelHz);
                if (d <= tolerance) pairs.Add((b, a, d));
            }
        var usedB = new bool[before.Count];
        var usedA = new bool[after.Count];
        var changes = new List<SignalChange>();
        foreach (var (b, a, _) in pairs.OrderBy(p => p.Distance))
        {
            if (usedB[b] || usedA[a]) continue;
            usedB[b] = usedA[a] = true;
            var note = Differences(before[b], after[a]);
            changes.Add(new SignalChange(note.Length > 0 ? ChangeKind.Changed : ChangeKind.Same, after[a].Info.ChannelHz, before[b], after[a], note));
        }
        for (var a = 0; a < after.Count; a++)
            if (!usedA[a])
                changes.Add(new SignalChange(Covered(after[a].Info.ChannelHz) ? ChangeKind.New : ChangeKind.NotCovered, after[a].Info.ChannelHz, null, after[a], ""));
        for (var b = 0; b < before.Count; b++)
            if (!usedB[b] && Covered(before[b].Info.ChannelHz))
                changes.Add(new SignalChange(ChangeKind.Gone, before[b].Info.ChannelHz, before[b], null, ""));
        return new SweepComparisonResult([.. changes.OrderBy(c => c.ChannelHz)]);
    }

    /// <summary>What changed, as a short note ("Busier: 10 % → 45 %; 8 dB stronger"), or "".</summary>
    public static string Differences(ComparedSignal before, ComparedSignal after)
    {
        var notes = new List<string>();
        var (b, a) = (before.Info, after.Info);
        if (b.Visits >= MinVisits && a.Visits >= MinVisits)
        {
            var (db, da) = (b.Duty, a.Duty);
            var change = da - db;
            if (Math.Abs(change) >= 0.2 && (Math.Max(da, db) >= 2 * Math.Min(da, db)))
                notes.Add($"{(change > 0 ? "Busier" : "Quieter")}: {db.ToString("P0", CultureInfo.CurrentCulture)} → {da.ToString("P0", CultureInfo.CurrentCulture)}");
        }
        var snr = a.SnrDb - b.SnrDb;
        if (Math.Abs(snr) >= LevelDb) notes.Add($"{Math.Abs(snr):0} dB {(snr > 0 ? "stronger" : "weaker")}");
        if (before.Tone.Length > 0 && after.Tone.Length > 0 && !string.Equals(before.Tone, after.Tone, StringComparison.OrdinalIgnoreCase))
            notes.Add($"Tone {before.Tone} → {after.Tone}");
        if (notes.Count > 0 && char.IsLower(notes[0][0])) notes[0] = char.ToUpper(notes[0][0], CultureInfo.CurrentCulture) + notes[0][1..];
        return string.Join("; ", notes);
    }
}
