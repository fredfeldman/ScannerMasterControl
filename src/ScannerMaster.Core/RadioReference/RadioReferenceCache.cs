using System.Text.Json;

namespace ScannerMaster.Core.RadioReference;

/// <summary>
/// Keeps RadioReference replies on disk (radioreference-cache.json in the data folder) so looking up a sweep again
/// doesn't ask the service again. Entries expire after the age the caller gives; nothing private (no login) is stored.
/// </summary>
public sealed class RadioReferenceCache
{
    private sealed record Entry(DateTime Fetched, JsonElement Value);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly string? _path;
    private readonly Func<DateTime> _now;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private bool _dirty;

    /// <summary>A cache kept in <paramref name="path"/>, or only in memory when it is null.</summary>
    public RadioReferenceCache(string? path, Func<DateTime>? now = null)
    {
        _path = path;
        _now = now ?? (() => DateTime.UtcNow);
        if (path is null || !File.Exists(path)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path), Json);
            if (saved is not null)
                foreach (var (k, v) in saved) _entries[k] = v;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"RadioReference cache not read ({ex.Message}); starting a new one.");
        }
    }

    public static string DefaultPath => Path.Combine(AppPaths.DataFolder, "radioreference-cache.json");

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    /// <summary>The cached value for <paramref name="key"/> if younger than <paramref name="maxAge"/>, else fetches and keeps it.</summary>
    public async Task<T> GetAsync<T>(string key, TimeSpan maxAge, Func<Task<T>> fetch, bool refresh = false)
    {
        if (!refresh)
        {
            Entry? e;
            lock (_lock) _entries.TryGetValue(key, out e);
            if (e is not null && _now() - e.Fetched < maxAge)
            {
                try
                {
                    if (e.Value.Deserialize<T>(Json) is { } cached) return cached;
                }
                catch (JsonException)
                {
                    // Written by an older version in another shape: fetch again.
                }
            }
        }
        var value = await fetch().ConfigureAwait(false);
        lock (_lock)
        {
            _entries[key] = new Entry(_now(), JsonSerializer.SerializeToElement(value, Json));
            _dirty = true;
        }
        return value;
    }

    /// <summary>Forgets everything (the file too, on the next <see cref="Save"/>).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _dirty = true;
        }
    }

    /// <summary>Writes the cache if it changed, dropping entries older than <paramref name="keep"/> (default 90 days).</summary>
    public void Save(TimeSpan? keep = null)
    {
        if (_path is null) return;
        string text;
        lock (_lock)
        {
            if (!_dirty) return;
            var cutoff = _now() - (keep ?? TimeSpan.FromDays(90));
            foreach (var k in _entries.Where(x => x.Value.Fetched < cutoff).Select(x => x.Key).ToList()) _entries.Remove(k);
            text = JsonSerializer.Serialize(_entries, Json);
            _dirty = false;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"RadioReference cache not saved: {ex.Message}");
        }
    }
}
