using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using ScannerMaster.Core;

namespace ScannerMaster.App;

/// <summary>
/// Backs up all settings to one .smcbackup.zip (settings.json, the talkgroup and unit names in ids.json, and the user's
/// band plans) and restores them, for example on a new PC. Passwords and API keys are left out: Windows encrypts them
/// for this PC and account only, so they couldn't be read anywhere else. A restore on the same PC keeps the ones it has.
/// <para>
/// A restore happens while the app starts, before anything reads the settings: <see cref="Stage"/> copies the backup
/// next to the settings and the app restarts; <see cref="ApplyPending"/> waits for the old copy of the app to finish
/// (it saves its settings on the way out) and then puts the backup in place.
/// </para>
/// </summary>
public static class SettingsBackup
{
    public const string Extension = ".smcbackup.zip";
    private const string SettingsEntry = "settings.json";
    private const string IdsEntry = "ids.json";
    private const string BandPlansFolder = "bandplans/";

    private static string PendingPath => Path.Combine(AppPaths.DataFolder, "restore-pending" + Extension);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Writes the backup; returns what went in, for the status line.</summary>
    public static string Create(string zipPath, AppSettings app)
    {
        // A copy without secrets: they're encrypted for this PC and useless elsewhere.
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(app, Json), Json)!;
        foreach (var u in copy.Uploads) u.ProtectedApiKey = "";
        copy.RadioReference.ProtectedPassword = "";
        copy.RadioReference.ProtectedAppKey = "";
        copy.Remote.AccessCode = "";
        copy.Remote.ListenCode = "";

        var temp = zipPath + ".tmp";
        if (File.Exists(temp)) File.Delete(temp);
        var parts = new List<string> { $"{copy.Scanners.Count} scanner(s)", "settings" };
        using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(zip.CreateEntry(SettingsEntry).Open()))
                w.Write(JsonSerializer.Serialize(copy, Json));
            if (File.Exists(AppPaths.IdBookFile))
            {
                zip.CreateEntryFromFile(AppPaths.IdBookFile, IdsEntry);
                parts.Add("talkgroup and unit names");
            }
            if (Directory.Exists(AppPaths.BandPlanFolder))
            {
                var plans = Directory.GetFiles(AppPaths.BandPlanFolder);
                foreach (var f in plans) zip.CreateEntryFromFile(f, BandPlansFolder + Path.GetFileName(f));
                if (plans.Length > 0) parts.Add($"{plans.Length} band plan(s)");
            }
            using (var w = new StreamWriter(zip.CreateEntry("about.txt").Open()))
                w.Write($"Scanner Master Control {AppLog.Version} settings backup, {DateTime.Now:yyyy-MM-dd HH:mm}.\r\n" +
                        "Restore it with Restore settings… on the Overview tab. API keys and passwords aren't included.\r\n");
        }
        File.Move(temp, zipPath, overwrite: true);
        return string.Join(", ", parts);
    }

    /// <summary>Checks the backup can be read and sets it to be restored at the next start; returns its scanner names.</summary>
    public static IReadOnlyList<string> Stage(string zipPath)
    {
        AppSettings settings;
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entry = zip.GetEntry(SettingsEntry) ?? throw new InvalidDataException("This isn't a settings backup (it has no settings.json).");
            using var r = new StreamReader(entry.Open());
            settings = JsonSerializer.Deserialize<AppSettings>(r.ReadToEnd(), Json) ?? throw new InvalidDataException("The backup's settings are empty.");
        }
        Directory.CreateDirectory(AppPaths.DataFolder);
        File.Copy(zipPath, PendingPath, overwrite: true);
        return settings.Scanners.Select(s => s.Name).ToList();
    }

    /// <summary>Starts a new copy of the app that restores the staged backup once this one has closed.</summary>
    public static void RestartToRestore()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Can't tell where the app is.");
        Process.Start(new ProcessStartInfo(exe, $"--restore-after {Environment.ProcessId}") { UseShellExecute = false });
        System.Windows.Application.Current.Shutdown();
    }

    /// <summary>
    /// At startup: puts a staged backup in place, first waiting (up to 30 s) for the copy of the app that staged it to
    /// close. The settings it replaces are kept as settings.json.before-restore. Returns what to tell the user, or null.
    /// </summary>
    public static string? ApplyPending(string[] args)
    {
        if (!File.Exists(PendingPath)) return null;
        var i = Array.IndexOf(args, "--restore-after");
        if (i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var pid))
        {
            try
            {
                using var old = Process.GetProcessById(pid);
                old.WaitForExit(30_000);
            }
            catch (ArgumentException) { /* already gone */ }
        }
        try
        {
            var settingsFile = AppPaths.SettingsFile;
            AppSettings? current = null;
            if (File.Exists(settingsFile))
            {
                try { current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsFile), Json); } catch (JsonException) { }
                File.Copy(settingsFile, settingsFile + ".before-restore", overwrite: true);
            }
            using (var zip = ZipFile.OpenRead(PendingPath))
            {
                AppSettings restored;
                using (var r = new StreamReader(zip.GetEntry(SettingsEntry)!.Open()))
                    restored = JsonSerializer.Deserialize<AppSettings>(r.ReadToEnd(), Json)!;
                if (current is not null) KeepSecrets(restored, current);
                AtomicFile.WriteAllText(settingsFile, JsonSerializer.Serialize(restored, Json));

                if (zip.GetEntry(IdsEntry) is { } ids)
                {
                    if (File.Exists(AppPaths.IdBookFile)) File.Copy(AppPaths.IdBookFile, AppPaths.IdBookFile + ".before-restore", overwrite: true);
                    ids.ExtractToFile(AppPaths.IdBookFile, overwrite: true);
                }
                foreach (var plan in zip.Entries.Where(e => e.FullName.StartsWith(BandPlansFolder, StringComparison.Ordinal) && e.Name.Length > 0))
                {
                    Directory.CreateDirectory(AppPaths.BandPlanFolder);
                    plan.ExtractToFile(Path.Combine(AppPaths.BandPlanFolder, Path.GetFileName(plan.Name)), overwrite: true);
                }
            }
            File.Delete(PendingPath);
            AppLog.Info("Settings restored from a backup");
            return "Settings restored from the backup. Enter the upload API keys and RadioReference password again if this is a new PC " +
                   "(they aren't kept in backups). The settings from before are in settings.json.before-restore.";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or NullReferenceException)
        {
            AppLog.Error("Restoring settings failed", ex);
            try { File.Delete(PendingPath); } catch (IOException) { }
            return $"The settings backup couldn't be restored ({ex.Message}); your settings are unchanged.";
        }
    }

    /// <summary>On the same PC, keeps the passwords and keys the backup left out.</summary>
    private static void KeepSecrets(AppSettings restored, AppSettings current)
    {
        foreach (var u in restored.Uploads.Where(u => u.ProtectedApiKey.Length == 0))
            u.ProtectedApiKey = current.Uploads.FirstOrDefault(c => c.Kind == u.Kind && c.SystemId == u.SystemId && c.Url == u.Url)?.ProtectedApiKey ?? "";
        if (restored.RadioReference.ProtectedPassword.Length == 0 && restored.RadioReference.Username == current.RadioReference.Username)
        {
            restored.RadioReference.ProtectedPassword = current.RadioReference.ProtectedPassword;
            restored.RadioReference.ProtectedAppKey = current.RadioReference.ProtectedAppKey;
        }
        if (restored.Remote.AccessCode.Length == 0) restored.Remote.AccessCode = current.Remote.AccessCode;
        if (restored.Remote.ListenCode.Length == 0) restored.Remote.ListenCode = current.Remote.ListenCode;
    }
}
