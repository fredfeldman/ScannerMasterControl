using ScannerMaster.Core;
using Uniden.Session;

namespace Uniden.Tests;

public sealed class CallLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smc-tests-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(_dir, "calls.db");

    private static CallRecord Call(int minute, string channel, string? tgid = "100", string? uid = null, int? rssi = -100, double secs = 4.5) =>
        new(new DateTimeOffset(2026, 12, 1, 15, minute, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 1, 15, minute, 0, TimeSpan.Zero).AddSeconds(secs),
            "NorthTexasTrucked", "Dallas Fire Rescue", channel, tgid, uid, "Fire Dispatch", 770_693_750, rssi);

    [Fact]
    public void Round_trips_every_field_and_sorts_newest_first()
    {
        using var log = new CallLog(DbPath);
        log.Add("SDS200", Call(1, "DFD Fire 2", uid: "7010852"), @"C:\rec\a.wav");
        log.Add("SDS200", Call(3, "DFD Station", tgid: null, rssi: null));
        log.Add("SDS100", Call(2, "DPD SE Disp"));

        var rows = log.Query();
        Assert.Equal(3, log.Count());
        Assert.Equal(["DFD Station", "DPD SE Disp", "DFD Fire 2"], rows.Select(r => r.Call.Channel));

        var first = rows[2];
        Assert.Equal(Call(1, "DFD Fire 2", uid: "7010852"), first.Call);
        Assert.Equal(@"C:\rec\a.wav", first.AudioPath);
        Assert.Equal("SDS200", first.Scanner);
        Assert.Null(rows[0].Call.TalkgroupId);
        Assert.Null(rows[0].Call.MaxRssi);
    }

    [Fact]
    public void Renaming_a_scanner_moves_only_its_calls()
    {
        using var log = new CallLog(DbPath);
        log.Add("Scanner 1", Call(1, "DFD Fire 2"));
        log.Add("Scanner 1", Call(2, "DPD SE Disp"));
        log.Add("Garage", Call(3, "DFD Station"));

        Assert.Equal(2, log.RenameScanner("Scanner 1", "Kitchen SDS"));
        Assert.Equal(2, log.Count("Kitchen SDS"));
        Assert.Equal(0, log.Count("Scanner 1"));
        Assert.Equal(1, log.Count("Garage"));
        Assert.Equal(0, log.RenameScanner("Garage", "Garage"));
    }

    [Fact]
    public void Filter_matches_any_text_column_and_treats_wildcards_literally()
    {
        using var log = new CallLog(DbPath);
        log.Add("SDS200", Call(1, "DFD Fire 2", tgid: "32021"));
        log.Add("SDS200", Call(2, "DPD SE Disp", uid: "7006170"));
        log.Add("SDS200", Call(3, "100%_Test"));

        Assert.Single(log.Query("fire 2"));
        Assert.Single(log.Query("32021"));
        Assert.Single(log.Query("7006170"));
        Assert.Equal(3, log.Query("dallas fire").Count);   // department
        Assert.Single(log.Query("%_"));                    // literal, not LIKE wildcards
        Assert.Empty(log.Query("nothing like this"));
    }

    [Fact]
    public void Limit_and_time_range()
    {
        using var log = new CallLog(DbPath);
        for (var m = 0; m < 10; m++) log.Add("SDS200", Call(m, $"Ch{m}"));

        Assert.Equal(3, log.Query(limit: 3).Count);
        Assert.Equal(10, log.Query(limit: null).Count);
        var range = log.Query(limit: null,
            from: new DateTimeOffset(2026, 12, 1, 15, 2, 0, TimeSpan.Zero),
            to: new DateTimeOffset(2026, 12, 1, 15, 5, 0, TimeSpan.Zero));
        Assert.Equal(["Ch4", "Ch3", "Ch2"], range.Select(r => r.Call.Channel));
    }

    [Fact]
    public void Data_survives_reopen()
    {
        using (var log = new CallLog(DbPath)) log.Add("SDS200", Call(1, "A"));
        using var again = new CallLog(DbPath);
        Assert.Equal("A", Assert.Single(again.Query()).Call.Channel);
    }

    [Fact]
    public void Csv_export_quotes_and_defuses_formulas()
    {
        using var log = new CallLog(DbPath);
        log.Add("SDS200", Call(1, "Ops, \"North\""));
        log.Add("SDS200", Call(2, "=cmd|' /C calc'!A0"));

        var sw = new StringWriter();
        var n = CsvExport.Write(sw, log.Query(limit: null));
        var lines = sw.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(2, n);
        Assert.Equal(CsvExport.Header, lines[0]);
        Assert.Contains("'=cmd|' /C calc'!A0", lines[1]);
        Assert.Contains("\"Ops, \"\"North\"\"\"", lines[2]);
        Assert.Contains(",770.69375,", lines[1]);
        Assert.Equal("-100", CsvExport.Field("-100"));     // negative numbers stay numbers
    }

    [Fact]
    public void Upload_results_and_transcripts_are_kept_with_the_call()
    {
        using var log = new CallLog(DbPath);
        var id = log.Add("SDS200", Call(1, "Fire Dispatch"), audioPath: @"C:\rec\a.wav");
        log.Add("SDS200", Call(2, "Police"));

        Assert.NotNull(log.SetUpload(id, "OpenMHz", "waiting"));
        log.SetUpload(id, "Broadcastify Calls", "failed (401 Unauthorized)");
        var text = log.SetUpload(id, "OpenMHz", "sent");
        Assert.Equal("OpenMHz: sent  ·  Broadcastify Calls: failed (401 Unauthorized)", UploadText.Describe(text));
        Assert.Null(log.SetUpload(9999, "OpenMHz", "sent"));

        Assert.Single(log.WithoutTranscript(10));   // only the recorded call
        log.SetTranscript(id, "Engine 5 respond to Main Street");
        Assert.Empty(log.WithoutTranscript(10));
        var found = Assert.Single(log.Query("main street"));
        Assert.Equal(id, found.Id);
        Assert.Equal("Engine 5 respond to Main Street", found.Transcript);
        Assert.Equal(text, found.Upload);
    }

    [Fact]
    public void A_log_from_before_gets_the_new_columns()
    {
        Directory.CreateDirectory(_dir);
        using (var old = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE calls (id INTEGER PRIMARY KEY AUTOINCREMENT, scanner TEXT NOT NULL, start_utc TEXT NOT NULL, end_utc TEXT,
                    duration_s REAL, system TEXT, department TEXT, channel TEXT, tgid TEXT, unit_id TEXT, service TEXT,
                    freq_hz INTEGER, max_rssi INTEGER, audio_path TEXT);
                INSERT INTO calls (scanner, start_utc, channel) VALUES ('SDS200', '2026-01-01T10:00:00.000Z', 'Old call');
                """;
            cmd.ExecuteNonQuery();
        }
        using var log = new CallLog(DbPath);
        var call = Assert.Single(log.Query());
        Assert.Null(call.Upload);
        Assert.Null(call.Transcript);
        log.SetTranscript(call.Id, "hello");
        Assert.Equal("hello", log.Get(call.Id)!.Transcript);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
