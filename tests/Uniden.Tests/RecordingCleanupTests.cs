using ScannerMaster.Core;
using Xunit;

namespace Uniden.Tests;

public sealed class RecordingCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "smc-clean-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string Make(string relative, int kb, TimeSpan age)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[kb * 1024]);
        File.SetLastWriteTimeUtc(path, Now - age);
        return path;
    }

    [Fact]
    public void Deletes_by_age_and_only_the_apps_recordings()
    {
        var old = Make(@"2026-11-01\080000_Fire.wav", 10, TimeSpan.FromDays(34));
        var oldSdr = Make(@"SDR\2026-11-01\080000_154.43000.wav", 10, TimeSpan.FromDays(34));
        var recent = Make(@"2026-12-04\080000_Fire.wav", 10, TimeSpan.FromDays(1));
        var other = Make(@"My stuff\song.wav", 10, TimeSpan.FromDays(400));
        var notWav = Make(@"2026-11-01\notes.txt", 1, TimeSpan.FromDays(34));
        var loose = Make(@"loose.wav", 10, TimeSpan.FromDays(400));

        var preview = RecordingCleanup.Preview(_root, maxDays: 30, maxGb: 0, Now);
        Assert.Equal(2, preview.Deleted);
        Assert.Equal(20 * 1024, preview.BytesFreed);
        Assert.True(File.Exists(old) && File.Exists(oldSdr));   // a preview deletes nothing

        var r = RecordingCleanup.Run(_root, maxDays: 30, maxGb: 0, Now);

        Assert.Equal(2, r.Deleted);
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(oldSdr));
        Assert.True(File.Exists(recent) && File.Exists(other) && File.Exists(notWav) && File.Exists(loose));
        Assert.True(Directory.Exists(Path.Combine(_root, "2026-11-01")));   // still holds notes.txt
        Assert.False(Directory.Exists(Path.Combine(_root, "SDR", "2026-11-01")));
    }

    [Fact]
    public void Deletes_the_oldest_until_under_the_size_but_not_new_files()
    {
        var a = Make(@"2026-12-01\a.wav", 400, TimeSpan.FromDays(4));
        var b = Make(@"2026-12-02\b.wav", 400, TimeSpan.FromDays(3));
        var c = Make(@"2026-12-03\c.wav", 400, TimeSpan.FromDays(2));
        var live = Make(@"2026-12-05\live.wav", 400, TimeSpan.FromMinutes(1));

        // 1.6 MB held, limit 0.9 MB: the two oldest go.
        var r = RecordingCleanup.Run(_root, maxDays: 0, maxGb: 0.9 / 1024, Now);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        Assert.True(File.Exists(c));
        Assert.Equal((2, 0, 2, 800L * 1024), (r.Deleted, r.Failed, r.Kept, r.BytesKept));

        // Limit 0.1 MB: c goes, but the file still being written stays.
        r = RecordingCleanup.Run(_root, maxDays: 0, maxGb: 0.1 / 1024, Now);
        Assert.False(File.Exists(c));
        Assert.True(File.Exists(live));
        Assert.Equal((1, 0, 1), (r.Deleted, r.Failed, r.Kept));
    }

    [Fact]
    public void Off_or_missing_folder_does_nothing()
    {
        var a = Make(@"2026-01-01\a.wav", 1, TimeSpan.FromDays(300));
        Assert.Equal(0, RecordingCleanup.Run(_root, 0, 0, Now).Deleted);
        Assert.True(File.Exists(a));
        Assert.Equal(0, RecordingCleanup.Run(Path.Combine(_root, "nope"), 1, 1, Now).Deleted);
    }
}
