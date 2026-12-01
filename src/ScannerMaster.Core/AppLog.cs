using System.Globalization;
using System.Text;

namespace ScannerMaster.Core;

/// <summary>
/// Small thread-safe file log: logs\app-yyyyMMdd.log (one per day, 14 days kept) and
/// logs\crash-yyyyMMdd-HHmmss.log for unhandled exceptions. Never throws.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly TimeSpan Keep = TimeSpan.FromDays(14);
    private static string? _folder;

    public static string Folder => _folder ??= AppPaths.LogFolder;

    /// <summary>Overrides the folder (tests).</summary>
    public static void UseFolder(string folder) => _folder = folder;

    public static void Info(string message) => Write("INFO", message);

    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex is null ? message : $"{message}: {ex}");

    /// <summary>Writes a separate crash report and returns its path (null if it could not be written).</summary>
    public static string? Crash(string source, Exception ex)
    {
        Error($"Unhandled exception ({source})", ex);
        try
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            var sb = new StringBuilder()
                .AppendLine($"Scanner Master Control {Version}")
                .AppendLine($"Time:    {DateTimeOffset.Now:O}")
                .AppendLine($"Source:  {source}")
                .AppendLine($"OS:      {Environment.OSVersion} ({(Environment.Is64BitProcess ? "x64" : "x86")})")
                .AppendLine($".NET:    {Environment.Version}")
                .AppendLine($"Portable: {AppPaths.IsPortable}")
                .AppendLine()
                .AppendLine(ex.ToString());
            File.WriteAllText(path, sb.ToString());
            return path;
        }
        catch
        {
            return null;
        }
    }

    public static string Version =>
        typeof(AppLog).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var line = $"{DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {level,-5} {message}{Environment.NewLine}";
                File.AppendAllText(Path.Combine(Folder, $"app-{DateTime.Now:yyyyMMdd}.log"), line);
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }

    /// <summary>Deletes app/crash logs older than 14 days. Call once at startup.</summary>
    public static void Prune()
    {
        try
        {
            if (!Directory.Exists(Folder)) return;
            foreach (var f in Directory.EnumerateFiles(Folder, "*.log"))
                if (DateTime.Now - File.GetLastWriteTime(f) > Keep) File.Delete(f);
        }
        catch
        {
            // best effort
        }
    }
}
