using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;

namespace ScannerMaster.Core;

/// <summary>Where finished calls can be sent.</summary>
public enum UploadKind
{
    /// <summary>A self-hosted rdio-scanner server (its /api/call-upload, with an API key made in its admin page).</summary>
    RdioScanner,

    /// <summary>OpenMHz (api.openmhz.com/{short name}/upload, with the system's API key).</summary>
    OpenMhz,

    /// <summary>Broadcastify Calls (needs a Calls system ID and API key from Broadcastify).</summary>
    Broadcastify,
}

/// <summary>
/// One finished call to upload: its recording and what the scanner said about it. <see cref="Talkgroup"/> is null for
/// a conventional call until a target gives it the channel number set up at that service (<see cref="UploadTarget.Resolve"/>).
/// <see cref="CallId"/> is its row in the call log, where the upload's outcome is recorded.
/// </summary>
public sealed record UploadCall(
    string AudioPath,
    DateTimeOffset Start,
    double Seconds,
    long? Talkgroup,
    long? Unit,
    long? FrequencyHz,
    string? System,
    string? TalkgroupLabel,
    string Scanner,
    long? CallId = null)
{
    /// <summary>Trunked (has a talkgroup number) rather than conventional.</summary>
    public bool IsTrunked => Talkgroup is not null;

    /// <summary>"TG 1234" or "154.4300 MHz", for the upload log.</summary>
    public string What => Talkgroup is { } tg ? $"TG {tg}" : FrequencyHz is { } f ? $"{f / 1e6:0.0000} MHz" : "call";

    /// <summary>The call as an upload, or null when it has no recording.</summary>
    public static UploadCall? From(string scanner, string? audioPath, DateTimeOffset start, DateTimeOffset? end,
        string? system, string? talkgroupId, string? talkgroupLabel, string? unitId, long? frequencyHz, long? callId = null)
    {
        if (string.IsNullOrEmpty(audioPath)) return null;
        long? tg = TryNumber(talkgroupId, out var t) ? t : null;
        long? unit = TryNumber(unitId, out var u) ? u : null;
        var seconds = end is { } e ? Math.Max(0, (e - start).TotalSeconds) : 0;
        return new UploadCall(audioPath, start, seconds, tg, unit, frequencyHz, system, talkgroupLabel, scanner, callId);
    }

    private static bool TryNumber(string? text, out long value) =>
        long.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
}

/// <summary>One upload destination as the user set it up.</summary>
public sealed record UploadTarget(
    UploadKind Kind,
    bool Enabled,
    string Url,
    string ApiKey,
    string SystemId,
    string Systems = "",
    string Talkgroups = "",
    string Channels = "")
{
    public const string DefaultOpenMhzServer = "https://api.openmhz.com";
    public const string BroadcastifyUrl = "https://api.broadcastify.com/call-upload";

    /// <summary>
    /// Whether the call belongs here: its system is one listed (or none are), and, for a trunked call, so is its
    /// talkgroup; a conventional call needs its frequency in <see cref="Channels"/>.
    /// </summary>
    public bool Wants(UploadCall call) => Resolve(call) is not null;

    /// <summary>
    /// The call as this target sends it (a conventional call gets the channel number from <see cref="Channels"/>),
    /// or null when this target doesn't want it.
    /// </summary>
    public UploadCall? Resolve(UploadCall call)
    {
        if (!Enabled) return null;
        var systems = Systems.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (systems.Length > 0 && !systems.Any(s => string.Equals(s, call.System?.Trim(), StringComparison.OrdinalIgnoreCase)))
            return null;
        if (!call.IsTrunked)
            return ChannelMap.Find(Channels, call.FrequencyHz) is { } channel ? call with { Talkgroup = channel } : null;
        // An empty list means every talkgroup; one that was filled in but can't be read means none (never "all" by mistake).
        if (string.IsNullOrWhiteSpace(Talkgroups)) return call;
        var ranges = TalkgroupFilter.Parse(Talkgroups, out var bad);
        return bad.Count == 0 && ranges.Any(r => call.Talkgroup >= r.From && call.Talkgroup <= r.To) ? call : null;
    }

    /// <summary>What is missing before this can upload, or null when it is ready.</summary>
    public string? Problem() => Kind switch
    {
        _ when string.IsNullOrWhiteSpace(ApiKey) => "needs an API key",
        UploadKind.RdioScanner when !Uri.TryCreate(Url, UriKind.Absolute, out _) => "needs the server's address, e.g. http://192.168.1.20:3000",
        UploadKind.RdioScanner when !long.TryParse(SystemId, out _) => "needs the rdio-scanner system ID (a number)",
        UploadKind.OpenMhz when string.IsNullOrWhiteSpace(SystemId) => "needs the OpenMHz system short name",
        UploadKind.Broadcastify when !long.TryParse(SystemId, out _) => "needs the Broadcastify Calls system ID (a number)",
        _ when TalkgroupProblem() is { } p => p,
        _ when ChannelProblem() is { } p => p,
        _ => null,
    };

    private string? ChannelProblem()
    {
        if (string.IsNullOrWhiteSpace(Channels)) return null;
        ChannelMap.Parse(Channels, out var bad);
        return bad.Count == 0
            ? null
            : $"can't read the channel list ({string.Join(", ", bad.Take(3).Select(b => $"\"{b}\""))}): write frequency=number, e.g. 154.430=1, 155.100=2";
    }

    private string? TalkgroupProblem()
    {
        if (string.IsNullOrWhiteSpace(Talkgroups)) return null;
        TalkgroupFilter.Parse(Talkgroups, out var bad);
        return bad.Count == 0
            ? null
            : $"can't read the talkgroup list ({string.Join(", ", bad.Take(3).Select(b => $"\"{b}\""))}): use decimal talkgroup numbers and ranges, e.g. 1000, 1200..1299";
    }

    public string Name => Kind switch
    {
        UploadKind.RdioScanner => "rdio-scanner",
        UploadKind.OpenMhz => "OpenMHz",
        _ => "Broadcastify Calls",
    };
}

/// <summary>
/// Conventional channels for an upload service, written "154.430=1, 155.100=2": each frequency (MHz) and the number
/// the service knows that channel by (a Broadcastify Calls slot, or the talkgroup set up for it in rdio-scanner or
/// OpenMHz). The services only take conventional calls on channels set up there first.
/// </summary>
public static class ChannelMap
{
    /// <summary>How far a call's frequency may be from the one written (the scanner rounds to its step).</summary>
    public const long ToleranceHz = 1_000;

    public static List<(long Hz, long Channel)> Parse(string? text, out List<string> unreadable)
    {
        var list = new List<(long, long)>();
        unreadable = [];
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var part in text.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split(['=', ':'], 2, StringSplitOptions.TrimEntries);
            if (bits.Length == 2
                && double.TryParse(bits[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz) && mhz is > 0 and < 100_000
                && long.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out var channel))
                list.Add(((long)Math.Round(mhz * 1e6), channel));
            else
                unreadable.Add(part);
        }
        return list;
    }

    /// <summary>The channel number for <paramref name="hz"/>, or null when it isn't listed (or the list can't be read).</summary>
    public static long? Find(string? text, long? hz)
    {
        if (hz is not { } f || string.IsNullOrWhiteSpace(text)) return null;
        var map = Parse(text, out var bad);
        if (bad.Count > 0) return null;
        foreach (var (at, channel) in map)
            if (Math.Abs(at - f) <= ToleranceHz) return channel;
        return null;
    }
}

/// <summary>Talkgroup lists written "1000, 1200..1299, 3000-3010".</summary>
public static class TalkgroupFilter
{
    public static List<(long From, long To)> Parse(string? text) => Parse(text, out _);

    /// <summary>The ranges written, and in <paramref name="unreadable"/> the pieces that aren't talkgroup numbers or ranges.</summary>
    public static List<(long From, long To)> Parse(string? text, out List<string> unreadable)
    {
        var list = new List<(long, long)>();
        unreadable = [];
        if (string.IsNullOrWhiteSpace(text)) return list;
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*(\.\.|-)\s*", "$1");   // "1200 - 1299" reads as one range
        foreach (var part in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split(["..", "-"], 2, StringSplitOptions.TrimEntries);
            if (!long.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from)) { unreadable.Add(part); continue; }
            var to = from;
            if (bits.Length == 2 && !long.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out to)) { unreadable.Add(part); continue; }
            list.Add(from <= to ? (from, to) : (to, from));
        }
        return list;
    }
}

/// <summary>
/// The HTTP requests each service expects (the same fields trunk-recorder's uploaders send). rdio-scanner takes the
/// WAV as it is; OpenMHz and Broadcastify want AAC in an M4A file.
/// </summary>
public static class UploadRequests
{
    public static HttpRequestMessage RdioScanner(UploadTarget t, UploadCall c, byte[] wav)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(t.ApiKey), "key" },
            { new StringContent(t.SystemId.Trim()), "system" },
            { new StringContent(Num(c.Talkgroup ?? 0)), "talkgroup" },
            { new StringContent(Num(c.Start.ToUnixTimeSeconds())), "dateTime" },
        };
        if (c.FrequencyHz is { } f) form.Add(new StringContent(Num(f)), "frequency");
        if (c.Unit is { } u) form.Add(new StringContent(Num(u)), "source");
        if (!string.IsNullOrWhiteSpace(c.System)) form.Add(new StringContent(c.System), "systemLabel");
        if (!string.IsNullOrWhiteSpace(c.TalkgroupLabel)) form.Add(new StringContent(c.TalkgroupLabel), "talkgroupLabel");
        var name = Path.GetFileName(c.AudioPath);
        form.Add(new StringContent(name), "audioName");
        form.Add(new StringContent("audio/wav"), "audioType");
        form.Add(File(wav, "audio/wav"), "audio", name);
        return new HttpRequestMessage(HttpMethod.Post, t.Url.TrimEnd('/') + "/api/call-upload") { Content = form };
    }

    public static HttpRequestMessage OpenMhz(UploadTarget t, UploadCall c, byte[] m4a)
    {
        var server = string.IsNullOrWhiteSpace(t.Url) ? UploadTarget.DefaultOpenMhzServer : t.Url.TrimEnd('/');
        var start = c.Start.ToUnixTimeSeconds();
        var form = new MultipartFormDataContent
        {
            { new StringContent(t.ApiKey), "api_key" },
            { new StringContent(Num(c.Talkgroup ?? 0)), "talkgroup_num" },
            { new StringContent(Num(c.FrequencyHz ?? 0)), "freq" },
            { new StringContent(Num(start)), "start_time" },
            { new StringContent(Num(start + (long)Math.Ceiling(c.Seconds))), "stop_time" },
            { new StringContent(c.Seconds.ToString("0.###", CultureInfo.InvariantCulture)), "call_length" },
            { new StringContent("0"), "emergency" },
            { new StringContent("0"), "error_count" },
            { new StringContent("0"), "spike_count" },
            { new StringContent("[]"), "patch_list" },
            { new StringContent(SourceList(c)), "source_list" },
            { new StringContent("[]"), "freq_list" },
        };
        form.Add(File(m4a, "audio/aac"), "call", Path.ChangeExtension(Path.GetFileName(c.AudioPath), ".m4a"));
        return new HttpRequestMessage(HttpMethod.Post, $"{server}/{Uri.EscapeDataString(t.SystemId.Trim())}/upload") { Content = form };
    }

    private static string SourceList(UploadCall c) =>
        c.Unit is { } u ? JsonSerializer.Serialize(new[] { new { pos = 0.0, src = u, emergency = 0, signal_system = "", tag = "" } }) : "[]";

    /// <summary>Broadcastify's first step: describes the call and gets back "0 {url}" to PUT the audio to.</summary>
    public static HttpRequestMessage BroadcastifyStart(UploadTarget t, UploadCall c)
    {
        var form = new MultipartFormDataContent
        {
            { new StringContent(t.ApiKey), "apiKey" },
            { new StringContent(t.SystemId.Trim()), "systemId" },
            { new StringContent(c.Seconds.ToString("0.##", CultureInfo.InvariantCulture)), "callDuration" },
            { new StringContent(Num(c.Start.ToUnixTimeSeconds())), "ts" },
            { new StringContent(Num(c.Talkgroup ?? 0)), "tg" },
            { new StringContent(Num(c.Unit ?? 0)), "src" },
            { new StringContent(((c.FrequencyHz ?? 0) / 1e6).ToString("0.######", CultureInfo.InvariantCulture)), "freq" },
            { new StringContent("m4a"), "enc" },
        };
        return new HttpRequestMessage(HttpMethod.Post, string.IsNullOrWhiteSpace(t.Url) ? UploadTarget.BroadcastifyUrl : t.Url) { Content = form };
    }

    /// <summary>The URL from Broadcastify's reply, or null with what it said instead.</summary>
    public static string? BroadcastifyUploadUrl(string reply, out string message)
    {
        reply = reply.Trim();
        message = reply;
        var space = reply.IndexOf(' ');
        if (space > 0 && reply[..space] == "0" && Uri.TryCreate(reply[(space + 1)..].Trim(), UriKind.Absolute, out var url))
            return url.ToString();
        // "1 SKIPPED---ALREADY-RECEIVED-THIS-CALL" and the like: another uploader sent it first.
        return null;
    }

    public static HttpRequestMessage BroadcastifyAudio(string url, byte[] m4a) =>
        new(HttpMethod.Put, url) { Content = File(m4a, "audio/aac") };

    private static ByteArrayContent File(byte[] data, string type)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return content;
    }

    private static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Sends finished calls to the user's upload targets in the background, one at a time, retrying a failed upload
/// up to three times (after 10 s, 1 min, 5 min). Calls that arrive while the queue is full (500) are counted as
/// failed and not sent.
/// </summary>
public sealed class CallUploader : IAsyncDisposable
{
    private static readonly TimeSpan[] RetryAfter = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    private readonly HttpClient _http;
    private readonly Func<string, CancellationToken, Task<byte[]>> _toM4a;
    // FullMode Wait: TryWrite then returns false when the queue is full (with DropWrite it returns true and drops the call).
    private readonly Channel<(UploadCall Call, UploadTarget Target, int Attempt)> _queue;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private volatile IReadOnlyList<UploadTarget> _targets = [];
    private int _sent, _failed, _pending;

    /// <param name="toM4a">Turns a WAV file into AAC in an M4A container (for OpenMHz and Broadcastify).</param>
    public CallUploader(HttpClient http, Func<string, CancellationToken, Task<byte[]>> toM4a, Func<TimeSpan, CancellationToken, Task>? delay = null,
        int capacity = 500)
    {
        _queue = Channel.CreateBounded<(UploadCall, UploadTarget, int)>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.Wait });
        _http = http;
        _toM4a = toM4a;
        _delay = delay ?? Task.Delay;
        _worker = Task.Run(WorkAsync);
    }

    /// <summary>Something worth showing the user ("OpenMHz: sent TG 1234", "Broadcastify Calls: 401 …").</summary>
    public event Action<string>? Log;

    /// <summary>Counts changed.</summary>
    public event Action? Changed;

    /// <summary>
    /// What happened to a call at one target, as it happens: "waiting", "sent", "trying again in 1 min (…)",
    /// "failed (…)", "skipped (…)". Raised on the uploader's thread.
    /// </summary>
    public event Action<UploadCall, UploadTarget, string>? Result;

    public int Sent => Volatile.Read(ref _sent);
    public int Failed => Volatile.Read(ref _failed);
    public int Pending => Volatile.Read(ref _pending);

    public IReadOnlyList<UploadTarget> Targets
    {
        get => _targets;
        set => _targets = value;
    }

    /// <summary>Queues the call for every enabled target that wants it; returns how many.</summary>
    public int Enqueue(UploadCall call)
    {
        int n = 0, dropped = 0;
        foreach (var t in _targets)
        {
            if (t.Problem() is not null || t.Resolve(call) is not { } sent) continue;
            if (!_queue.Writer.TryWrite((sent, t, 0)))
            {
                Interlocked.Increment(ref _failed);
                dropped++;
                Log?.Invoke($"{t.Name}: too many calls waiting; skipped {sent.What} at {sent.Start.ToLocalTime():HH:mm:ss}");
                Result?.Invoke(sent, t, "skipped (too many calls waiting)");
                continue;
            }
            Interlocked.Increment(ref _pending);
            Result?.Invoke(sent, t, "waiting");
            n++;
        }
        if (n > 0 || dropped > 0) Changed?.Invoke();
        return n;
    }

    /// <summary>
    /// Sends one call to <paramref name="target"/> straight away, outside the queue and without retrying, to check the
    /// address and key. Returns null when it went, otherwise what went wrong.
    /// </summary>
    public async Task<string?> TestAsync(UploadTarget target, UploadCall call, CancellationToken ct = default)
    {
        if (target.Problem() is { } p) return $"{target.Name} {p}";
        var sent = call.IsTrunked ? call : target.Resolve(call) ?? call with { Talkgroup = 0 };
        try
        {
            var error = await SendAsync(target, sent, ct);
            return error?.StartsWith("rejected: ", StringComparison.Ordinal) == true ? error["rejected: ".Length..] : error;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return $"can't reach the server ({ex.Message})";
        }
    }

    private async Task WorkAsync()
    {
        var ct = _cts.Token;
        try
        {
            await foreach (var (call, target, attempt) in _queue.Reader.ReadAllAsync(ct))
            {
                string? error;
                try
                {
                    error = await SendAsync(target, call, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    error = ex is HttpRequestException or TaskCanceledException ? $"can't reach the server ({ex.Message})" : ex.Message;
                }
                if (error is null)
                {
                    Interlocked.Increment(ref _sent);
                    Interlocked.Decrement(ref _pending);
                    Log?.Invoke($"{target.Name}: sent {call.What} ({call.Start.ToLocalTime():HH:mm:ss})");
                    Result?.Invoke(call, target, "sent");
                }
                else if (attempt < RetryAfter.Length && !error.StartsWith("rejected", StringComparison.Ordinal))
                {
                    Log?.Invoke($"{target.Name}: {error}; trying again in {Describe(RetryAfter[attempt])}");
                    Result?.Invoke(call, target, $"trying again in {Describe(RetryAfter[attempt])} ({error})");
                    _ = RetryLaterAsync(call, target, attempt + 1, RetryAfter[attempt], ct);
                }
                else
                {
                    Interlocked.Increment(ref _failed);
                    Interlocked.Decrement(ref _pending);
                    Log?.Invoke($"{target.Name}: gave up on {call.What} at {call.Start.ToLocalTime():HH:mm:ss}: {error}");
                    Result?.Invoke(call, target, $"failed ({(error.StartsWith("rejected: ", StringComparison.Ordinal) ? error["rejected: ".Length..] : error)})");
                }
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RetryLaterAsync(UploadCall call, UploadTarget target, int attempt, TimeSpan wait, CancellationToken ct)
    {
        try
        {
            await _delay(wait, ct);
            if (!_queue.Writer.TryWrite((call, target, attempt)))
            {
                Interlocked.Increment(ref _failed);
                Interlocked.Decrement(ref _pending);
                Result?.Invoke(call, target, "failed (too many calls waiting to try again)");
                Changed?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }

    private static string Describe(TimeSpan t) => t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";

    /// <summary>Sends one call; null when it went, otherwise why not ("rejected: …" isn't worth retrying).</summary>
    private async Task<string?> SendAsync(UploadTarget t, UploadCall c, CancellationToken ct)
    {
        if (!System.IO.File.Exists(c.AudioPath)) return "rejected: the recording has been deleted";
        switch (t.Kind)
        {
            case UploadKind.RdioScanner:
            {
                var wav = await System.IO.File.ReadAllBytesAsync(c.AudioPath, ct);
                using var res = await _http.SendAsync(UploadRequests.RdioScanner(t, c, wav), ct);
                return await ProblemAsync(res, ct);
            }
            case UploadKind.OpenMhz:
            {
                var m4a = await _toM4a(c.AudioPath, ct);
                using var res = await _http.SendAsync(UploadRequests.OpenMhz(t, c, m4a), ct);
                return await ProblemAsync(res, ct);
            }
            default:
            {
                string reply;
                using (var res = await _http.SendAsync(UploadRequests.BroadcastifyStart(t, c), ct))
                {
                    if (await ProblemAsync(res, ct) is { } p) return p;
                    reply = await res.Content.ReadAsStringAsync(ct);
                }
                if (UploadRequests.BroadcastifyUploadUrl(reply, out var message) is not { } url)
                    return message.Contains("SKIPPED", StringComparison.OrdinalIgnoreCase) ? null : $"rejected: {message}";
                var m4a = await _toM4a(c.AudioPath, ct);
                using var put = await _http.SendAsync(UploadRequests.BroadcastifyAudio(url, m4a), ct);
                return await ProblemAsync(put, ct);
            }
        }
    }

    private static async Task<string?> ProblemAsync(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return null;
        var body = "";
        try { body = (await res.Content.ReadAsStringAsync(ct)).Trim(); } catch { /* no body */ }
        if (body.Length > 200) body = body[..200] + "…";
        var text = $"{(int)res.StatusCode} {res.ReasonPhrase}{(body.Length > 0 ? ": " + body : "")}";
        // A wrong key, address or system won't come right by trying again.
        return res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest
            ? "rejected: " + text
            : text;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _cts.CancelAsync();
        try { await _worker; } catch { /* stopping */ }
        _cts.Dispose();
    }

    /// <summary>A short summary for the status line.</summary>
    public string Summary() => $"{Sent} sent, {Pending} waiting, {Failed} failed";
}
