using System.Globalization;
using Microsoft.Data.Sqlite;
using ScannerMaster.Aprs;

namespace ScannerMaster.Core;

/// <summary>A received APRS packet as stored: when, by which scanner and on what channel, plus the decoded packet.</summary>
public sealed record LoggedAprs(long Id, DateTimeOffset Time, string Scanner, string Channel, AprsPacket Packet)
{
    public string Tnc2 => $"{Packet.Source}>{Packet.Destination}{(Packet.Path.Length > 0 ? "," + Packet.Path : "")}:{Packet.Info}";
}

/// <summary>
/// SQLite log of decoded APRS packets (aprs.db beside the call log). Thread-safe: one connection under a lock.
/// Packets are stored raw and re-parsed on read, so parser improvements apply to old packets too.
/// </summary>
public sealed class AprsLog : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public string FilePath { get; }

    public AprsLog(string? path = null)
    {
        FilePath = path ?? AppPaths.AprsLogFile;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = FilePath, Pooling = false }.ToString());
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("""
            CREATE TABLE IF NOT EXISTS packets (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                time_utc  TEXT NOT NULL,
                scanner   TEXT NOT NULL,
                channel   TEXT,
                source    TEXT NOT NULL,
                dest      TEXT NOT NULL,
                path      TEXT,
                info      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_packets_time ON packets(time_utc);
            CREATE INDEX IF NOT EXISTS ix_packets_source ON packets(source, time_utc);
            """);
    }

    public LoggedAprs Add(DateTimeOffset time, string scanner, string channel, AprsPacket packet)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO packets (time_utc, scanner, channel, source, dest, path, info)
                VALUES ($t, $scanner, $channel, $src, $dest, $path, $info);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$t", Iso(time));
            cmd.Parameters.AddWithValue("$scanner", scanner);
            cmd.Parameters.AddWithValue("$channel", channel);
            cmd.Parameters.AddWithValue("$src", packet.Source);
            cmd.Parameters.AddWithValue("$dest", packet.Destination);
            cmd.Parameters.AddWithValue("$path", packet.Path);
            cmd.Parameters.AddWithValue("$info", packet.Info);
            var id = (long)cmd.ExecuteScalar()!;
            return new LoggedAprs(id, time, scanner, channel, packet);
        }
    }

    /// <summary>Newest first. <paramref name="filter"/> matches the sender, destination, path or info text (case-insensitive).</summary>
    public IReadOnlyList<LoggedAprs> Query(string? filter = null, int? limit = 1000)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            var where = "";
            if (!string.IsNullOrWhiteSpace(filter))
            {
                where = @" WHERE source LIKE $f ESCAPE '\' OR dest LIKE $f ESCAPE '\' OR path LIKE $f ESCAPE '\' OR info LIKE $f ESCAPE '\' OR scanner LIKE $f ESCAPE '\'";
                var escaped = filter.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
                cmd.Parameters.AddWithValue("$f", $"%{escaped}%");
            }
            cmd.CommandText = "SELECT id, time_utc, scanner, channel, source, dest, path, info FROM packets" + where +
                              " ORDER BY time_utc DESC, id DESC" + (limit is { } n ? $" LIMIT {n}" : "");
            var result = new List<LoggedAprs>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var packet = AprsPacket.Parse(r.GetString(4), r.GetString(5), r.IsDBNull(6) ? "" : r.GetString(6), r.GetString(7));
                result.Add(new LoggedAprs(r.GetInt64(0), DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture),
                    r.GetString(2), r.IsDBNull(3) ? "" : r.GetString(3), packet));
            }
            return result;
        }
    }

    public int Count()
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM packets";
            return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
    }

    public void Clear()
    {
        lock (_lock) Exec("DELETE FROM packets;");
    }

    /// <summary>RFC 4180 CSV, local times, one row per packet.</summary>
    public static int WriteCsv(TextWriter w, IEnumerable<LoggedAprs> packets)
    {
        w.WriteLine("time_local,scanner,channel,from,to,path,type,station,latitude,longitude,symbol,speed_kn,course,altitude_ft,comment,addressee,message,weather,raw");
        var n = 0;
        foreach (var lp in packets)
        {
            var p = lp.Packet;
            string Num(double? v, string f) => v?.ToString(f, CultureInfo.InvariantCulture) ?? "";
            w.WriteLine(string.Join(',',
                lp.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                CsvExport.Field(lp.Scanner), CsvExport.Field(lp.Channel), CsvExport.Field(p.Source), CsvExport.Field(p.Destination),
                CsvExport.Field(p.Path), p.Type, CsvExport.Field(p.Station),
                Num(p.Latitude, "F6"), Num(p.Longitude, "F6"), CsvExport.Field(p.SymbolName),
                Num(p.SpeedKnots, "F0"), p.Course?.ToString(CultureInfo.InvariantCulture) ?? "", p.AltitudeFeet?.ToString(CultureInfo.InvariantCulture) ?? "",
                CsvExport.Field(p.Comment), CsvExport.Field(p.Addressee), CsvExport.Field(p.MessageText), CsvExport.Field(p.Weather),
                CsvExport.Field(lp.Tnc2)));
            n++;
        }
        return n;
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
