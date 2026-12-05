using System.IO.Compression;
using System.Text;
using System.Threading.Channels;
using ScannerMaster.Core;
using Uniden.Session;
using Uniden.Transport;
using Xunit;

namespace Uniden.Tests;

/// <summary>Saves that survive a crash, replies that arrive too late, and entries that can't be read.</summary>
[Collection("Card backups")] // both make safety backups in the same folder
public sealed class RobustnessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smc-robust-" + Guid.NewGuid().ToString("N"));

    public RobustnessTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Saving_keeps_the_copy_before_and_leaves_no_temporary_file()
    {
        var path = Path.Combine(_dir, "settings.json");
        AtomicFile.WriteAllText(path, "one");
        Assert.False(File.Exists(AtomicFile.BackupPath(path)));
        AtomicFile.WriteAllText(path, "two");
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Equal("one", File.ReadAllText(AtomicFile.BackupPath(path)));
        Assert.False(File.Exists(path + ".tmp"));

        var aside = AtomicFile.SetAside(path);
        Assert.NotNull(aside);
        Assert.False(File.Exists(path));
        Assert.Equal("two", File.ReadAllText(aside));
    }

    [Fact]
    public void A_frequency_that_cant_be_read_keeps_the_one_before()
    {
        var e = new FrequencyEntry { FrequencyHz = 154_430_000 };
        Assert.Throws<FormatException>(() => e.FrequencyMHz = "154.43x");
        Assert.Equal(154_430_000, e.FrequencyHz);

        e.FrequencyMHz = "155,7900";            // a decimal comma
        Assert.Equal(155_790_000, e.FrequencyHz);
        Assert.Null(FrequencyList.ParseMHz("154,430,000"));

        e.FrequencyMHz = "";                    // blank still clears it
        Assert.Null(e.FrequencyHz);
    }

    [Theory]
    [InlineData("KEY,H,P", false)]
    [InlineData("KEY,M,L", false)]
    [InlineData("HLD,CFREQ,12", false)]
    [InlineData("VOL", true)]
    [InlineData("VOL,10", true)]
    [InlineData("QSH,154430000,FM", true)]
    [InlineData("GSI", true)]
    [InlineData("ABC", true)]
    [InlineData("ABC,1", false)]
    public void Only_commands_that_do_nothing_twice_are_resent(string command, bool safe) =>
        Assert.Equal(safe, ScannerSession.SafeToResend(command));

    /// <summary>
    /// A scanner that is slow once: its answer to the first command only comes out just before the answer to the
    /// next one, as happens when a reply misses the timeout.
    /// </summary>
    private sealed class SlowOnceTransport(string lateReply) : ITransport
    {
        private readonly Channel<byte[]> _rx = Channel.CreateUnbounded<byte[]>();
        private string? _held;
        private int _writes;
        public List<string> Sent { get; } = [];

        public string Description => "slow://once";
        public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var cmd = Encoding.UTF8.GetString(data.Span).TrimEnd('\r');
            lock (Sent) Sent.Add(cmd);
            if (_writes++ == 0)
            {
                _held = lateReply;
                return Task.CompletedTask;
            }
            if (_held is { } late) Deliver(late);
            _held = null;
            Deliver(cmd.Split(',')[0] switch
            {
                "MDL" => "MDL,SDS200",
                "VER" => "VER,Version 1.23.01",
                "VOL" => "VOL,7",
                _ => "ERR",
            });
            return Task.CompletedTask;
        }

        private void Deliver(string line) => _rx.Writer.TryWrite(Encoding.UTF8.GetBytes(line + "\r"));

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            try
            {
                var chunk = await _rx.Reader.ReadAsync(ct);
                chunk.CopyTo(buffer);
                return chunk.Length;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ChannelClosedException) { return 0; }
        }

        public ValueTask DisposeAsync()
        {
            _rx.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData("VOL", "VOL,3")]     // the same command's late answer
    [InlineData("KEY,H,P", "ERR")]   // a late ERR, which would match any command
    public async Task A_late_reply_isnt_taken_as_the_answer_to_the_next_query(string first, string lateReply)
    {
        var transport = new SlowOnceTransport(lateReply);
        await using var link = new UnidenLink(transport);
        await link.OpenAsync(CancellationToken.None);

        Assert.Null(await link.QueryAsync(first, TimeSpan.FromMilliseconds(100), CancellationToken.None));
        var reply = await link.QueryAsync("VOL", TimeSpan.FromSeconds(2), CancellationToken.None);

        Assert.NotNull(reply);
        Assert.Equal("VOL,7", reply.Text);
        Assert.Equal(new[] { first, "MDL", "VOL" }, transport.Sent);
    }

    [Fact]
    public void A_damaged_backup_leaves_the_card_as_it_was()
    {
        var bcd = Path.Combine(_dir, "BCDx36HP");
        var fav = Path.Combine(bcd, "favorites_lists");
        Directory.CreateDirectory(fav);
        File.WriteAllText(Path.Combine(fav, "f_list.cfg"), "current list");
        File.WriteAllText(Path.Combine(fav, "f_000001.hpd"), "current favorites");
        File.WriteAllText(Path.Combine(bcd, "profile.cfg"), "current profile");
        Directory.CreateDirectory(Path.Combine(bcd, "HPDB"));
        File.WriteAllText(Path.Combine(bcd, "HPDB", "hpdb.cfg"), "db");
        var card = ScannerCard.Open(bcd) ?? throw new InvalidOperationException("not a card");

        // A backup whose second favorites file is corrupt part-way through its compressed data.
        var zip = Path.Combine(_dir, "damaged.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            void Add(string name, string text)
            {
                using var w = new StreamWriter(z.CreateEntry(name, CompressionLevel.Optimal).Open());
                w.Write(text);
            }
            Add("favorites_lists/f_list.cfg", "restored list");
            Add("favorites_lists/f_000001.hpd", string.Concat(Enumerable.Range(0, 4000).Select(i => $"line {i} {i * 7919 % 1000}\n")));
            Add("profile.cfg", "restored profile");
        }
        var bytes = File.ReadAllBytes(zip);
        var name = Encoding.ASCII.GetBytes("favorites_lists/f_000001.hpd");
        var header = bytes.AsSpan().IndexOf(name) - 30;
        var data = header + 30 + BitConverter.ToUInt16(bytes, header + 26) + BitConverter.ToUInt16(bytes, header + 28);
        for (var k = 20; k < 60; k++) bytes[data + k] ^= 0x5A;
        File.WriteAllBytes(zip, bytes);

        // Restore takes a safety backup first; remove the one this test makes (and only that one).
        var backups = Path.Combine(AppPaths.DataFolder, "card-backups");
        Directory.CreateDirectory(backups);
        var before = Directory.GetFiles(backups).ToHashSet();
        try
        {
            Assert.ThrowsAny<Exception>(() => card.Restore(zip));
        }
        finally
        {
            foreach (var f in Directory.GetFiles(backups).Where(f => !before.Contains(f) && f.EndsWith("before-restore.zip", StringComparison.Ordinal)))
                File.Delete(f);
        }
        Assert.Equal("current list", File.ReadAllText(Path.Combine(fav, "f_list.cfg")));
        Assert.Equal("current favorites", File.ReadAllText(Path.Combine(fav, "f_000001.hpd")));
        Assert.Equal("current profile", File.ReadAllText(Path.Combine(bcd, "profile.cfg")));
        Assert.False(Directory.Exists(fav + ".restoring"));
        Assert.False(Directory.Exists(fav + ".old"));
    }
}
