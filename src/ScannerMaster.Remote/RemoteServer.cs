using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ScannerMaster.Remote;

/// <summary>
/// Embedded web server for phone/tablet/PC remote access. Serves the browser UI and a small JSON
/// API, and pushes live state with Server-Sent Events. Every /api route except login requires a
/// session cookie; state-changing requests also need the X-SMC header, which a cross-site form or
/// script can't send without a CORS preflight that this server never approves. A session opened with the
/// listen-only code may only read (GET) and sign out.
/// </summary>
public sealed class RemoteServer : IAsyncDisposable
{
    public const int DefaultPort = 8088;
    private const string CsrfHeader = "X-SMC";
    private static readonly TimeSpan PushThrottle = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> AllowedKeys =
    [
        "M", "F", "L", "Y", "A", "B", "C", "E", ".", "<", ">", "^",
        "0", "1", "2", "3", "4", "5", "6", "7", "8", "9",
    ];

    private readonly IRemoteBackend _backend;
    private readonly ConcurrentDictionary<Channel<string>, byte> _subscribers = new();
    private WebApplication? _app;
    private CancellationTokenSource? _cts;
    private Task? _pushLoop;
    private int _dirty;

    public RemoteServer(IRemoteBackend backend, string accessCode, int port = DefaultPort, bool loopbackOnly = false, string? listenCode = null)
    {
        _backend = backend;
        Port = port;
        LoopbackOnly = loopbackOnly;
        Auth = new RemoteAuth(accessCode, listenCode: listenCode);
    }

    private int _audioListeners;

    /// <summary>Browsers listening to a scanner's audio now.</summary>
    public int AudioListeners => Volatile.Read(ref _audioListeners);

    public int Port { get; private set; }

    /// <summary>Listen on 127.0.0.1 only (tests).</summary>
    public bool LoopbackOnly { get; }

    public RemoteAuth Auth { get; }

    public bool IsRunning => _app is not null;

    public int ConnectedClients => _subscribers.Count;

    /// <summary>Diagnostic messages (start/stop, logins).</summary>
    public event Action<string>? Log;

    public async Task StartAsync()
    {
        if (_app is not null) return;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            if (LoopbackOnly) k.Listen(IPAddress.Loopback, Port);
            else k.ListenAnyIP(Port);
            k.AddServerHeader = false;
        });
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(2));

        var app = builder.Build();
        app.Use(SecurityHeaders);
        app.Use(RequireSession);
        MapStatic(app);
        MapApi(app);

        try
        {
            await app.StartAsync();
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } || ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
        {
            await app.DisposeAsync();
            throw new IOException($"Port {Port} is already in use by another program. Choose a different port.", ex);
        }

        // Port 0 = pick a free one (tests).
        if (Port == 0)
        {
            var addr = app.Urls.FirstOrDefault();
            if (addr is not null && Uri.TryCreate(addr, UriKind.Absolute, out var u)) Port = u.Port;
        }

        _app = app;
        _cts = new CancellationTokenSource();
        _backend.ScannersChanged += OnScannersChanged;
        _backend.CallLogged += OnCallLogged;
        _backend.CallUpdated += OnCallUpdated;
        _backend.Alert += OnAlert;
        _pushLoop = Task.Run(() => PushLoopAsync(_cts.Token));
        Log?.Invoke($"Remote access listening on port {Port}{(LoopbackOnly ? " (loopback only)" : "")}");
    }

    public async Task StopAsync()
    {
        var app = _app;
        if (app is null) return;
        _app = null;
        _backend.ScannersChanged -= OnScannersChanged;
        _backend.CallLogged -= OnCallLogged;
        _backend.CallUpdated -= OnCallUpdated;
        _backend.Alert -= OnAlert;
        _cts?.Cancel();
        foreach (var ch in _subscribers.Keys) ch.Writer.TryComplete();
        _subscribers.Clear();
        if (_pushLoop is not null)
        {
            try { await _pushLoop; } catch (OperationCanceledException) { }
        }
        await app.StopAsync();
        await app.DisposeAsync();
        _cts?.Dispose();
        _cts = null;
        Log?.Invoke("Remote access stopped");
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>http://address:port for each LAN address of this PC; interfaces with a gateway first.</summary>
    public IReadOnlyList<string> LocalUrls() => LocalAddresses().Select(a => $"http://{a}:{Port}/").ToList();

    public static IReadOnlyList<IPAddress> LocalAddresses()
    {
        var list = new List<(IPAddress Address, bool HasGateway)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = nic.GetIPProperties();
            var gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var ua in props.UnicastAddresses)
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address) &&
                    !ua.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    list.Add((ua.Address, gateway));
        }
        return list.OrderByDescending(x => x.HasGateway).Select(x => x.Address).Distinct().ToList();
    }

    // ------------------------------------------------------------------ middleware

    private static Task SecurityHeaders(HttpContext ctx, RequestDelegate next)
    {
        var h = ctx.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data:; media-src 'self'; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'";
        return next(ctx);
    }

    private Task RequireSession(HttpContext ctx, RequestDelegate next)
    {
        var path = ctx.Request.Path;
        if (!path.StartsWithSegments("/api") || path.Equals("/api/login", StringComparison.OrdinalIgnoreCase))
            return next(ctx);

        if (!Auth.IsValid(ctx.Request.Cookies[CookieName]))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        if (!HttpMethods.IsGet(ctx.Request.Method) && !ctx.Request.Headers.ContainsKey(CsrfHeader))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        if (!HttpMethods.IsGet(ctx.Request.Method) && !path.Equals("/api/logout", StringComparison.OrdinalIgnoreCase) &&
            !Auth.CanControl(ctx.Request.Cookies[CookieName]))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return ctx.Response.WriteAsJsonAsync(new { ok = false, message = "This access code is for listening only." }, Json);
        }
        ctx.Response.Headers.CacheControl = "no-store";
        return next(ctx);
    }

    private const string CookieName = RemoteAuth.CookieName;

    // ------------------------------------------------------------------ static UI

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".png"] = "image/png",
        [".webmanifest"] = "application/manifest+json",
    };

    private static void MapStatic(WebApplication app)
    {
        var asm = typeof(RemoteServer).Assembly;
        foreach (var resource in asm.GetManifestResourceNames().Where(n => n.StartsWith("wwwroot/", StringComparison.Ordinal)))
        {
            var file = resource["wwwroot/".Length..];
            using var s = asm.GetManifestResourceStream(resource)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            var type = ContentTypes.GetValueOrDefault(Path.GetExtension(file), "application/octet-stream");

            IResult Serve(HttpContext ctx)
            {
                ctx.Response.Headers.CacheControl = "no-cache";
                return Results.Bytes(bytes, type);
            }

            app.MapGet("/" + file, Serve);
            if (file == "index.html") app.MapGet("/", Serve);
        }
    }

    // ------------------------------------------------------------------ API

    private sealed record LoginRequest(string? Code);
    private sealed record KeyRequest(string? Key, bool Long);
    private sealed record LevelRequest(string? Kind, int Value);
    private sealed record TuneRequest(double Mhz, string? Mode);

    private static readonly HashSet<string> AllowedModes = ["AUTO", "FM", "NFM", "WFM", "FMB", "AM", "USB", "LSB", "CW"];

    private void MapApi(WebApplication app)
    {
        app.MapPost("/api/login", async (HttpContext ctx) =>
        {
            LoginRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<LoginRequest>(Json); }
            catch (JsonException) { return Results.BadRequest(); }

            var outcome = Auth.TryLogin(ctx.Connection.RemoteIpAddress, req?.Code, out var token, out var retry, out var canControl);
            switch (outcome)
            {
                case RemoteAuth.LoginOutcome.Ok:
                    ctx.Response.Cookies.Append(CookieName, token!, new CookieOptions
                    {
                        HttpOnly = true,
                        SameSite = SameSiteMode.Strict,
                        Secure = ctx.Request.IsHttps,
                        MaxAge = RemoteAuth.SessionLifetime,
                        Path = "/",
                    });
                    Log?.Invoke($"Remote login from {ctx.Connection.RemoteIpAddress}{(canControl ? "" : " (listen only)")}");
                    return Results.Ok(new { ok = true, control = canControl });
                case RemoteAuth.LoginOutcome.LockedOut:
                    Log?.Invoke($"Remote login locked out for {ctx.Connection.RemoteIpAddress}");
                    ctx.Response.Headers.RetryAfter = ((int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    return Results.Json(new { ok = false, message = $"Too many wrong codes. Try again in {Math.Ceiling(retry.TotalSeconds)} s." },
                        statusCode: StatusCodes.Status429TooManyRequests);
                default:
                    Log?.Invoke($"Wrong remote access code from {ctx.Connection.RemoteIpAddress}");
                    return Results.Json(new { ok = false, message = "Wrong access code." }, statusCode: StatusCodes.Status401Unauthorized);
            }
        });

        app.MapPost("/api/logout", (HttpContext ctx) =>
        {
            Auth.Logout(ctx.Request.Cookies[CookieName]);
            ctx.Response.Cookies.Delete(CookieName);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/scanners", async () => Results.Json(await _backend.GetScannersAsync(), Json));

        app.MapGet("/api/me", (HttpContext ctx) => Results.Json(new { control = Auth.CanControl(ctx.Request.Cookies[CookieName]) }, Json));

        app.MapPost("/api/scanners/{id}/tune", async (string id, HttpContext ctx) =>
        {
            TuneRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<TuneRequest>(Json); }
            catch (JsonException) { return Results.BadRequest(); }
            if (req is null || !double.IsFinite(req.Mhz) || req.Mhz is < 0.1 or > 6000)
                return Results.BadRequest(new { ok = false, message = "Enter a frequency in MHz." });
            var mode = string.IsNullOrWhiteSpace(req.Mode) ? null : req.Mode.Trim().ToUpperInvariant();
            if (mode is not null && !AllowedModes.Contains(mode)) return Results.BadRequest(new { ok = false, message = "Unknown mode." });
            return ToResult(await _backend.TuneAsync(id, (long)Math.Round(req.Mhz * 1e6), mode is "AUTO" ? null : mode));
        });

        app.MapGet("/api/scanners/{id}/live", ServeAudioAsync);

        app.MapGet("/api/calls", (string? scanner, string? filter, int? limit) =>
            Results.Json(_backend.GetCalls(string.IsNullOrWhiteSpace(scanner) ? null : scanner, filter, Math.Clamp(limit ?? 100, 1, 500)), Json));

        app.MapGet("/api/calls/{id:long}/audio", (long id) =>
        {
            var path = _backend.GetRecordingPath(id);
            if (path is null || !path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return Results.NotFound();
            // Range support: iOS Safari will not play audio without it.
            return Results.File(path, "audio/wav", enableRangeProcessing: true);
        });

        app.MapPost("/api/scanners/{id}/key", async (string id, HttpContext ctx) =>
        {
            KeyRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<KeyRequest>(Json); }
            catch (JsonException) { return Results.BadRequest(); }
            if (req?.Key is not { } key || !AllowedKeys.Contains(key)) return Results.BadRequest(new { ok = false, message = "Unknown key." });
            return ToResult(await _backend.PressKeyAsync(id, key, req.Long));
        });

        app.MapPost("/api/scanners/{id}/level", async (string id, HttpContext ctx) =>
        {
            LevelRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<LevelRequest>(Json); }
            catch (JsonException) { return Results.BadRequest(); }
            if (req?.Kind is not ("volume" or "squelch") || req.Value is < 0 or > 29)
                return Results.BadRequest(new { ok = false, message = "Invalid level." });
            return ToResult(await _backend.SetLevelAsync(id, req.Kind, req.Value));
        });

        app.MapGet("/api/events", ServeEventsAsync);
    }

    private static IResult ToResult(RemoteResult r) =>
        Results.Json(new { ok = r.Ok, message = r.Message }, statusCode: r.Ok ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);

    // ------------------------------------------------------------------ live audio

    /// <summary>
    /// Streams a scanner's audio until the browser stops reading: frames of a 4-byte sample rate, a 4-byte length
    /// (both little-endian) and that many bytes of 16-bit mono PCM. Blocks the browser can't keep up with are dropped.
    /// </summary>
    private async Task ServeAudioAsync(string id, HttpContext ctx)
    {
        var queue = Channel.CreateBounded<(byte[] Data, int Rate)>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        using var subscription = _backend.ListenToAudio(id, (data, rate) => queue.Writer.TryWrite((data.ToArray(), rate)));
        if (subscription is null)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            await ctx.Response.WriteAsJsonAsync(new { ok = false, message = "This scanner has no audio. Choose an audio source on its tab in the app." }, Json);
            return;
        }
        ctx.Response.ContentType = "application/octet-stream";
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        Interlocked.Increment(ref _audioListeners);
        var ct = ctx.RequestAborted;
        var header = new byte[8];
        try
        {
            await ctx.Response.StartAsync(ct);
            await ctx.Response.Body.FlushAsync(ct);   // StartAsync alone leaves the headers queued until the first block
            while (await queue.Reader.WaitToReadAsync(ct))
            {
                while (queue.Reader.TryRead(out var block))
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, block.Rate);
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), block.Data.Length);
                    await ctx.Response.Body.WriteAsync(header, ct);
                    await ctx.Response.Body.WriteAsync(block.Data, ct);
                }
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            Interlocked.Decrement(ref _audioListeners);
        }
    }

    // ------------------------------------------------------------------ Server-Sent Events

    private async Task ServeEventsAsync(HttpContext ctx)
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
        _subscribers[channel] = 0;
        var ct = ctx.RequestAborted;
        try
        {
            await ctx.Response.WriteAsync("retry: 3000\n\n", ct);
            await WriteEventAsync(ctx, "scanners", JsonSerializer.Serialize(await _backend.GetScannersAsync(), Json), ct);

            using var heartbeat = new PeriodicTimer(Heartbeat);
            var tick = heartbeat.WaitForNextTickAsync(ct).AsTask();
            while (!ct.IsCancellationRequested)
            {
                var read = channel.Reader.WaitToReadAsync(ct).AsTask();
                var done = await Task.WhenAny(read, tick);
                if (done == tick)
                {
                    if (!await tick) break;
                    await ctx.Response.WriteAsync(": ping\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                    tick = heartbeat.WaitForNextTickAsync(ct).AsTask();
                    continue;
                }
                if (!await read) break;
                while (channel.Reader.TryRead(out var message))
                    await ctx.Response.WriteAsync(message, ct);
                await ctx.Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally
        {
            _subscribers.TryRemove(channel, out _);
        }
    }

    private static async Task WriteEventAsync(HttpContext ctx, string name, string json, CancellationToken ct)
    {
        await ctx.Response.WriteAsync($"event: {name}\ndata: {json}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private void Broadcast(string name, string json)
    {
        var message = $"event: {name}\ndata: {json}\n\n";
        foreach (var ch in _subscribers.Keys) ch.Writer.TryWrite(message);
    }

    private void OnScannersChanged() => Interlocked.Exchange(ref _dirty, 1);

    private void OnCallLogged(RemoteCall call) => Broadcast("call", JsonSerializer.Serialize(call, Json));

    private void OnCallUpdated(RemoteCall call) => Broadcast("callupdate", JsonSerializer.Serialize(call, Json));

    private void OnAlert(RemoteAlert alert) => Broadcast("alert", JsonSerializer.Serialize(alert, Json));

    /// <summary>Coalesces bursts of state changes into at most one push per throttle period.</summary>
    private async Task PushLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PushThrottle);
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (Interlocked.Exchange(ref _dirty, 0) == 0 || _subscribers.IsEmpty) continue;
            try
            {
                Broadcast("scanners", JsonSerializer.Serialize(await _backend.GetScannersAsync(), Json));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log?.Invoke($"Remote push failed: {ex.Message}");
            }
        }
    }
}
