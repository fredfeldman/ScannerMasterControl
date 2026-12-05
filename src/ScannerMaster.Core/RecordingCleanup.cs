using System.Globalization;
using System.Text.RegularExpressions;

namespace ScannerMaster.Core;

/// <summary>What a clean-up did.</summary>
public sealed record CleanupResult(int Deleted, long BytesFreed, int Failed, int Kept, long BytesKept)
{
    public string Describe() =>
        (Deleted == 0 ? "Nothing to delete" : $"Deleted {Deleted} recording(s), {RecordingCleanup.Size(BytesFreed)}") +
        $"; {Kept} kept ({RecordingCleanup.Size(BytesKept)})" +
        (Failed > 0 ? $"; {Failed} couldn't be deleted (in use?)" : "") + ".";
}

/// <summary>
/// Deletes old call recordings so the recording folder doesn't fill the disk. Only touches .wav files inside the
/// app's dated folders (&lt;folder&gt;\yyyy-MM-dd\ and &lt;folder&gt;\SDR\yyyy-MM-dd\), never anything else in the
/// folder, and never a file written in the last few minutes (it may still be recording).
/// </summary>
public static partial class RecordingCleanup
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DateFolder();

    /// <summary>Files younger than this are left alone.</summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromMinutes(10);

    /// <summary>The recordings under <paramref name="root"/>, oldest first.</summary>
    public static List<FileInfo> Recordings(string root)
    {
        var files = new List<FileInfo>();
        if (!Directory.Exists(root)) return files;
        foreach (var dir in DatedFolders(root))
        {
            try
            {
                files.AddRange(new DirectoryInfo(dir).EnumerateFiles("*.wav", SearchOption.TopDirectoryOnly));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
        return files;
    }

    private static IEnumerable<string> DatedFolders(string root)
    {
        IEnumerable<string> Children(string dir)
        {
            try
            {
                return Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
        foreach (var d in Children(root))
        {
            var name = Path.GetFileName(d);
            if (DateFolder().IsMatch(name)) yield return d;
            else if (string.Equals(name, "SDR", StringComparison.OrdinalIgnoreCase))
                foreach (var s in Children(d))
                    if (DateFolder().IsMatch(Path.GetFileName(s))) yield return s;
        }
    }

    /// <summary>
    /// Deletes recordings older than <paramref name="maxDays"/> (0 = no age limit), then the oldest ones until the rest
    /// fit in <paramref name="maxGb"/> gigabytes (0 = no size limit). Empty dated folders are removed.
    /// </summary>
    public static CleanupResult Run(string root, int maxDays, double maxGb, DateTime? nowUtc = null) =>
        Run(root, maxDays, maxGb, nowUtc, dryRun: false);

    /// <summary>What <see cref="Run(string,int,double,DateTime?)"/> would delete now, without deleting anything.</summary>
    public static CleanupResult Preview(string root, int maxDays, double maxGb, DateTime? nowUtc = null) =>
        Run(root, maxDays, maxGb, nowUtc, dryRun: true);

    private static CleanupResult Run(string root, int maxDays, double maxGb, DateTime? nowUtc, bool dryRun)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var files = Recordings(root);
        var total = files.Sum(f => f.Length);
        int deleted = 0, failed = 0;
        long freed = 0;
        var maxBytes = maxGb > 0 ? (long)(maxGb * 1024 * 1024 * 1024) : long.MaxValue;

        foreach (var f in files)
        {
            var age = now - f.LastWriteTimeUtc;
            if (age < MinAge) break;   // oldest first: the rest are newer still
            var tooOld = maxDays > 0 && age > TimeSpan.FromDays(maxDays);
            if (!tooOld && total <= maxBytes) break;
            var length = f.Length;   // read first: after Delete the FileInfo looks the file up again
            if (dryRun)
            {
                deleted++;
                freed += length;
                total -= length;
                continue;
            }
            try
            {
                f.Delete();
                deleted++;
                freed += length;
                total -= length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        if (dryRun) return new CleanupResult(deleted, freed, failed, files.Count - deleted, total);
        foreach (var dir in DatedFolders(root).ToList())
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        if (deleted > 0) AppLog.Info($"Recording clean-up in {root}: deleted {deleted} file(s), {Size(freed)}");
        return new CleanupResult(deleted, freed, failed, files.Count - deleted, total);
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("F1", CultureInfo.CurrentCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("F0", CultureInfo.CurrentCulture) + " MB",
        _ => (bytes / 1024.0).ToString("F0", CultureInfo.CurrentCulture) + " KB",
    };
}
