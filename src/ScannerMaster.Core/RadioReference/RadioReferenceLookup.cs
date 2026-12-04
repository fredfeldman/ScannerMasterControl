namespace ScannerMaster.Core.RadioReference;

/// <summary>The user's home area: their ZIP code's county, and its state.</summary>
public sealed record RrPlace(RrZip Zip, RrCounty County)
{
    public override string ToString() => $"{County.Name} County ({Zip.City} {Zip.Zip:00000})";
}

/// <summary>What RadioReference has on a found frequency.</summary>
/// <param name="Name">A short name for the scanner: the alpha tag, else the description.</param>
/// <param name="Department">The county category and subcategory ("Law Enforcement / Sheriff"), when known.</param>
/// <param name="Where">"county" or "state": where the match was found.</param>
/// <param name="Others">How many other listings share the frequency.</param>
public sealed record FrequencyMatch(long Hz, string Name, string Description, string Department, string Mode, string Tone, string Tags,
    string Where, bool Encrypted, int Others)
{
    /// <summary>One line for the grid: "Sheriff Dispatch · Law Enforcement / Sheriff · FMN · CTCSS 156.7 (+2 more)".</summary>
    public string Summary =>
        string.Join(" · ", new[] { Description.Length > 0 ? Description : Name, Department, Mode, Tone, Encrypted ? "encrypted" : "" }.Where(x => x.Length > 0)) +
        (Where == "state" ? " (elsewhere in the state)" : "") + (Others > 0 ? $" (+{Others} more)" : "");
}

/// <summary>A found trunked system matched to one RadioReference system and site.</summary>
/// <param name="SiteHz">All the site's frequencies, control channels first.</param>
/// <param name="Matched">How many of the found frequencies are the site's.</param>
public sealed record SystemMatch(RrSystemRef System, string TypeName, RrSite Site, IReadOnlyList<long> SiteHz, IReadOnlyList<long> ControlHz,
    int Matched, int Found)
{
    public string SiteName => Site.Description.Length > 0 ? Site.Description : $"Site {Site.Number}";

    public string Summary => $"{System.Name} ({TypeName}), {SiteName}: {Matched} of {Found} found frequencies are the site's {SiteHz.Count}";
}

/// <summary>A talkgroup ready for the card: its category, name, decimal id, audio type and function tag.</summary>
public sealed record TalkgroupInfo(string Category, string Name, int Decimal, string AudioType, int FunctionTag, bool Encrypted);

/// <summary>
/// Looks found signals up in the RadioReference database, through <see cref="RadioReferenceCache"/> so each thing
/// is asked once: frequency searches in the home county (then the state), and found trunked systems matched against
/// the sites of the systems in the county (then the state) by their frequencies.
/// </summary>
public sealed class RadioReferenceLookup(RadioReferenceClient client, RadioReferenceCache cache)
{
    private static readonly TimeSpan PlaceAge = TimeSpan.FromDays(30), SystemAge = TimeSpan.FromDays(14), SearchAge = TimeSpan.FromDays(14);

    /// <summary>Ignore the cache and ask again (the user's Refresh).</summary>
    public bool Refresh { get; set; }

    public RadioReferenceClient Client => client;

    /// <summary>Checks the login: the member's name and subscription end.</summary>
    public Task<RrUser> CheckLoginAsync(CancellationToken ct = default) => client.GetUserAsync(ct);

    /// <summary>The county (and its systems) for a ZIP code.</summary>
    public async Task<RrPlace> PlaceAsync(int zip, CancellationToken ct = default)
    {
        var z = await cache.GetAsync($"zip:{zip}", PlaceAge, () => client.GetZipAsync(zip, ct), Refresh).ConfigureAwait(false);
        if (z.Ctid <= 0) throw new RadioReferenceException("ZIP", $"RadioReference has no county for ZIP code {zip:00000}.");
        var county = await cache.GetAsync($"county:{z.Ctid}", PlaceAge, () => client.GetCountyAsync(z.Ctid, ct), Refresh).ConfigureAwait(false);
        return new RrPlace(z, county);
    }

    /// <summary>
    /// The best listing for <paramref name="hz"/>: in the county first, else anywhere in the state. With several, the one
    /// whose tone matches <paramref name="tone"/> wins. Null when RadioReference has none.
    /// </summary>
    public async Task<FrequencyMatch?> LookUpAsync(long hz, string tone, RrPlace place, bool searchState, CancellationToken ct = default)
    {
        var where = "county";
        var found = await cache.GetAsync($"cfreq:{place.County.Ctid}:{hz}", SearchAge, () => client.SearchCountyAsync(place.County.Ctid, hz, ct), Refresh)
            .ConfigureAwait(false);
        found = [.. found.Where(f => Math.Abs(f.OutputHz - hz) <= 1_500)];
        if (found.Count == 0 && searchState && place.Zip.Stid > 0)
        {
            where = "state";
            found = await cache.GetAsync($"sfreq:{place.Zip.Stid}:{hz}", SearchAge, () => client.SearchStateAsync(place.Zip.Stid, hz, ct), Refresh)
                .ConfigureAwait(false);
            found = [.. found.Where(f => Math.Abs(f.OutputHz - hz) <= 1_500)];
        }
        if (found.Count == 0) return null;

        var wantTone = FrequencyEntry.NormalizeTone(tone);
        var best = found
            .OrderByDescending(f => wantTone.Length > 0 && FrequencyEntry.NormalizeTone(f.Tone) == wantTone)
            .ThenByDescending(f => f.County == place.County.Ctid)
            .ThenBy(f => Math.Abs(f.OutputHz - hz))
            .First();
        var name = best.Alpha.Length > 0 ? best.Alpha : best.Description;
        var department = best.Subcategory > 0 && place.County.Subcategories.TryGetValue(best.Subcategory, out var d) ? d : "";
        return new FrequencyMatch(hz, Clip(name, 32), best.Description, department, best.Mode, FrequencyEntry.NormalizeTone(best.Tone),
            string.Join(", ", best.Tags.Select(t => t.Name).Where(t => t.Length > 0)), where, best.Encrypted > 0, found.Count - 1);
    }

    /// <summary>
    /// Finds the RadioReference system and site whose frequencies hold the found control channel(s), looking at the
    /// county's systems and then (with <paramref name="searchState"/>) the state's. Null when none matches.
    /// </summary>
    public async Task<SystemMatch?> MatchSystemAsync(IReadOnlyList<long> controlHz, IReadOnlyList<long> otherHz, RrPlace place, bool searchState,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (controlHz.Count == 0) return null;
        var best = await BestSiteAsync(place.County.Systems, controlHz, otherHz, progress, ct).ConfigureAwait(false);
        if (best is null && searchState && place.Zip.Stid > 0)
        {
            var state = await cache.GetAsync($"state:{place.Zip.Stid}", PlaceAge, () => client.GetStateAsync(place.Zip.Stid, ct), Refresh).ConfigureAwait(false);
            var known = place.County.Systems.Select(s => s.Sid).ToHashSet();
            best = await BestSiteAsync([.. state.Systems.Where(s => !known.Contains(s.Sid))], controlHz, otherHz, progress, ct).ConfigureAwait(false);
        }
        if (best is not { } b) return null;

        var types = await cache.GetAsync("types", PlaceAge, () => client.GetSystemTypesAsync(ct), Refresh).ConfigureAwait(false);
        var typeName = types.TryGetValue(b.System.Type, out var t) && t.Length > 0 ? t : $"type {b.System.Type}";
        var ordered = b.Site.Frequencies.OrderByDescending(f => f.IsControl).ThenBy(f => f.Lcn).ThenBy(f => f.Hz).Select(f => f.Hz).Distinct().ToList();
        var control = b.Site.Frequencies.Where(f => f.IsControl).Select(f => f.Hz).Distinct().ToList();
        return new SystemMatch(b.System, typeName, b.Site, ordered, control, b.Matched, controlHz.Count + otherHz.Count);
    }

    private readonly record struct Candidate(RrSystemRef System, RrSite Site, int Score, int Matched);

    private async Task<Candidate?> BestSiteAsync(IReadOnlyList<RrSystemRef> systems, IReadOnlyList<long> controlHz, IReadOnlyList<long> otherHz,
        IProgress<string>? progress, CancellationToken ct)
    {
        Candidate? best = null;
        var i = 0;
        foreach (var sys in systems)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report($"Checking {sys.Name} ({++i} of {systems.Count})");
            var sites = await SitesAsync(sys.Sid, ct).ConfigureAwait(false);
            foreach (var site in sites)
            {
                var controls = controlHz.Count(hz => site.Frequencies.Any(f => Near(f.Hz, hz)));
                if (controls == 0) continue;
                var others = otherHz.Count(hz => site.Frequencies.Any(f => Near(f.Hz, hz)));
                // A found control channel that the site lists as a control channel counts extra.
                var listedControl = controlHz.Count(hz => site.Frequencies.Any(f => f.IsControl && Near(f.Hz, hz)));
                var score = controls * 10 + listedControl * 5 + others;
                if (best is null || score > best.Value.Score) best = new Candidate(sys, site, score, controls + others);
            }
        }
        return best;
    }

    private static bool Near(long a, long b) => Math.Abs(a - b) <= 1_500;

    /// <summary>A system's sites (cached).</summary>
    public Task<IReadOnlyList<RrSite>> SitesAsync(int sid, CancellationToken ct = default) =>
        cache.GetAsync($"sites:{sid}", SystemAge, () => client.GetSitesAsync(sid, ct), Refresh);

    /// <summary>A system's talkgroups with category names, audio types and function tags for the card.</summary>
    public async Task<IReadOnlyList<TalkgroupInfo>> TalkgroupsAsync(int sid, CancellationToken ct = default)
    {
        var cats = await cache.GetAsync($"tgcats:{sid}", SystemAge, () => client.GetTalkgroupCategoriesAsync(sid, ct), Refresh).ConfigureAwait(false);
        var tgs = await cache.GetAsync($"tgs:{sid}", SystemAge, () => client.GetTalkgroupsAsync(sid, ct), Refresh).ConfigureAwait(false);
        return [.. tgs.Where(t => t.Decimal > 0).Select(t => new TalkgroupInfo(
            cats.TryGetValue(t.Category, out var c) && c.Length > 0 ? c : "Talkgroups",
            Clip(t.Alpha.Length > 0 ? t.Alpha : t.Description, 32),
            t.Decimal,
            AudioType(t.Mode),
            t.Tags.Select(x => FunctionTag(x.Id)).FirstOrDefault(x => x > 0),
            t.Encrypted >= 2 || t.Mode.Equals("E", StringComparison.OrdinalIgnoreCase)))];
    }

    public void SaveCache() => cache.Save();

    // ------------------------------------------------------------------ mapping to the scanner card

    /// <summary>The card's audio type for a talkgroup mode: ANALOG for "A", DIGITAL for "D", "E" and "T", else ALL.</summary>
    public static string AudioType(string rrMode) => rrMode.Trim().ToUpperInvariant() switch
    {
        "A" => "ANALOG",
        "D" or "E" or "T" => "DIGITAL",
        _ => "ALL",
    };

    /// <summary>
    /// Uniden function tags use RadioReference's tag numbers (1 Multi-Dispatch, 2 Law Dispatch, 3 Fire Dispatch, ...),
    /// so a known tag keeps its number; anything else is 0 (leave the card's own). [verify on a scanner]
    /// </summary>
    public static int FunctionTag(int rrTagId) => rrTagId is >= 1 and <= 37 ? rrTagId : 0;

    /// <summary>
    /// The favorites-file system type for a RadioReference type name: "P25Standard" for Project 25, "Motorola" for
    /// Motorola Type I/II systems; for others (EDACS, LTR, DMR, NXDN) a type already used on the card that names the
    /// same thing, else the RadioReference name for the user to correct.
    /// </summary>
    public static string CardType(string rrTypeName, IEnumerable<string> typesOnCard)
    {
        var t = rrTypeName.ToLowerInvariant();
        if (t.Contains("project 25") || t.Contains("p25")) return "P25Standard";
        if (t.Contains("motorola")) return "Motorola";
        string[] keys = t.Contains("edacs") ? ["edacs"] : t.Contains("ltr") ? ["ltr"] : t.Contains("nxdn") ? ["nxdn"]
            : t.Contains("dmr") || t.Contains("trbo") ? ["trbo", "dmr"] : [];
        foreach (var k in keys)
            if (typesOnCard.FirstOrDefault(x => x.Contains(k, StringComparison.OrdinalIgnoreCase)) is { } onCard) return onCard;
        return rrTypeName;
    }

    private static string Clip(string s, int max)
    {
        s = s.Trim().Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max].TrimEnd();
    }
}
