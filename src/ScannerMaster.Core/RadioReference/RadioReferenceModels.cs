namespace ScannerMaster.Core.RadioReference;

// What the RadioReference database returns, cut down to what this program uses. Frequencies are in Hz.

/// <summary>The member's subscription (getUserData).</summary>
public sealed record RrUser(string Username, string SubscriptionEnds);

/// <summary>A United States ZIP code's county (ctid), state (stid), city and location.</summary>
public sealed record RrZip(int Zip, int Ctid, int Stid, string City, double Lat, double Lon);

/// <summary>A RadioReference function tag ("Law Dispatch", "Fire-Tac", ...).</summary>
public sealed record RrTag(int Id, string Name);

/// <summary>A trunked system as a county or state lists it.</summary>
public sealed record RrSystemRef(int Sid, string Name, int Type, string City);

/// <summary>A county: its name, frequency subcategory names ("Law Enforcement / Sheriff") by id, and its trunked systems.</summary>
public sealed record RrCounty(int Ctid, string Name, int Stid, IReadOnlyDictionary<int, string> Subcategories, IReadOnlyList<RrSystemRef> Systems);

/// <summary>A state and its statewide trunked systems.</summary>
public sealed record RrState(int Stid, string Name, IReadOnlyList<RrSystemRef> Systems);

/// <summary>A conventional frequency in the database. <see cref="Encrypted"/>: 0 none, 1 mixed, 2 fully encrypted.</summary>
public sealed record RrFrequency(long OutputHz, long InputHz, string Callsign, string Description, string Alpha, string Tone, string Mode,
    string Class, IReadOnlyList<RrTag> Tags, int Subcategory, int Agency, int County, int Encrypted);

/// <summary>A trunked system's details.</summary>
public sealed record RrSystem(int Sid, string Name, int Type, int Flavor, int Voice, string City, IReadOnlyList<string> SystemIds);

/// <summary>One frequency of a site. <see cref="Use"/> is "d" (dedicated control), "a" (alternate control) or "".</summary>
public sealed record RrSiteFreq(int Lcn, long Hz, string Use)
{
    public bool IsControl => Use.Contains('d', StringComparison.OrdinalIgnoreCase) || Use.Contains('a', StringComparison.OrdinalIgnoreCase);
}

/// <summary>A trunked system's site and its frequencies.</summary>
public sealed record RrSite(int SiteId, int Sid, int Number, string Description, string County, string Nac, int Rfss, double Lat, double Lon,
    IReadOnlyList<RrSiteFreq> Frequencies);

/// <summary>A talkgroup. <see cref="Mode"/>: "A" analog, "D" digital, "E" encrypted digital, "T" TDMA, "M" mixed (RadioReference's letters).</summary>
public sealed record RrTalkgroup(int Decimal, string Alpha, string Description, string Mode, int Encrypted, int Category, IReadOnlyList<RrTag> Tags);
