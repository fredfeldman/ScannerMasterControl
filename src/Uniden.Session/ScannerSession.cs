using Uniden.Protocol;
using Uniden.Transport;

namespace Uniden.Session;

public enum ConnectionState
{
    /// <summary>Not started, or stopped.</summary>
    Disconnected,
    /// <summary>First connection attempt in progress.</summary>
    Connecting,
    /// <summary>Identified (MDL/VER answered) and usable.</summary>
    Connected,
    /// <summary>Connection lost; retrying with backoff.</summary>
    Reconnecting,
}

public sealed record ScannerIdentity(string Model, string Version)
{
    public bool IsSds100 => Model.Equals("SDS100", StringComparison.OrdinalIgnoreCase);
    public bool IsSds200 => Model.Equals("SDS200", StringComparison.OrdinalIgnoreCase);
    /// <summary>"SDS200 v1.23.01"; versions that aren't numbers (e.g. "CI-V 96h") go in brackets.</summary>
    public override string ToString() => Version.Length > 0 && char.IsAsciiDigit(Version[0]) ? $"{Model} v{Version}" : $"{Model} ({Version})";
}

public sealed class ScannerNotConnectedException(string message) : InvalidOperationException(message);

/// <summary>
/// One scanner. Owns the connection lifecycle: connect, identify (MDL/VER), keep the PSI push
/// stream running, detect a dead link (USB unplug, network drop, stalled pushes) and reconnect
/// with backoff, restoring the push interval afterwards.
///
/// Events are raised on background threads; UI code must marshal to its own thread.
/// </summary>
public sealed class ScannerSession : IAsyncDisposable
{
    private readonly Func<ITransport> _transportFactory;
    private readonly ScannerSessionOptions _options;
    private readonly object _stateLock = new();

    private CancellationTokenSource? _runCts;
    private Task? _supervisor;
    private UnidenLink? _link;
    private TaskCompletionSource _connected = NewTcs();
    private int _pushIntervalMs;
    private long _lastFrameTicks;

    public ScannerSession(Func<ITransport> transportFactory, ScannerSessionOptions? options = null)
    {
        _transportFactory = transportFactory;
        _options = options ?? new ScannerSessionOptions();
        Endpoint = "(not started)";
    }

    public static ScannerSession Serial(string portName, ScannerSessionOptions? options = null) =>
        new(() => new SerialTransport(portName), options);

    public static ScannerSession Network(string host, int port = UdpTransport.DefaultPort, ScannerSessionOptions? options = null) =>
        new(() => new UdpTransport(host, port), options);

    // ------------------------------------------------------------------ state

    public ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    public string Endpoint { get; private set; }

    public ScannerIdentity? Identity { get; private set; }

    /// <summary>Latest status from a PSI push or GSI query.</summary>
    public ScannerInfo? Status { get; private set; }

    /// <summary>Most recent connection error, for display.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Current requested PSI interval in ms (0 = off). Restored after every reconnect.</summary>
    public int PushIntervalMs => _pushIntervalMs;

    public long PushesReceived => Interlocked.Read(ref _pushes);
    public long ParseErrors => Interlocked.Read(ref _parseErrors);
    public int Reconnects => _reconnects;

    private long _pushes;
    private long _parseErrors;
    private int _reconnects;

    public event Action<ConnectionState>? StateChanged;

    /// <summary>Every parsed status snapshot (PSI push or GSI reply).</summary>
    public event Action<ScannerInfo>? StatusReceived;

    /// <summary>Every frame received, including replies and pushes, for consoles and logs.</summary>
    public event Action<UnidenFrame>? FrameReceived;

    /// <summary>Every line sent.</summary>
    public event Action<DateTimeOffset, string>? LineSent;

    /// <summary>
    /// A connection attempt or a live connection failed (the session retries on its own). Raised for
    /// every failure, including repeated ones while the state stays Connecting/Reconnecting.
    /// </summary>
    public event Action<Exception>? ConnectionFailed;

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Starts the connection supervisor. Returns immediately; see <see cref="WaitConnectedAsync"/>.</summary>
    public void Start()
    {
        lock (_stateLock)
        {
            if (_supervisor is not null) throw new InvalidOperationException("Session already started.");
            _runCts = new CancellationTokenSource();
            var token = _runCts.Token;
            _supervisor = Task.Run(() => SuperviseAsync(token));
        }
    }

    /// <summary>Completes when the session is connected and identified.</summary>
    public Task WaitConnectedAsync(CancellationToken ct) => Volatile.Read(ref _connected).Task.WaitAsync(ct);

    public async Task StopAsync()
    {
        Task? supervisor;
        lock (_stateLock)
        {
            supervisor = _supervisor;
            _runCts?.Cancel();
        }
        if (supervisor is not null)
        {
            try { await supervisor.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        lock (_stateLock)
        {
            _supervisor = null;
            _runCts?.Dispose();
            _runCts = null;
        }
        SetState(ConnectionState.Disconnected);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    // ------------------------------------------------------------------ commands

    /// <summary>
    /// Sends a command and returns its reply frame. Retries on timeout (<see cref="ScannerSessionOptions.QueryRetries"/>)
    /// only when sending it twice can't do anything twice (see <see cref="SafeToResend"/>): a key press is not resent,
    /// since the first one may have been carried out with only its reply lost.
    /// Throws <see cref="ScannerNotConnectedException"/> when not connected and <see cref="TimeoutException"/> when unanswered.
    /// </summary>
    public async Task<UnidenFrame> QueryAsync(string command, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            var link = Volatile.Read(ref _link) ?? throw new ScannerNotConnectedException($"{Endpoint}: not connected ({State}).");
            UnidenFrame? reply;
            try
            {
                reply = await link.QueryAsync(command, _options.QueryTimeout, ct).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw new ScannerNotConnectedException($"{Endpoint}: connection lost during {command}: {ex.Message}");
            }
            if (reply is not null) return reply;
            if (attempt >= _options.QueryRetries || !SafeToResend(command))
                throw new TimeoutException($"{Endpoint}: no reply to {command} after {attempt + 1} attempt(s).");
        }
    }

    /// <summary>
    /// Commands that do the same thing however often they are sent: reads (a command with no arguments, apart from
    /// a few that act, like KEY or POF) and settings that set a value rather than toggle one.
    /// </summary>
    public static bool SafeToResend(string command)
    {
        var parts = command.Trim().ToUpperInvariant().Split(',');
        return parts[0] switch
        {
            "KEY" or "POF" or "URC" or "HLD" or "AVD" or "JNT" or "JPM" or "MNU" => false,
            "VOL" or "SQL" or "PSI" or "FQK" or "SQK" or "DQK" or "QSH" or "GLT" or "GSI" or "MDL" or "VER" or "STS" => true,
            _ => parts.Length == 1,
        };
    }

    /// <summary>Sends a command expecting a plain reply, and throws <see cref="ScannerCommandException"/> on ERR/NG.</summary>
    public async Task<PlainReply> QueryPlainAsync(string command, CancellationToken ct = default)
    {
        var frame = await QueryAsync(command, ct).ConfigureAwait(false);
        var reply = PlainReply.Parse(frame.IsXml ? frame.Header : frame.Text);
        var expected = command.Split(',')[0].ToUpperInvariant();
        return reply.EnsureSuccess(expected);
    }

    /// <summary>GSI: one full status snapshot. Also updates <see cref="Status"/>.</summary>
    public async Task<ScannerInfo> GetScannerInfoAsync(CancellationToken ct = default)
    {
        var frame = await QueryAsync(UnidenCommands.GetScannerInfo, ct).ConfigureAwait(false);
        if (!frame.IsXml) PlainReply.Parse(frame.Text).EnsureSuccess("GSI");
        var info = ScannerInfo.Parse(frame.Text, frame.Time);
        PublishStatus(info);
        return info;
    }

    /// <summary>
    /// GLT: one whole list. The scanner streams every page by itself after one request; this collects
    /// them until EOT="1", skipping stray pages left over from an earlier request (anything before a No="1").
    /// </summary>
    public async Task<GltReply> GetListAsync(GltListType type, uint[]? indexes = null, CancellationToken ct = default)
    {
        var command = UnidenCommands.GetList(type, indexes ?? []);
        var link = Volatile.Read(ref _link) ?? throw new ScannerNotConnectedException($"{Endpoint}: not connected ({State}).");
        IReadOnlyList<UnidenFrame> frames;
        try
        {
            var started = false;
            frames = await link.QueryPagedAsync(command, f => ClassifyGltPage(f, ref started), _options.QueryTimeout * 2, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ScannerNotConnectedException($"{Endpoint}: connection lost during {command}: {ex.Message}");
        }
        if (frames.Count == 0) throw new TimeoutException($"{Endpoint}: no reply to {command}.");
        if (frames.Count == 1 && !frames[0].IsXml) PlainReply.Parse(frames[0].Text).EnsureSuccess("GLT");
        if (frames.Any(f => !f.Complete)) throw new FormatException($"{command}: a page was cut off before its closing tag.");
        return GltReply.Combine(frames.Select(f => GltReply.Parse(f.Text)).ToList());
    }

    /// <summary>Paging rule for GLT streams (see <see cref="GetListAsync"/>).</summary>
    public static PageVerdict ClassifyGltPage(UnidenFrame frame, ref bool started)
    {
        if (!frame.IsXml) return PageVerdict.Last;                       // ERR / GLT,NG
        var (no, eot) = GltReply.PeekFooter(frame.Text);
        if (no is null) return PageVerdict.Last;                          // no footer: single page
        if (!started)
        {
            if (no != 1) return PageVerdict.Skip;                         // tail of an older list
            started = true;
        }
        return eot == true ? PageVerdict.Last : PageVerdict.Continue;
    }

    /// <summary>FQK: favorites quick key states 0-99.</summary>
    public async Task<IReadOnlyList<QuickKeyState>> GetFavoritesQuickKeysAsync(CancellationToken ct = default) =>
        Replies.FavoritesQuickKeys(await QueryPlainAsync(UnidenCommands.GetFavoritesQuickKeys, ct).ConfigureAwait(false));

    /// <summary>
    /// Sets the PSI push interval (0 = off). Remembered and re-applied after reconnects.
    /// If not currently connected, it is applied on the next connect.
    /// </summary>
    public async Task SetPushIntervalAsync(int intervalMs, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(intervalMs);
        Interlocked.Exchange(ref _pushIntervalMs, intervalMs);
        if (State == ConnectionState.Connected)
            await QueryPlainAsync(UnidenCommands.PushScannerInfo(intervalMs), ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ supervisor

    private async Task SuperviseAsync(CancellationToken ct)
    {
        var attempt = 0;
        var everConnected = false;
        while (!ct.IsCancellationRequested)
        {
            SetState(everConnected ? ConnectionState.Reconnecting : ConnectionState.Connecting);
            UnidenLink? link = null;
            Task? pump = null;
            try
            {
                link = new UnidenLink(_transportFactory());
                Endpoint = link.Description;
                link.FrameReceived += OnFrame;
                link.LineSent += OnLineSent;
                await link.OpenAsync(ct).ConfigureAwait(false);
                pump = Task.Run(() => PumpUnsolicitedAsync(link, ct), CancellationToken.None);
                Touch();

                Identity = await IdentifyAsync(link, ct).ConfigureAwait(false);
                Volatile.Write(ref _link, link);

                var push = Volatile.Read(ref _pushIntervalMs);
                if (push > 0)
                    await link.QueryAsync(UnidenCommands.PushScannerInfo(push), _options.QueryTimeout, ct).ConfigureAwait(false);

                if (everConnected) Interlocked.Increment(ref _reconnects);
                everConnected = true;
                attempt = 0;
                LastError = null;
                SetState(ConnectionState.Connected);
                Volatile.Read(ref _connected).TrySetResult();

                await WatchAsync(link, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // stopping
            }
            catch (Exception ex)
            {
                LastError = ex;
                ConnectionFailed?.Invoke(ex);
            }
            finally
            {
                Volatile.Write(ref _link, null);
                if (State == ConnectionState.Connected) Interlocked.Exchange(ref _connected, NewTcs());
                if (link is not null)
                {
                    if (ct.IsCancellationRequested && !link.IsClosed && Volatile.Read(ref _pushIntervalMs) > 0)
                    {
                        // Leave the scanner quiet for the next program that opens it.
                        try { await link.QueryAsync(UnidenCommands.StopPush, TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false); }
                        catch { /* best effort */ }
                    }
                    link.FrameReceived -= OnFrame;
                    link.LineSent -= OnLineSent;
                    await link.DisposeAsync().ConfigureAwait(false);
                }
                if (pump is not null) await pump.ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested) break;
            var delay = _options.ReconnectDelays[Math.Min(attempt, _options.ReconnectDelays.Count - 1)];
            attempt++;
            try { await Task.Delay(delay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task<ScannerIdentity> IdentifyAsync(UnidenLink link, CancellationToken ct)
    {
        var mdl = await link.QueryAsync(UnidenCommands.Model, _options.QueryTimeout, ct).ConfigureAwait(false)
                  ?? throw new TimeoutException($"{link.Description}: no reply to MDL. " + (link.Description.StartsWith("udp://", StringComparison.Ordinal)
                         ? "Check the IP address and that the scanner is on and connected to the network."
                         : "Is the scanner in Serial Port USB mode?"));
        var ver = await link.QueryAsync(UnidenCommands.Version, _options.QueryTimeout, ct).ConfigureAwait(false)
                  ?? throw new TimeoutException($"{link.Description}: no reply to VER.");
        return new ScannerIdentity(Replies.Model(PlainReply.Parse(mdl.Text)), Replies.Version(PlainReply.Parse(ver.Text)));
    }

    /// <summary>Returns when the link should be considered dead.</summary>
    private async Task WatchAsync(UnidenLink link, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.HealthCheckPeriod);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            if (link.IsClosed)
            {
                await link.Completion.ContinueWith(t => LastError = t.Exception?.GetBaseException()
                    ?? new IOException($"{link.Description}: connection closed."), TaskScheduler.Default).ConfigureAwait(false);
                return;
            }

            var push = Volatile.Read(ref _pushIntervalMs);
            var idle = TimeSpan.FromTicks(Environment.TickCount64 * TimeSpan.TicksPerMillisecond - Interlocked.Read(ref _lastFrameTicks));
            var limit = push > 0
                ? TimeSpan.FromTicks(Math.Max(_options.PushStallTimeout.Ticks, TimeSpan.FromMilliseconds(push * 4).Ticks))
                : _options.KeepAliveInterval;
            if (idle < limit) continue;

            // Quiet for too long: ask directly before giving up on the link.
            UnidenFrame? probe = null;
            try
            {
                probe = await link.QueryAsync(UnidenCommands.Model, _options.QueryTimeout, ct).ConfigureAwait(false);
            }
            catch (IOException) { }
            if (probe is null)
            {
                LastError = new TimeoutException($"{link.Description}: scanner stopped responding.");
                return;
            }
            // Alive but pushes stopped (scanner rebooted, or another program sent PSI,0): restore them.
            if (push > 0)
                await link.QueryAsync(UnidenCommands.PushScannerInfo(push), _options.QueryTimeout, ct).ConfigureAwait(false);
        }
    }

    private async Task PumpUnsolicitedAsync(UnidenLink link, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in link.Unsolicited.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!UnidenLink.IsPush(frame)) continue;
                Interlocked.Increment(ref _pushes);
                if (frame.Complete && ScannerInfo.TryParse(frame.Text, out var info, frame.Time))
                    PublishStatus(info!);
                else
                    Interlocked.Increment(ref _parseErrors);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnFrame(UnidenFrame frame)
    {
        Touch();
        FrameReceived?.Invoke(frame);
    }

    private void OnLineSent(DateTimeOffset time, string line) => LineSent?.Invoke(time, line);

    private void Touch() => Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64 * TimeSpan.TicksPerMillisecond);

    private void PublishStatus(ScannerInfo info)
    {
        Status = info;
        StatusReceived?.Invoke(info);
    }

    private void SetState(ConnectionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
