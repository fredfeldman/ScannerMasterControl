using ScannerMaster.Core;

namespace Uniden.Tests;

public sealed class AppLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smc-log-" + Guid.NewGuid().ToString("N"));

    public AppLogTests() => AppLog.UseFolder(_dir);

    [Fact]
    public void Writes_daily_log_and_crash_report()
    {
        AppLog.Info("hello");
        AppLog.Warn("careful");
        var report = AppLog.Crash("test", new InvalidOperationException("boom"));

        var daily = Assert.Single(Directory.GetFiles(_dir, "app-*.log"));
        var text = File.ReadAllText(daily);
        Assert.Contains("INFO  hello", text);
        Assert.Contains("WARN  careful", text);
        Assert.Contains("ERROR Unhandled exception (test)", text);

        Assert.NotNull(report);
        var crash = File.ReadAllText(report);
        Assert.Contains($"Scanner Master Control {AppLog.Version}", crash);
        Assert.Matches(@"^\d+\.\d+\.\d+$", AppLog.Version);
        Assert.Contains("System.InvalidOperationException: boom", crash);
    }

    [Fact]
    public void Prune_removes_only_old_logs()
    {
        Directory.CreateDirectory(_dir);
        var old = Path.Combine(_dir, "app-20200101.log");
        var fresh = Path.Combine(_dir, "app-today.log");
        File.WriteAllText(old, "x");
        File.WriteAllText(fresh, "y");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-30));

        AppLog.Prune();

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
