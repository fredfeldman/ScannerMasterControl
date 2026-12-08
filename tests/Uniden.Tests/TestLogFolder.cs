using System.Runtime.CompilerServices;
using ScannerMaster.Core;

namespace Uniden.Tests;

/// <summary>
/// Points the app log at a temp folder for the whole test run, so tests that log (warnings, skipped uploads and so on)
/// never write into the real app's log folder on this PC. The folder is removed when the run ends.
/// </summary>
internal static class TestLogFolder
{
    public static readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"smc-test-logs-{Environment.ProcessId}");

    [ModuleInitializer]
    internal static void Use()
    {
        AppLog.UseFolder(Path);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }
}
