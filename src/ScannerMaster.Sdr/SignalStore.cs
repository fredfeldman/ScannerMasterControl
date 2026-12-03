using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ScannerMaster.Sdr;

/// <summary>A sweep kept in the store: what was swept and how much was found.</summary>
public sealed record SavedSweep(long Id, DateTime Started, DateTime? Ended, string Source, long StartHz, long StopHz, double BinHz, string BandPlan, int Signals)
{
    public override string ToString() =>
        $"{Started:yyyy-MM-dd HH:mm} · {StartHz / 1e6:0.###}-{StopHz / 1e6:0.###} MHz · {Source} · {Signals} signal{(Signals == 1 ? "" : "s")}";
}

/// <summary>A found signal as kept in the store: the finder's measurements plus what the user added.</summary>
public sealed record SavedSignal(CandidateInfo Info, string Name, string Tone, string Heard, bool Digital, string? ClipPath);

/// <summary>
/// Sweeps and the signals found in them, in a small SQLite file (signals.db, next to calls.db), so a
/// long sweep can be looked at again later. One row per sweep, one row per signal per sweep.
/// Thread-safe: one connection under a lock.
/// </summary>
public sealed class SignalStore : IDisposable
{
    /// <summary>Sweeps kept; older ones are dropped when a new one starts.</summary>
    public const int Keep = 100;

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
    /// finished; null leaves its end time as it was.
    /// </summary>
    public void SaveSignals(long sweepId, IEnumerable<SavedSignal> signals, DateTime? ended = null)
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
                        visits, on_time_s, band, service, modulation, suggested, hint, status, name, tone, heard, digital, clip_path)
                    VALUES ($id, $ch, $meas, $bw, $peak, $snr, $first, $last, $hits, $on, $visits, $ontime, $band, $service, $mod, $sugg, $hint, $status,
                        $name, $tone, $heard, $digital, $clip);
                    """;
                string[] names = ["$id", "$ch", "$meas", "$bw", "$peak", "$snr", "$first", "$last", "$hits", "$on", "$visits", "$ontime", "$band", "$service",
                    "$mod", "$sugg", "$hint", "$status", "$name", "$tone", "$heard", "$digital", "$clip"];
                var p = names.Select(n => ins.Parameters.Add(new SqliteParameter { ParameterName = n })).ToArray();
                foreach (var s in signals)
                {
                    var c = s.Info;
                    object?[] values = [sweepId, c.ChannelHz, c.MeasuredHz, c.BandwidthHz, c.PeakDb, c.SnrDb, Iso(c.FirstSeen), Iso(c.LastSeen), c.Hits, c.OnVisits,
                        c.Visits, c.OnTime.TotalSeconds, c.Band, c.Service, c.Modulation, c.SuggestedName, c.Hint, c.Status.ToString(),
                        s.Name, s.Tone, s.Heard, s.Digital ? 1 : 0, s.ClipPath];
                    for (var i = 0; i < p.Length; i++) p[i].Value = values[i] ?? DBNull.Value;
                    ins.ExecuteNonQuery();
                    count++;
                }
            }
            using (var upd = _db.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE sweeps SET signals = $n, ended = COALESCE($ended, ended) WHERE id = $id;";
                upd.Parameters.AddWithValue("$n", count);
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
            cmd.CommandText = "SELECT id, started, ended, source, start_hz, stop_hz, bin_hz, band_plan, signals FROM sweeps ORDER BY id DESC;";
            using var r = cmd.ExecuteReader();
            var list = new List<SavedSweep>();
            while (r.Read())
                list.Add(new SavedSweep(r.GetInt64(0), Parse(r.GetString(1)), r.IsDBNull(2) ? null : Parse(r.GetString(2)), r.GetString(3),
                    r.GetInt64(4), r.GetInt64(5), r.GetDouble(6), r.GetString(7), r.GetInt32(8)));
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
                       modulation, suggested, hint, status, name, tone, heard, digital, clip_path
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
                    Enum.TryParse<CandidateStatus>(r.GetString(16), out var st) ? st : CandidateStatus.New);
                list.Add(new SavedSignal(info, r.GetString(17), r.GetString(18), r.GetString(19), r.GetInt32(20) != 0, r.IsDBNull(21) ? null : r.GetString(21)));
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
