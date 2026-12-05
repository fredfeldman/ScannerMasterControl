using System.Globalization;
using System.Text;

namespace ScannerMaster.Core;

/// <summary>
/// Saves files so that a crash or power cut part-way through leaves either the old file or the new one, never a
/// half-written one. The new text goes to &lt;file&gt;.tmp, is flushed to the disk, and then replaces the file; the
/// copy it replaced is kept as &lt;file&gt;.bak.
/// </summary>
public static class AtomicFile
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    public static string BackupPath(string path) => path + ".bak";

    public static void WriteAllText(string path, string text, Encoding? encoding = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = (encoding ?? Utf8).GetBytes(text);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        if (File.Exists(path))
        {
            try
            {
                File.Replace(tmp, path, BackupPath(path), ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                // Some drives (FAT card readers, network shares) can't do File.Replace: copy then move instead.
                File.Copy(path, BackupPath(path), overwrite: true);
            }
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Renames a file that could not be read to &lt;file&gt;.bad-&lt;time&gt;, so it isn't overwritten and can be
    /// looked at or recovered. Returns the new name, or null if it couldn't be moved.
    /// </summary>
    public static string? SetAside(string path)
    {
        try
        {
            var aside = $"{path}.bad-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            File.Move(path, aside, overwrite: true);
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
