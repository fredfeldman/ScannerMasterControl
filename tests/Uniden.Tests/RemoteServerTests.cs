using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ScannerMaster.Remote;

namespace Uniden.Tests;

internal sealed class FakeBackend : IRemoteBackend
{
    public List<(string Id, string Key, bool Long)> Keys { get; } = [];
    public List<(string Id, string Kind, int Value)> Levels { get; } = [];
    public List<(string Id, long Hz, string? Mode)> Tunes { get; } = [];

    /// <summary>Who is listening to scanner abc's audio now.</summary>
    public List<Action<ReadOnlyMemory<byte>, int>> AudioTaps { get; } = [];

    public Task<RemoteResult> TuneAsync(string scannerId, long hz, string? modulation)
    {
        lock (Tunes) Tunes.Add((scannerId, hz, modulation));
        return Task.FromResult(RemoteResult.Success("QSH,OK"));
    }

    public IDisposable? ListenToAudio(string scannerId, Action<ReadOnlyMemory<byte>, int> onAudio)
    {
        if (scannerId != "abc") return null;
        lock (AudioTaps) AudioTaps.Add(onAudio);
        return new Unsubscribe(() => { lock (AudioTaps) AudioTaps.Remove(onAudio); });
    }

    public void SendAudio(byte[] pcm, int rate)
    {
        Action<ReadOnlyMemory<byte>, int>[] taps;
        lock (AudioTaps) taps = [.. AudioTaps];
        foreach (var t in taps) t(pcm, rate);
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
    public string? RecordingPath { get; set; }

    public static RemoteScanner Scanner(string id, string name, bool rx = false) => new(
        id, name, "Connected", "SDS200 v1.23.01", true, rx, "Trunk Scan", "NorthTexasTrucked", "Dallas Fire Rescue",
        "DFD Fire 2", "TGID 32002", "UID 7011618", "Fire Dispatch", "770.69375 MHz NFM", "Site: Dallas Layer 1",
        "-105 dBm", 3, "PT1", "", 5, 2, false, false, false, false, false, "Audio off");

    public List<RemoteScanner> Scanners { get; } = [Scanner("abc", "SDS200"), Scanner("def", "Simulator")];

    public event Action? ScannersChanged;
    public event Action<RemoteCall>? CallLogged;
    public event Action<RemoteCall>? CallUpdated;
    public event Action<RemoteAlert>? Alert;

    public void RaiseCallUpdated(RemoteCall call) => CallUpdated?.Invoke(call);
    public void RaiseAlert(RemoteAlert alert) => Alert?.Invoke(alert);

    public Task<IReadOnlyList<RemoteScanner>> GetScannersAsync() => Task.FromResult<IReadOnlyList<RemoteScanner>>(Scanners.ToList());

    public Task<RemoteResult> PressKeyAsync(string scannerId, string key, bool longPress)
    {
        lock (Keys) Keys.Add((scannerId, key, longPress));
        return Task.FromResult(scannerId == "abc" ? RemoteResult.Success("KEY,OK") : RemoteResult.Fail("not connected"));
    }

    public Task<RemoteResult> SetLevelAsync(string scannerId, string kind, int value)
    {
        lock (Levels) Levels.Add((scannerId, kind, value));
        return Task.FromResult(RemoteResult.Success());
    }

    public IReadOnlyList<RemoteCall> GetCalls(string? scanner, string? filter, int limit) =>
        [new RemoteCall(7, scanner ?? "SDS200", DateTimeOffset.UtcNow, 4.2, "DFD Fire 2", "32002", "7011618", "Dallas Fire Rescue", "Fire Dispatch", -105, RecordingPath is not null)];

    public string? GetRecordingPath(long callId) => callId == 7 ? RecordingPath : null;

    public void RaiseChanged() => ScannersChanged?.Invoke();
    public void RaiseCall(RemoteCall c) => CallLogged?.Invoke(c);
}

[Collection(NetworkTestCollection.Name)]
public sealed class RemoteServerTests : IAsyncLifetime
{
    private const string Code = "ABCD2345";
    private const string ListenCode = "LSTN6789";
    private readonly FakeBackend _backend = new();
    private RemoteServer _server = null!;
    private readonly CookieContainer _cookies = new();
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _server = new RemoteServer(_backend, Code, port: 0, loopbackOnly: true, listenCode: ListenCode);
        await _server.StartAsync();
        _http = NewClient(_cookies);
    }

    private HttpClient NewClient(CookieContainer cookies) =>
        new(new HttpClientHandler { CookieContainer = cookies, UseCookies = true }) { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
    }

    private async Task LoginAsync(string code = Code) =>
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsJsonAsync("api/login", new { code })).StatusCode);

    private HttpRequestMessage Post(string path, object body, bool csrf = true)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (csrf) req.Headers.Add("X-SMC", "1");
        return req;
    }

    [Fact]
    public async Task Serves_the_ui_with_security_headers()
    {
        var page = await _http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Scanner Master Control", await page.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());

        foreach (var (file, type) in new[] { ("app.js", "text/javascript"), ("app.css", "text/css"), ("icon.png", "image/png"), ("manifest.webmanifest", "application/manifest+json") })
            Assert.Equal(type, (await _http.GetAsync(file)).Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Api_requires_sign_in()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/scanners")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/events")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.SendAsync(Post("api/scanners/abc/key", new { key = "M" }))).StatusCode);
        Assert.Empty(_backend.Keys);
    }

    [Fact]
    public async Task Wrong_code_is_rejected_and_right_code_signs_in()
    {
        var wrong = await _http.PostAsJsonAsync("api/login", new { code = "NOPE" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        await LoginAsync(" abcd-2345 "); // case, spaces and dashes are forgiven
        var cookie = _cookies.GetCookies(_http.BaseAddress!)[RemoteAuth.CookieName];
        Assert.NotNull(cookie);
        Assert.True(cookie.HttpOnly);

        var scanners = await _http.GetFromJsonAsync<JsonElement>("api/scanners");
        Assert.Equal(["SDS200", "Simulator"], scanners.EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.Equal("abc", scanners[0].GetProperty("id").GetString());
        Assert.Equal(3, scanners[0].GetProperty("signalBars").GetInt32());
    }

    [Fact]
    public async Task The_listen_only_code_can_look_and_listen_but_not_control()
    {
        var login = await _http.PostAsJsonAsync("api/login", new { code = ListenCode });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.False((await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("control").GetBoolean());
        Assert.False((await _http.GetFromJsonAsync<JsonElement>("api/me")).GetProperty("control").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("api/scanners")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("api/calls")).StatusCode);

        var key = await _http.SendAsync(Post("api/scanners/abc/key", new { key = "M" }));
        Assert.Equal(HttpStatusCode.Forbidden, key.StatusCode);
        Assert.Contains("listening only", await key.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("api/scanners/abc/level", new { kind = "volume", value = 5 }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("api/scanners/abc/tune", new { mhz = 154.43 }))).StatusCode);
        Assert.Empty(_backend.Keys);
        Assert.Empty(_backend.Levels);
        Assert.Empty(_backend.Tunes);

        // Changing the listen code signs those sessions out; the main code's stay.
        _server.Auth.SetListenCode("");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/scanners")).StatusCode);
    }

    [Fact]
    public async Task Tune_holds_the_scanner_on_a_frequency()
    {
        await LoginAsync();
        Assert.True((await _http.GetFromJsonAsync<JsonElement>("api/me")).GetProperty("control").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Post("api/scanners/abc/tune", new { mhz = 154.43, mode = "nfm" }))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Post("api/scanners/abc/tune", new { mhz = 121.5, mode = "Auto" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("api/scanners/abc/tune", new { mhz = 99999 }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("api/scanners/abc/tune", new { mhz = 154.43, mode = "XYZ" }))).StatusCode);
        Assert.Equal([("abc", 154_430_000L, (string?)"NFM"), ("abc", 121_500_000L, null)], _backend.Tunes);
    }

    [Fact]
    public async Task Live_audio_streams_in_frames_until_the_browser_stops()
    {
        await LoginAsync(ListenCode);   // listening is allowed with either code
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("api/scanners/def/live")).StatusCode);

        using var response = await _http.GetAsync("api/scanners/abc/live", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var body = await response.Content.ReadAsStreamAsync();
        for (var i = 0; i < 50 && _backend.AudioTaps.Count == 0; i++) await Task.Delay(20);
        Assert.Single(_backend.AudioTaps);
        Assert.Equal(1, _server.AudioListeners);

        _backend.SendAudio([1, 0, 2, 0, 3, 0], 16_000);
        var frame = new byte[14];
        var got = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (got < frame.Length) got += await body.ReadAsync(frame.AsMemory(got), timeout.Token);
        Assert.Equal(16_000, BitConverter.ToInt32(frame, 0));
        Assert.Equal(6, BitConverter.ToInt32(frame, 4));
        Assert.Equal(new byte[] { 1, 0, 2, 0, 3, 0 }, frame[8..]);

        body.Dispose();
        response.Dispose();
        for (var i = 0; i < 100 && _backend.AudioTaps.Count > 0; i++)
        {
            _backend.SendAudio([0, 0], 16_000);   // the server notices the browser has gone when it next writes
            await Task.Delay(30);
        }
        Assert.Empty(_backend.AudioTaps);
    }

    [Fact]
    public async Task Five_wrong_codes_lock_the_address_out()
    {
        for (var i = 0; i < RemoteAuth.MaxFailures - 1; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await _http.PostAsJsonAsync("api/login", new { code = "WRONG" })).StatusCode);
        var locked = await _http.PostAsJsonAsync("api/login", new { code = "WRONG" });
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.True(locked.Headers.RetryAfter is not null);

        // Even the right code is refused while locked out.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _http.PostAsJsonAsync("api/login", new { code = Code })).StatusCode);
    }

    [Fact]
    public void Lockout_expires()
    {
        var now = DateTimeOffset.UtcNow;
        var auth = new RemoteAuth(Code, () => now);
        var ip = IPAddress.Parse("192.168.1.50");
        for (var i = 0; i < RemoteAuth.MaxFailures; i++) auth.TryLogin(ip, "x", out _, out _);
        Assert.Equal(RemoteAuth.LoginOutcome.LockedOut, auth.TryLogin(ip, Code, out _, out _));
        Assert.Equal(RemoteAuth.LoginOutcome.Ok, auth.TryLogin(IPAddress.Parse("192.168.1.51"), Code, out _, out _)); // other devices unaffected

        now += RemoteAuth.LockoutTime + TimeSpan.FromSeconds(1);
        Assert.Equal(RemoteAuth.LoginOutcome.Ok, auth.TryLogin(ip, Code, out var token, out _));
        Assert.True(auth.IsValid(token));

        now += RemoteAuth.SessionLifetime + TimeSpan.FromSeconds(1);
        Assert.False(auth.IsValid(token)); // sessions expire

        Assert.Equal(8, RemoteAuth.NewAccessCode().Length);
        Assert.DoesNotMatch("[01OIL]", RemoteAuth.NewAccessCode(200));
    }

    [Fact]
    public async Task Commands_need_the_csrf_header_and_valid_input()
    {
        await LoginAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(Post("api/scanners/abc/key", new { key = "M" }, csrf: false))).StatusCode);

        var ok = await _http.SendAsync(Post("api/scanners/abc/key", new { key = "M", @long = true }));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(("abc", "M", true), _backend.Keys.Single());

        var failed = await _http.SendAsync(Post("api/scanners/def/key", new { key = "5" }));
        Assert.Equal(HttpStatusCode.Conflict, failed.StatusCode);
        Assert.Contains("not connected", await failed.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("api/scanners/abc/key", new { key = "POF" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("api/scanners/abc/key", new { key = "M\rPOF" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("api/scanners/abc/level", new { kind = "volume", value = 99 }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.SendAsync(Post("api/scanners/abc/level", new { kind = "power", value = 1 }))).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Post("api/scanners/abc/level", new { kind = "squelch", value = 4 }))).StatusCode);
        Assert.Equal(("abc", "squelch", 4), _backend.Levels.Single());
        Assert.Equal(2, _backend.Keys.Count);
    }

    [Fact]
    public async Task Event_stream_pushes_state_and_calls()
    {
        await LoginAsync();
        using var res = await _http.GetAsync("api/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());

        async Task<(string Event, string Data)> NextEventAsync()
        {
            string? name = null;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                var line = await reader.ReadLineAsync(timeout.Token) ?? throw new EndOfStreamException();
                if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal) && name is not null) return (name, line[6..]);
            }
        }

        var first = await NextEventAsync();
        Assert.Equal("scanners", first.Event);
        Assert.Contains("\"name\":\"SDS200\"", first.Data);

        _backend.Scanners[0] = FakeBackend.Scanner("abc", "SDS200", rx: true);
        for (var i = 0; i < 20; i++) _backend.RaiseChanged(); // a burst is coalesced into one push
        var update = await NextEventAsync();
        Assert.Equal("scanners", update.Event);
        Assert.Contains("\"isReceiving\":true", update.Data);

        _backend.RaiseCall(new RemoteCall(42, "SDS200", DateTimeOffset.UtcNow, 3.3, "DSO 5 Disp", "35051", "7019005", "Dallas County Sheriff", "Law Dispatch", -107, false));
        var call = await NextEventAsync();
        Assert.Equal("call", call.Event);
        Assert.Contains("\"id\":42", call.Data);
        Assert.Equal(1, _server.ConnectedClients);
    }

    [Fact]
    public async Task Recordings_are_served_with_ranges_and_nothing_else_is()
    {
        await LoginAsync();
        var wav = Path.Combine(Path.GetTempPath(), $"smc-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(wav, new byte[2000]);
        try
        {
            _backend.RecordingPath = wav;
            var full = await _http.GetAsync("api/calls/7/audio");
            Assert.Equal(HttpStatusCode.OK, full.StatusCode);
            Assert.Equal("audio/wav", full.Content.Headers.ContentType?.MediaType);

            var range = new HttpRequestMessage(HttpMethod.Get, "api/calls/7/audio");
            range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 99);
            var partial = await _http.SendAsync(range);
            Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
            Assert.Equal(100, (await partial.Content.ReadAsByteArrayAsync()).Length);

            Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("api/calls/8/audio")).StatusCode);
            _backend.RecordingPath = Path.ChangeExtension(wav, ".txt");
            Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("api/calls/7/audio")).StatusCode);

            var calls = await _http.GetFromJsonAsync<JsonElement>("api/calls?scanner=SDS200&limit=5");
            Assert.Equal("DFD Fire 2", calls[0].GetProperty("channel").GetString());
        }
        finally
        {
            File.Delete(wav);
        }
    }

    [Fact]
    public async Task New_access_code_signs_everyone_out()
    {
        await LoginAsync();
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("api/scanners")).StatusCode);

        _server.Auth.SetAccessCode("ZZZZ9999");
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/scanners")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.PostAsJsonAsync("api/login", new { code = Code })).StatusCode);
        await LoginAsync("ZZZZ9999");
    }

    [Fact]
    public async Task Logout_ends_the_session()
    {
        await LoginAsync();
        Assert.Equal(HttpStatusCode.OK, (await _http.SendAsync(Post("api/logout", new { }))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/scanners")).StatusCode);
    }
}
