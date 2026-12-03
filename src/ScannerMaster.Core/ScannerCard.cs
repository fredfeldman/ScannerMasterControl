using Uniden.Protocol;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace ScannerMaster.Core;

/// <summary>A favorites list on the scanner's microSD card (one line of f_list.cfg).</summary>
public sealed record CardFavoritesList(string Name, string FileName, string RawLine);

/// <summary>
/// The scanner's microSD card, seen as a drive while the scanner is in USB Mass Storage mode
/// (or the card is in a card reader). Layout: &lt;drive&gt;\BCDx36HP\ with profile.cfg (settings) and
/// a favorites folder holding f_list.cfg plus one f_NNNNNN.hpd file per favorites list.
///
/// The record layouts vary by model and firmware, so nothing is hard-coded for writing: a new
/// conventional list copies the exact field layout of a conventional list already on the card and
/// changes only IDs, names, frequency, modulation, avoid, tone and location. Every write is preceded
/// by an automatic backup.
/// </summary>
public sealed class ScannerCard
{
    private const string RootFolderName = "BCDx36HP";
    private static readonly string[] FavoritesFolderNames = ["favorites_lists", "FavoriteLists"];
    private static readonly string[] BackupSkipFolders = ["HPDB", "audio", "firmware"];
    private static readonly Encoding FileEncoding = new UTF8Encoding(false);

    private ScannerCard(string root, string favoritesFolder)
    {
        Root = root;
        FavoritesFolder = favoritesFolder;
    }

    /// <summary>&lt;drive&gt;\BCDx36HP</summary>
    public string Root { get; }

    public string FavoritesFolder { get; }

    public string ListFile => Path.Combine(FavoritesFolder, "f_list.cfg");

    public string ProfileFile => Path.Combine(Root, "profile.cfg");

    public override string ToString() => Root;

    // ------------------------------------------------------------------ finding the card

    /// <summary>Every ready drive (any type) that has a scanner card layout, removable drives first.</summary>
    public static IReadOnlyList<ScannerCard> FindAll()
    {
        var found = new List<ScannerCard>();
        foreach (var d in DriveInfo.GetDrives().OrderByDescending(d => d.DriveType == DriveType.Removable))
        {
            try
            {
                if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.Network) continue;
                if (Open(Path.Combine(d.RootDirectory.FullName, RootFolderName)) is { } card) found.Add(card);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return found;
    }

    /// <summary>Opens a BCDx36HP folder (on a card, or a copy on disk). Null if it isn't one.</summary>
    public static ScannerCard? Open(string bcdFolder)
    {
        if (!Directory.Exists(bcdFolder)) return null;
        foreach (var sub in Directory.EnumerateDirectories(bcdFolder))
        {
            if (FavoritesFolderNames.Any(n => string.Equals(Path.GetFileName(sub), n, StringComparison.OrdinalIgnoreCase)) &&
                File.Exists(Path.Combine(sub, "f_list.cfg")))
                return new ScannerCard(Path.GetFullPath(bcdFolder), sub);
        }
        return null;
    }

    // ------------------------------------------------------------------ backup and restore

    /// <summary>
    /// Zips the card's settings and favorites (everything under BCDx36HP except the HPDB database,
    /// recordings and firmware, which are large and come from Uniden). Returns the zip path.
    /// </summary>
    public string Backup(string zipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        var tmp = zipPath + ".partial";
        if (File.Exists(tmp)) File.Delete(tmp);
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(Root, file);
                var top = rel.Split(Path.DirectorySeparatorChar)[0];
                if (BackupSkipFolders.Any(s => string.Equals(s, top, StringComparison.OrdinalIgnoreCase))) continue;
                zip.CreateEntryFromFile(file, rel.Replace('\\', '/'), CompressionLevel.Optimal);
            }
            var manifest = zip.CreateEntry("_backup.txt");
            using var w = new StreamWriter(manifest.Open(), FileEncoding);
            w.WriteLine($"Scanner Master Control card backup, {DateTimeOffset.Now:O}");
            w.WriteLine($"Source: {Root}");
            w.WriteLine($"Not included: {string.Join(", ", BackupSkipFolders)}");
        }
        File.Move(tmp, zipPath, overwrite: true);
        return zipPath;
    }

    /// <summary>Default backup file: %LocalAppData%\ScannerMasterControl\card-backups\card-yyyyMMdd-HHmmss.zip</summary>
    public static string DefaultBackupPath(string reason = "") =>
        Path.Combine(AppPaths.DataFolder, "card-backups", $"card-{DateTime.Now:yyyyMMdd-HHmmss}{(reason.Length > 0 ? "-" + reason : "")}.zip");

    /// <summary>
    /// Restores favorites lists and settings (profile.cfg) from a backup made by <see cref="Backup"/>.
    /// The current card is backed up first; the favorites folder is replaced as a whole, so lists added
    /// since the backup are removed. Other files on the card are not touched.
    /// Returns the path of the safety backup taken before restoring.
    /// </summary>
    public string Restore(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var favPrefix = FavoritesFolderNames
            .Select(n => n + "/")
            .FirstOrDefault(p => zip.Entries.Any(e => e.FullName.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            ?? throw new InvalidDataException("This file is not a Scanner Master Control card backup (no favorites folder in it).");
        var favEntries = zip.Entries
            .Where(e => e.FullName.StartsWith(favPrefix, StringComparison.OrdinalIgnoreCase) && e.Name.Length > 0)
            .ToList();
        if (!favEntries.Any(e => e.Name.Equals("f_list.cfg", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The backup has no f_list.cfg.");
        var profile = zip.GetEntry("profile.cfg");
        var favRoot = Path.GetFullPath(FavoritesFolder) + Path.DirectorySeparatorChar;
        foreach (var e in favEntries)
            if (!Path.GetFullPath(Path.Combine(FavoritesFolder, e.FullName[favPrefix.Length..])).StartsWith(favRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The backup has an unsafe file path ({e.FullName}).");

        var safety = Backup(DefaultBackupPath("before-restore"));

        // Replace the favorites folder's files.
        foreach (var f in Directory.EnumerateFiles(FavoritesFolder))
            File.Delete(f);
        foreach (var e in favEntries)
        {
            var dest = Path.Combine(FavoritesFolder, e.FullName[favPrefix.Length..].Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            e.ExtractToFile(dest, overwrite: true);
        }
        profile?.ExtractToFile(ProfileFile, overwrite: true);
        return safety;
    }

    // ------------------------------------------------------------------ reading

    /// <summary>The favorites lists named in f_list.cfg.</summary>
    public IReadOnlyList<CardFavoritesList> ReadFavoritesLists()
    {
        var result = new List<CardFavoritesList>();
        foreach (var line in File.ReadAllLines(ListFile, FileEncoding))
        {
            var f = line.Split('\t');
            if (f[0] != "F-List") continue;
            var fileIndex = Array.FindIndex(f, x => x.EndsWith(".hpd", StringComparison.OrdinalIgnoreCase));
            if (fileIndex < 0) continue;
            var name = fileIndex > 1 ? f[fileIndex - 1] : Path.GetFileNameWithoutExtension(f[fileIndex]);
            result.Add(new CardFavoritesList(name, f[fileIndex], line));
        }
        return result;
    }

    /// <summary>
    /// Reads one favorites list file into a frequency list (conventional channels and talkgroups).
    /// Every record is "type, id, parent id, name, avoid, ..."; the id fields are often blank (files the
    /// scanner writes itself leave them empty), so a record belongs to the system/group above it in the file.
    /// </summary>
    public FrequencyList ReadFavoritesList(CardFavoritesList fav)
    {
        var path = Path.Combine(FavoritesFolder, fav.FileName);
        var list = new FrequencyList { Name = fav.Name, Source = $"SD card favorites list '{fav.Name}' ({fav.FileName})" };
        string system = "", group = "";

        foreach (var line in File.ReadAllLines(path, FileEncoding))
        {
            var f = line.Split('\t');
            if (f.Length <= Avoid) continue;
            switch (f[0])
            {
                case "Conventional":
                case "Trunk":
                    system = f[NameField];
                    group = "";
                    break;
                case "C-Group":
                case "T-Group":
                    group = f[NameField];
                    break;
                case "C-Freq" when f.Length > Avoid + 2:
                    list.Entries.Add(new FrequencyEntry
                    {
                        System = system,
                        Department = group,
                        Name = f[NameField],
                        Avoid = f[Avoid] == "On",
                        Kind = EntryKind.Conventional,
                        FrequencyHz = long.TryParse(f[Avoid + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var hz) ? hz : null,
                        Modulation = FrequencyList.NormalizeModulation(f[Avoid + 2]),
                        Tone = f.Length > Avoid + 3 ? FrequencyEntry.NormalizeTone(f[Avoid + 3]) : "",
                    });
                    break;
                case "TGID" when f.Length > Avoid + 1:
                    list.Entries.Add(new FrequencyEntry
                    {
                        System = system,
                        Department = group,
                        Name = f[NameField],
                        Avoid = f[Avoid] == "On",
                        Kind = EntryKind.Talkgroup,
                        Tgid = f[Avoid + 1],
                    });
                    break;
            }
        }
        return list;
    }

    // ------------------------------------------------------------------ writing a new list

    /// <summary>
    /// Adds <paramref name="list"/> to the card as a new favorites list. Only conventional entries are
    /// written (talkgroups need trunked sites, which a frequency list doesn't carry); they are grouped
    /// into systems by <see cref="FrequencyEntry.System"/> and departments by <see cref="FrequencyEntry.Department"/>.
    /// Backs up the card first. Returns (new file name, backup path, channels written).
    /// </summary>
    public (string FileName, string BackupPath, int Written) WriteConventionalList(FrequencyList list, string? listName = null)
    {
        var channels = list.Entries.Where(e => e.Kind == EntryKind.Conventional && e.FrequencyHz is not null).ToList();
        if (channels.Count == 0) throw new InvalidOperationException("The list has no conventional frequencies to write.");
        var name = Clean(string.IsNullOrWhiteSpace(listName) ? list.Name : listName, 32);

        var template = FindConventionalTemplate()
            ?? throw new InvalidOperationException(
                "No conventional favorites list on this card to copy the file format from. Create one small conventional " +
                "list on the scanner (or in Sentinel) first, then try again.");
        var flistLines = File.ReadAllLines(ListFile, FileEncoding).ToList();
        var flTemplate = flistLines.FirstOrDefault(l => l.StartsWith("F-List\t", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("f_list.cfg has no existing list entry to copy the format from.");
        if (ReadFavoritesLists().Any(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A favorites list named '{name}' is already on the card. Choose another name.");

        var fileName = NextFileName();
        var backup = Backup(DefaultBackupPath("before-write"));

        var sb = new StringBuilder();
        foreach (var h in template.Header) sb.Append(h).Append("\r\n");

        foreach (var sysGroup in channels.GroupBy(c => string.IsNullOrWhiteSpace(c.System) ? name : c.System))
        {
            var sys = Fill(template.System, Clean(sysGroup.Key, 32), "Off");
            // The system's quick key and number tag (numbers after the "Conventional" type field) must not be copied.
            for (var i = Avoid + 3; i < sys.Length && i <= Avoid + 4; i++)
                if (int.TryParse(sys[i], NumberStyles.None, CultureInfo.InvariantCulture, out _)) sys[i] = "Off";
            sb.Append(string.Join('\t', sys)).Append("\r\n");
            if (template.DeptQuickKeys is { } dqk) sb.Append(dqk).Append("\r\n");

            foreach (var deptGroup in sysGroup.GroupBy(c => string.IsNullOrWhiteSpace(c.Department) ? sysGroup.Key : c.Department))
            {
                sb.Append(string.Join('\t', ClearLocation(Fill(template.Group, Clean(deptGroup.Key, 32), "Off")))).Append("\r\n");
                foreach (var c in deptGroup)
                {
                    var f = Fill(template.Freq, Clean(c.Name, 32), c.Avoid ? "On" : "Off");
                    f[Avoid + 1] = c.FrequencyHz!.Value.ToString(CultureInfo.InvariantCulture);
                    f[Avoid + 2] = c.Modulation is "" ? "AUTO" : c.Modulation;
                    // Audio option, as the scanner writes it: TONE=C151.4, TONE=D023, NAC=293, or empty for none.
                    if (f.Length > Avoid + 3) f[Avoid + 3] = SubAudio.Parse(c.Tone)?.UnidenAudioOption ?? "";
                    sb.Append(string.Join('\t', f)).Append("\r\n");
                }
            }
        }

        var path = Path.Combine(FavoritesFolder, fileName);
        WriteAtomically(path, sb.ToString());

        // Register it in f_list.cfg, copying the layout of an existing entry:
        // name, file, location control, monitor, list quick key, number tag, startup keys, system quick keys.
        var fl = flTemplate.Split('\t');
        var fi = Array.FindIndex(fl, x => x.EndsWith(".hpd", StringComparison.OrdinalIgnoreCase));
        fl[fi] = fileName;
        if (fi > 1) fl[fi - 1] = name;
        if (fl.Length > fi + 1) fl[fi + 1] = "Off"; // location control
        if (fl.Length > fi + 2) fl[fi + 2] = "On";  // monitor (scan this list)
        if (fl.Length > fi + 3) fl[fi + 3] = "Off"; // no list quick key
        for (var i = fi + 5; i < fl.Length; i++)
            if (fl[i] == "On") fl[i] = "Off";       // startup / system quick keys belong to the template's list
        flistLines.Add(string.Join('\t', fl));
        WriteAtomically(ListFile, string.Join("\r\n", flistLines.Where(l => l.Length > 0)) + "\r\n");

        return (fileName, backup, channels.Count);
    }

    /// <summary>Field positions shared by every favorites record: type, id, parent id, name, avoid.</summary>
    private const int NameField = 3, Avoid = 4;

    private sealed record Template(List<string> Header, string System, string? DeptQuickKeys, string Group, string Freq);

    /// <summary>
    /// A favorites file with Conventional, C-Group and C-Freq records in a recognisable layout. Files the
    /// scanner wrote itself (blank id fields) are preferred over ones imported from Sentinel.
    /// </summary>
    private Template? FindConventionalTemplate()
    {
        Template? fallback = null;
        foreach (var fav in ReadFavoritesLists())
        {
            var path = Path.Combine(FavoritesFolder, fav.FileName);
            if (!File.Exists(path)) continue;
            var lines = File.ReadAllLines(path, FileEncoding);
            var header = lines.TakeWhile(l => l.StartsWith("TargetModel\t", StringComparison.Ordinal) || l.StartsWith("FormatVersion\t", StringComparison.Ordinal)).ToList();
            var sysIndex = Array.FindIndex(lines, l => l.StartsWith("Conventional\t", StringComparison.Ordinal));
            var grp = lines.FirstOrDefault(l => l.StartsWith("C-Group\t", StringComparison.Ordinal));
            var frq = lines.FirstOrDefault(l => l.StartsWith("C-Freq\t", StringComparison.Ordinal));
            if (header.Count == 0 || sysIndex < 0 || grp is null || frq is null) continue;

            // Sanity-check the layout we are about to rely on: name, avoid, Hz, modulation.
            var f = frq.Split('\t');
            var g = grp.Split('\t');
            if (f.Length <= Avoid + 2 || f[Avoid] is not ("On" or "Off") || g.Length <= Avoid || g[Avoid] is not ("On" or "Off") ||
                !long.TryParse(f[Avoid + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var hz) || hz is < 25_000_000 or > 1_300_000_000)
                continue;
            var dqk = sysIndex + 1 < lines.Length && lines[sysIndex + 1].StartsWith("DQKs_Status\t", StringComparison.Ordinal)
                ? lines[sysIndex + 1] : null;
            var t = new Template(header, lines[sysIndex], dqk, grp, frq);

            var native = new[] { lines[sysIndex], grp, frq }.All(l => l.Split('\t') is var x && x[1].Length == 0 && x[2].Length == 0);
            if (native) return t;
            fallback ??= t;
        }
        return fallback;
    }

    /// <summary>Copies a template record with blank id fields (the scanner links records by order), a new name and avoid flag.</summary>
    private static string[] Fill(string templateLine, string name, string avoid)
    {
        var f = templateLine.Split('\t');
        f[1] = f[2] = "";
        f[NameField] = name;
        if (f[Avoid] is "On" or "Off") f[Avoid] = avoid;
        return f;
    }

    /// <summary>A copied group must not inherit the template's location limit (lat, lon, range): set them to 0.</summary>
    private static string[] ClearLocation(string[] f)
    {
        for (var i = Avoid + 1; i < f.Length && i <= Avoid + 3; i++)
            if (double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                f[i] = i == Avoid + 3 ? "0.0" : "0.000000";
        return f;
    }

    private string NextFileName()
    {
        var used = Directory.EnumerateFiles(FavoritesFolder, "f_*.hpd")
            .Select(p => Path.GetFileNameWithoutExtension(p)[2..])
            .Select(s => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0)
            .DefaultIfEmpty(0)
            .Max();
        return $"f_{used + 1:D6}.hpd";
    }

    private static void WriteAtomically(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, FileEncoding);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Printable ASCII only (card files are ASCII; tabs/newlines would break the record), trimmed to the scanner's name length.</summary>
    private static string Clean(string s, int max)
    {
        var t = new string(s.Where(c => c is >= ' ' and <= '~').ToArray()).Trim();
        if (t.Length == 0) t = "List";
        return t.Length > max ? t[..max] : t;
    }
}
