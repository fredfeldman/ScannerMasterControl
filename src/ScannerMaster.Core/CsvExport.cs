using System.Globalization;

namespace ScannerMaster.Core;

/// <summary>Writes logged calls as RFC 4180 CSV (local times, opens cleanly in Excel).</summary>
public static class CsvExport
{
    public const string Header =
        "start_local,end_local,seconds,scanner,system,department,channel,tgid,unit_id,service,frequency_mhz,max_rssi_dbm,audio_file";

    public static int Write(TextWriter w, IEnumerable<LoggedCall> calls)
    {
        w.WriteLine(Header);
        var n = 0;
        foreach (var lc in calls)
        {
            var c = lc.Call;
            w.WriteLine(string.Join(',',
                c.Start.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                c.End?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "",
                c.Duration?.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) ?? "",
                Field(lc.Scanner), Field(c.System), Field(c.Department), Field(c.Channel),
                Field(c.TalkgroupId), Field(c.UnitId), Field(c.ServiceType),
                c.FrequencyHz is { } hz ? (hz / 1e6).ToString("F5", CultureInfo.InvariantCulture) : "",
                c.MaxRssi?.ToString(CultureInfo.InvariantCulture) ?? "",
                Field(lc.AudioPath)));
            n++;
        }
        return n;
    }

    /// <summary>Quotes when needed; also neutralises leading =+-@ so spreadsheets don't run it as a formula.</summary>
    public static string Field(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s[0] is '=' or '+' or '-' or '@' && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            s = "'" + s;
        return s.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }
}
