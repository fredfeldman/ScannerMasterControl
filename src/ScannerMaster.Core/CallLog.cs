using System.Globalization;
using Microsoft.Data.Sqlite;
using Uniden.Session;

namespace ScannerMaster.Core;

/// <summary>
/// A call as stored in the log. <paramref name="Upload"/> says what happened to it at each upload service (as kept by
/// <see cref="UploadText"/>); <paramref name="Transcript"/> is what speech-to-text heard in it.
/// </summary>
public sealed record LoggedCall(long Id, string Scanner, CallRecord Call, string? AudioPath, string? Upload = null, string? Transcript = null);

/// <summary>
/// SQLite call log, by default at %LocalAppData%\ScannerMasterControl\calls.db.
/// Thread-safe: all access goes through one connection under a lock.
/// </summary>
public sealed class CallLog : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public static string DefaultPath => AppPaths.CallLogFile;

    public string FilePath { get; }

    public CallLog(string? path = null)
    {
        FilePath = path ?? DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FilePath, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("""
            CREATE TABLE IF NOT EXISTS calls (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                scanner     TEXT NOT NULL,
                start_utc   TEXT NOT NULL,
                end_utc     TEXT,
                duration_s  REAL,
                system      TEXT,
                department  TEXT,
                channel     TEXT,
                tgid        TEXT,
                unit_id     TEXT,
                service     TEXT,
                freq_hz     INTEGER,
                max_rssi    INTEGER,
                audio_path  TEXT
            );
            CREATE INDEX IF NOT EXISTS ix_calls_start ON calls(start_utc);
            CREATE INDEX IF NOT EXISTS ix_calls_scanner ON calls(scanner, start_utc);
            """);
        // Columns added in 1.31: logs from before get them, empty.
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = _db.CreateCommand())
        {
            info.CommandText = "PRAGMA table_info(calls)";
            using var r = info.ExecuteReader();
            while (r.Read()) columns.Add(r.GetString(1));
        }
        if (!columns.Contains("upload")) Exec("ALTER TABLE calls ADD COLUMN upload TEXT;");
        if (!columns.Contains("transcript")) Exec("ALTER TABLE calls ADD COLUMN transcript TEXT;");
    }

    /// <summary>
    /// Records what happened to the call at one upload service (<paramref name="target"/> is its name), replacing what
    /// was recorded for that service before. Returns the call's whole upload text, or null if the call isn't in the log.
    /// </summary>
    public string? SetUpload(long id, string target, string status)
    {
        lock (_lock)
        {
            using var get = _db.CreateCommand();
            get.CommandText = "SELECT upload FROM calls WHERE id = $id";
            get.Parameters.AddWithValue("$id", id);
            using (var r = get.ExecuteReader())
            {
                if (!r.Read()) return null;
                var text = UploadText.With(r.IsDBNull(0) ? null : r.GetString(0), target, status);
                r.Close();
                using var set = _db.CreateCommand();
                set.CommandText = "UPDATE calls SET upload = $u WHERE id = $id";
                set.Parameters.AddWithValue("$u", text);
                set.Parameters.AddWithValue("$id", id);
                set.ExecuteNonQuery();
                return text;
            }
        }
    }

    /// <summary>Stores what speech-to-text heard in the call (the call log filter searches it).</summary>
    public void SetTranscript(long id, string text)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE calls SET transcript = $t WHERE id = $id";
            cmd.Parameters.AddWithValue("$t", text);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Recorded calls with no transcript yet, newest first (for speech-to-text to catch up on).</summary>
    public IReadOnlyList<LoggedCall> WithoutTranscript(int limit)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT * FROM calls WHERE transcript IS NULL AND audio_path IS NOT NULL ORDER BY start_utc DESC, id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", limit);
            var result = new List<LoggedCall>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(Read(r));
            return result;
        }
    }

    public long Add(string scanner, CallRecord call, string? audioPath = null)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO calls (scanner, start_utc, end_utc, duration_s, system, department, channel, tgid, unit_id, service, freq_hz, max_rssi, audio_path)
                VALUES ($scanner, $start, $end, $dur, $system, $dept, $channel, $tgid, $uid, $service, $freq, $rssi, $audio);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$scanner", scanner);
            cmd.Parameters.AddWithValue("$start", Iso(call.Start));
            cmd.Parameters.AddWithValue("$end", call.End is { } e ? Iso(e) : DBNull.Value);
            cmd.Parameters.AddWithValue("$dur", call.Duration is { } d ? Math.Round(d.TotalSeconds, 2) : DBNull.Value);
            cmd.Parameters.AddWithValue("$system", (object?)call.System ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dept", (object?)call.Department ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$channel", (object?)call.Channel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$tgid", (object?)call.TalkgroupId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$uid", (object?)call.UnitId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$service", (object?)call.ServiceType ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$freq", (object?)call.FrequencyHz ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rssi", (object?)call.MaxRssi ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$audio", (object?)audioPath ?? DBNull.Value);
            return (long)cmd.ExecuteScalar()!;
        }
    }

    /// <summary>
    /// Newest first. <paramref name="filter"/> matches (case-insensitive substring) channel, department,
    /// system, TGID, unit ID, service or transcript. <paramref name="limit"/> null returns everything.
    /// </summary>
    public IReadOnlyList<LoggedCall> Query(string? filter = null, int? limit = 500, DateTimeOffset? from = null, DateTimeOffset? to = null, string? scanner = null)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            var where = new List<string>();
            if (scanner is not null) { where.Add("scanner = $scanner"); cmd.Parameters.AddWithValue("$scanner", scanner); }
            if (!string.IsNullOrWhiteSpace(filter))
            {
                where.Add("""
                    (channel LIKE $f ESCAPE '\' OR department LIKE $f ESCAPE '\' OR system LIKE $f ESCAPE '\'
                     OR tgid LIKE $f ESCAPE '\' OR unit_id LIKE $f ESCAPE '\' OR service LIKE $f ESCAPE '\'
                     OR transcript LIKE $f ESCAPE '\')
                    """);
                var escaped = filter.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
                cmd.Parameters.AddWithValue("$f", $"%{escaped}%");
            }
            if (from is { } f) { where.Add("start_utc >= $from"); cmd.Parameters.AddWithValue("$from", Iso(f)); }
            if (to is { } t) { where.Add("start_utc < $to"); cmd.Parameters.AddWithValue("$to", Iso(t)); }

            cmd.CommandText = "SELECT * FROM calls" +
                              (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") +
                              " ORDER BY start_utc DESC, id DESC" +
                              (limit is { } n ? $" LIMIT {n}" : "");

            var result = new List<LoggedCall>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(Read(r));
            return result;
        }
    }

    public LoggedCall? Get(long id)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT * FROM calls WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Read(r) : null;
        }
    }

    /// <summary>Moves a scanner's calls to its new name (the log keys calls by scanner name); returns how many moved.</summary>
    public int RenameScanner(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.Ordinal)) return 0;
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE calls SET scanner = $to WHERE scanner = $from";
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            return cmd.ExecuteNonQuery();
        }
    }

    public int Count(string? scanner = null)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM calls" + (scanner is null ? "" : " WHERE scanner = $scanner");
            if (scanner is not null) cmd.Parameters.AddWithValue("$scanner", scanner);
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    private static LoggedCall Read(SqliteDataReader r)
    {
        string? S(string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : r.GetString(r.GetOrdinal(col));
        long? L(string col) => r.IsDBNull(r.GetOrdinal(col)) ? null : r.GetInt64(r.GetOrdinal(col));

        var call = new CallRecord(
            DateTimeOffset.Parse(S("start_utc")!, CultureInfo.InvariantCulture),
            S("end_utc") is { } end ? DateTimeOffset.Parse(end, CultureInfo.InvariantCulture) : null,
            S("system"), S("department"), S("channel"), S("tgid"), S("unit_id"), S("service"),
            L("freq_hz"), L("max_rssi") is { } rssi ? (int)rssi : null);
        return new LoggedCall(r.GetInt64(r.GetOrdinal("id")), S("scanner") ?? "", call, S("audio_path"), S("upload"), S("transcript"));
    }

    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private void Exec(string sql)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        lock (_lock) _db.Dispose();
    }
}

/// <summary>
/// A call's upload results as kept in calls.db: one line per service, "name TAB status".
/// <see cref="Describe"/> turns them into one line to show.
/// </summary>
public static class UploadText
{
    /// <summary>The text with <paramref name="target"/>'s line set to <paramref name="status"/>.</summary>
    public static string With(string? text, string target, string status)
    {
        var lines = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        var line = $"{target}\t{status.Replace('\n', ' ').Replace('\t', ' ')}";
        var at = lines.FindIndex(l => l.StartsWith(target + "\t", StringComparison.Ordinal));
        if (at >= 0) lines[at] = line;   // keeps each service where it first appeared
        else lines.Add(line);
        return string.Join('\n', lines);
    }

    /// <summary>"OpenMHz: sent  ·  Broadcastify Calls: failed (401 Unauthorized)", or "" when nothing was tried.</summary>
    public static string Describe(string? text) =>
        string.Join("  ·  ", (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t', 2) is [var t, var s] ? $"{t}: {s}" : l));
}
