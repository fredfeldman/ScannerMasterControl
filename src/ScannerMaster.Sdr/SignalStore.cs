using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ScannerMaster.Sdr;

/// <summary>A sweep kept in the store: what was swept and how much was found.</summary>
public sealed record SavedSweep(long Id, DateTime Started, DateTime? Ended, string Source, long StartHz, long StopHz, double BinHz, string BandPlan, int Signals)
{
    /// <summary>Times of the first and last rows (the time watched; for a replayed CSV, the recording's own times).</summary>
    public DateTime? FirstRow { get; init; }
    public DateTime? LastRow { get; init; }

    public override string ToString() =>
        $"{Started:yyyy-MM-dd HH:mm} · {StartHz / 1e6:0.###}-{StopHz / 1e6:0.###} MHz · {Source} · {Signals} signal{(Signals == 1 ? "" : "s")}";
}

/// <summary>A found signal as kept in the store: the finder's measurements plus what the user added.</summary>
public sealed record SavedSignal(CandidateInfo Info, string Name, string Tone, string Heard, bool Digital, string? ClipPath, string Classified = "");

/// <summary>
/// Sweeps and the signals found in them, in a small SQLite file (signals.db, next to calls.db), so a
/// long sweep can be looked at again later. One row per sweep, one row per signal per sweep.
/// Thread-safe: one connection under a lock.
/// </summary>
public sealed class SignalStore : IDisposable
{
    /// <summary>Sweeps kept; older ones are dropped when a new one starts.</summary>
    public const int Keep = 500;

    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public SignalStore(string path)
    {
        FilePath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON;");
        Exec("""
            CREATE TABLE IF NOT EXISTS sweeps (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                started     TEXT NOT NULL,
                ended       TEXT,
                source      TEXT NOT NULL,
                start_hz    INTEGER NOT NULL,
                stop_hz     INTEGER NOT NULL,
                bin_hz      REAL NOT NULL,
                band_plan   TEXT NOT NULL,
                signals     INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS signals (
                sweep_id     INTEGER NOT NULL REFERENCES sweeps(id) ON DELETE CASCADE,
                channel_hz   INTEGER NOT NULL,
                measured_hz  INTEGER NOT NULL,
                bandwidth_hz REAL NOT NULL,
                peak_db      REAL NOT NULL,
                snr_db       REAL NOT NULL,
                first_seen   TEXT NOT NULL,
                last_seen    TEXT NOT NULL,
                hits         INTEGER NOT NULL,
                on_visits    INTEGER NOT NULL,
                visits       INTEGER NOT NULL,
                on_time_s    REAL NOT NULL,
                band         TEXT NOT NULL,
                service      TEXT NOT NULL,
                modulation   TEXT NOT NULL,
                suggested    TEXT NOT NULL,
                hint         TEXT NOT NULL,
                status       TEXT NOT NULL,
                name         TEXT NOT NULL,
                tone         TEXT NOT NULL,
                heard        TEXT NOT NULL,
                digital      INTEGER NOT NULL,
                clip_path    TEXT,
                PRIMARY KEY (sweep_id, channel_hz)
            );
            """);
        // Added in 1.14: on-air periods and the time watched.
        AddColumn("signals", "activity", "BLOB");
        AddColumn("signals", "revisit_s", "REAL NOT NULL DEFAULT 0");
        AddColumn("signals", "level_spread_db", "REAL NOT NULL DEFAULT -1");
        AddColumn("sweeps", "first_row", "TEXT");
        AddColumn("sweeps", "last_row", "TEXT");
        // Added in 1.23: what the SDR made of the signal (Classify).
        AddColumn("signals", "classified", "TEXT NOT NULL DEFAULT ''");
    }

    private void AddColumn(string table, string column, string type)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}';";
        if ((long)cmd.ExecuteScalar()! == 0) Exec($"ALTER TABLE {table} ADD COLUMN {column} {type};");
    }

    /// <summary>On-air periods as bytes: per period, the start (ticks, 8 bytes) and the length in ms (4 bytes).</summary>
    public static byte[] EncodePeriods(IReadOnlyList<OnPeriod> periods)
    {
        var bytes = new byte[periods.Count * 12];
        for (var i = 0; i < periods.Count; i++)
        {
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 12, 8), periods[i].Start.Ticks);
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 12 + 8, 4), (int)Math.Clamp(periods[i].Length.TotalMilliseconds, 0, int.MaxValue));
        }
        return bytes;
    }

    public static OnPeriod[] DecodePeriods(byte[]? bytes)
    {
        if (bytes is null) return [];
        var result = new OnPeriod[bytes.Length / 12];
        for (var i = 0; i < result.Length; i++)
        {
            var start = new DateTime(BitConverter.ToInt64(bytes, i * 12));
            result[i] = new OnPeriod(start, start.AddMilliseconds(BitConverter.ToInt32(bytes, i * 12 + 8)));
        }
        return result;
    }

    public string FilePath { get; }

    /// <summary>Records a new sweep and returns its id. Drops the oldest sweeps beyond <see cref="Keep"/>.</summary>
    public long BeginSweep(DateTime started, string source, SweepSettings sweep, string bandPlan)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO sweeps (started, source, start_hz, stop_hz, bin_hz, band_plan) VALUES ($started, $source, $start, $stop, $bin, $plan);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$started", Iso(started));
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$start", sweep.StartHz);
            cmd.Parameters.AddWithValue("$stop", sweep.StopHz);
            cmd.Parameters.AddWithValue("$bin", sweep.BinHz);
            cmd.Parameters.AddWithValue("$plan", bandPlan);
            var id = (long)cmd.ExecuteScalar()!;
            using var prune = _db.CreateCommand();
            prune.CommandText = "DELETE FROM sweeps WHERE id NOT IN (SELECT id FROM sweeps ORDER BY id DESC LIMIT $keep);";
            prune.Parameters.AddWithValue("$keep", Keep);
            prune.ExecuteNonQuery();
            return id;
        }
    }

    /// <summary>
    /// Replaces a sweep's signals with <paramref name="signals"/>. <paramref name="ended"/> marks the sweep
    /// finished; null leaves its end time as it was. <paramref name="watched"/> is the first and latest row time.
    /// </summary>
    public void SaveSignals(long sweepId, IEnumerable<SavedSignal> signals, DateTime? ended = null, (DateTime First, DateTime Last)? watched = null)
    {
        lock (_lock)
        {
            using var tx = _db.BeginTransaction();
            using (var del = _db.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM signals WHERE sweep_id = $id;";
                del.Parameters.AddWithValue("$id", sweepId);
                del.ExecuteNonQuery();
            }
            var count = 0;
            using (var ins = _db.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT OR REPLACE INTO signals (sweep_id, channel_hz, measured_hz, bandwidth_hz, peak_db, snr_db, first_seen, last_seen, hits, on_visits,
                        visits, on_time_s, band, service, modulation, suggested, hint, status, name, tone, heard, digital, clip_path, activity, revisit_s, level_spread_db, classified)
                    VALUES ($id, $ch, $meas, $bw, $peak, $snr, $first, $last, $hits, $on, $visits, $ontime, $band, $service, $mod, $sugg, $hint, $status,
                        $name, $tone, $heard, $digital, $clip, $activity, $revisit, $spread, $classified);
                    """;
                string[] names = ["$id", "$ch", "$meas", "$bw", "$peak", "$snr", "$first", "$last", "$hits", "$on", "$visits", "$ontime", "$band", "$service",
                    "$mod", "$sugg", "$hint", "$status", "$name", "$tone", "$heard", "$digital", "$clip", "$activity", "$revisit", "$spread", "$classified"];
                var p = names.Select(n => ins.Parameters.Add(new SqliteParameter { ParameterName = n })).ToArray();
                foreach (var s in signals)
                {
                    var c = s.Info;
                    object?[] values = [sweepId, c.ChannelHz, c.MeasuredHz, c.BandwidthHz, c.PeakDb, c.SnrDb, Iso(c.FirstSeen), Iso(c.LastSeen), c.Hits, c.OnVisits,
                        c.Visits, c.OnTime.TotalSeconds, c.Band, c.Service, c.Modulation, c.SuggestedName, c.Hint, c.Status.ToString(),
                        s.Name, s.Tone, s.Heard, s.Digital ? 1 : 0, s.ClipPath, EncodePeriods(c.Periods), c.Revisit.TotalSeconds, c.LevelSpreadDb, s.Classified];
                    for (var i = 0; i < p.Length; i++) p[i].Value = values[i] ?? DBNull.Value;
                    ins.ExecuteNonQuery();
                    count++;
                }
            }
            using (var upd = _db.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE sweeps SET signals = $n, ended = COALESCE($ended, ended), first_row = COALESCE($firstRow, first_row),
                        last_row = COALESCE($lastRow, last_row) WHERE id = $id;
                    """;
                upd.Parameters.AddWithValue("$n", count);
                upd.Parameters.AddWithValue("$firstRow", watched is { } w1 ? Iso(w1.First) : DBNull.Value);
                upd.Parameters.AddWithValue("$lastRow", watched is { } w2 ? Iso(w2.Last) : DBNull.Value);
                upd.Parameters.AddWithValue("$ended", ended is { } e ? Iso(e) : DBNull.Value);
                upd.Parameters.AddWithValue("$id", sweepId);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>The kept sweeps, newest first.</summary>
    public IReadOnlyList<SavedSweep> ListSweeps()
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT id, started, ended, source, start_hz, stop_hz, bin_hz, band_plan, signals, first_row, last_row FROM sweeps ORDER BY id DESC;";
            using var r = cmd.ExecuteReader();
            var list = new List<SavedSweep>();
            while (r.Read())
                list.Add(new SavedSweep(r.GetInt64(0), Parse(r.GetString(1)), r.IsDBNull(2) ? null : Parse(r.GetString(2)), r.GetString(3),
                    r.GetInt64(4), r.GetInt64(5), r.GetDouble(6), r.GetString(7), r.GetInt32(8))
                {
                    FirstRow = r.IsDBNull(9) ? null : Parse(r.GetString(9)),
                    LastRow = r.IsDBNull(10) ? null : Parse(r.GetString(10)),
                });
            return list;
        }
    }

    public IReadOnlyList<SavedSignal> LoadSignals(long sweepId)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT channel_hz, measured_hz, bandwidth_hz, peak_db, snr_db, first_seen, last_seen, hits, on_visits, visits, on_time_s, band, service,
                       modulation, suggested, hint, status, name, tone, heard, digital, clip_path, activity, revisit_s, level_spread_db, classified
                FROM signals WHERE sweep_id = $id ORDER BY channel_hz;
                """;
            cmd.Parameters.AddWithValue("$id", sweepId);
            using var r = cmd.ExecuteReader();
            var list = new List<SavedSignal>();
            while (r.Read())
            {
                var info = new CandidateInfo(r.GetInt64(0), r.GetInt64(1), r.GetDouble(2), (float)r.GetDouble(3), (float)r.GetDouble(4),
                    Parse(r.GetString(5)), Parse(r.GetString(6)), r.GetInt32(7), r.GetInt32(8), r.GetInt32(9), TimeSpan.FromSeconds(r.GetDouble(10)),
                    IsOn: false, r.GetString(11), r.GetString(12), r.GetString(13), r.GetString(14), r.GetString(15),
                    Enum.TryParse<CandidateStatus>(r.GetString(16), out var st) ? st : CandidateStatus.New)
                {
                    Periods = DecodePeriods(r.IsDBNull(22) ? null : (byte[])r.GetValue(22)),
                    Revisit = TimeSpan.FromSeconds(r.GetDouble(23)),
                    LevelSpreadDb = (float)r.GetDouble(24),
                };
                list.Add(new SavedSignal(info, r.GetString(17), r.GetString(18), r.GetString(19), r.GetInt32(20) != 0, r.IsDBNull(21) ? null : r.GetString(21), r.GetString(25)));
            }
            return list;
        }
    }

    public void DeleteSweep(long sweepId)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM sweeps WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", sweepId);
            cmd.ExecuteNonQuery();
        }
    }

    private static string Iso(DateTime t) => t.ToString("o", CultureInfo.InvariantCulture);
    private static DateTime Parse(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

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
