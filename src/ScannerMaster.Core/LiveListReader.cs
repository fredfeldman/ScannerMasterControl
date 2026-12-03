using Uniden.Protocol;
using Uniden.Session;

namespace ScannerMaster.Core;

/// <summary>
/// Reads a favorites list from a connected scanner (GLT over USB or network) into a
/// <see cref="FrequencyList"/>: systems → departments → talkgroups or conventional frequencies.
/// </summary>
public static class LiveListReader
{
    /// <param name="progress">Receives "System / Department" as each department is read.</param>
    public static async Task<FrequencyList> ReadAsync(
        ScannerSession session, ScannerElement favoritesList, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var flIndex = favoritesList.Index ?? throw new ArgumentException("This favorites list has no index (e.g. Full Database) and can't be read.");
        var list = new FrequencyList
        {
            Name = favoritesList.Name ?? "Favorites list",
            Source = $"{session.Identity?.Model ?? "Scanner"} favorites list '{favoritesList.Name}' (read live)",
        };

        var systems = await session.GetListAsync(GltListType.Systems, [flIndex], ct);
        foreach (var sys in systems.Items)
        {
            if (sys.Index is not { } sysIndex) continue;
            var trunked = sys["Type"]?.Contains("Trunk", StringComparison.OrdinalIgnoreCase) == true;
            var depts = await session.GetListAsync(GltListType.Departments, [sysIndex], ct);
            foreach (var dept in depts.Items)
            {
                if (dept.Index is not { } deptIndex) continue;
                progress?.Report($"{sys.Name} / {dept.Name}");
                var channels = await session.GetListAsync(trunked ? GltListType.Talkgroups : GltListType.ConventionalFreqs, [deptIndex], ct);
                foreach (var ch in channels.Items)
                {
                    var e = new FrequencyEntry
                    {
                        System = sys.Name ?? "",
                        Department = dept.Name ?? "",
                        Name = ch.Name ?? "",
                        Avoid = ch.Avoid == true,
                        Service = ch["SvcType"] ?? "",
                    };
                    if (ch.Tag == "TGID")
                    {
                        e.Kind = EntryKind.Talkgroup;
                        e.Tgid = ch["TGID"];
                    }
                    else
                    {
                        e.Kind = EntryKind.Conventional;
                        e.FrequencyHz = UnidenValues.ParseFrequencyHz(ch["Freq"]);
                        e.Modulation = FrequencyList.NormalizeModulation(ch["Mod"] ?? "");
                        // SAS is the channel's sub-audio setting ("All" when it has none).
                        e.Tone = SubAudio.Parse(ch["SAS"])?.ToString() ?? "";
                    }
                    list.Entries.Add(e);
                }
            }
        }
        return list;
    }
}
