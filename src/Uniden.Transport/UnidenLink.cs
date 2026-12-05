using System.Text;
using System.Threading.Channels;

namespace Uniden.Transport;

/// <summary>
/// Minimal command link: one outstanding query at a time, replies matched by command echo,
/// everything else (PSI pushes, stray replies) delivered as unsolicited frames.
/// Phase 1's ScannerSession will replace this with a proper queue and reconnect logic.
/// </summary>
public sealed class UnidenLink : IAsyncDisposable
{
    private static readonly Encoding Wire = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly ITransport _transport;
    private readonly Decoder _decoder = Wire.GetDecoder();
    private readonly UnidenFramer _framer = new();
    private readonly object _framerLock = new();
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private readonly Channel<UnidenFrame> _unsolicited = Channel.CreateUnbounded<UnidenFrame>();
    private readonly CancellationTokenSource _cts = new();

    private Task? _readLoop;
    private Task? _staleLoop;
    private PendingQuery? _pending;

    /// <summary>
    /// The command of a query that went unanswered, or null. Its reply may still come, and would be taken as the
    /// answer to the next query of the same command (or, as a bare ERR, of any command), leaving every reply one
    /// behind. So before the next query the link resyncs: see <see cref="ResyncAsync"/>.
    /// </summary>
    private string? _resyncAfter;

    /// <summary>How long a resync waits for its marker reply.</summary>
    public TimeSpan ResyncTimeout { get; set; } = TimeSpan.FromMilliseconds(1500);

    public UnidenLink(ITransport transport) => _transport = transport;

    public string Description => _transport.Description;

    /// <summary>XML blocks open longer than this are emitted as incomplete.</summary>
    public TimeSpan XmlStaleAfter { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Raised on the read thread for every received chunk (before decoding).</summary>
    public event Action<DateTimeOffset, ReadOnlyMemory<byte>>? BytesReceived;

    /// <summary>Raised for every line sent.</summary>
    public event Action<DateTimeOffset, string>? LineSent;

    /// <summary>Raised on the read thread for every frame, solicited or not.</summary>
    public event Action<UnidenFrame>? FrameReceived;

    /// <summary>Frames that did not answer a pending query.</summary>
    public ChannelReader<UnidenFrame> Unsolicited => _unsolicited.Reader;

    /// <summary>Completes when the transport closes (USB unplugged, port closed, link disposed).</summary>
    public Task Completion => _readLoop ?? Task.CompletedTask;

    /// <summary>True once the read loop has ended.</summary>
    public bool IsClosed => _readLoop?.IsCompleted ?? false;

    /// <summary>
    /// PSI pushes are XML frames with the header "PSI,&lt;XML&gt;,". They are never the answer to a
    /// query, even a "PSI,n" query, whose real reply is the plain line "PSI,OK".
    /// </summary>
    public static bool IsPush(UnidenFrame frame) => frame.IsXml && frame.Command == "PSI";

    public async Task OpenAsync(CancellationToken ct)
    {
        await _transport.OpenAsync(ct).ConfigureAwait(false);
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
        _staleLoop = Task.Run(() => StaleLoopAsync(_cts.Token));
    }

    /// <summary>Sends a line without waiting for a reply. CR is appended.</summary>
    public async Task SendAsync(string line, CancellationToken ct)
    {
        LineSent?.Invoke(DateTimeOffset.UtcNow, line);
        await _transport.WriteAsync(Wire.GetBytes(line + "\r"), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a command and waits for the frame that answers it: one starting with the same
    /// 3-letter command, or a bare "ERR"/"NG". Returns null on timeout.
    /// </summary>
    public async Task<UnidenFrame?> QueryAsync(string command, TimeSpan timeout, CancellationToken ct)
    {
        await _queryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsClosed) throw new IOException($"{Description}: connection closed.");
            if (_resyncAfter is { } late) await ResyncAsync(late, ct).ConfigureAwait(false);
            var expected = UnidenFramer.CommandOf(command) ?? command.ToUpperInvariant();
            var pending = new PendingQuery(expected);
            Volatile.Write(ref _pending, pending);
            await SendAsync(command, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                return await pending.Tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _resyncAfter = expected;
                return null;
            }
            finally
            {
                Interlocked.CompareExchange(ref _pending, null, pending);
            }
        }
        finally
        {
            _queryGate.Release();
        }
    }

    /// <summary>
    /// Sends a command whose answer spans several frames (GLT streams every page unasked after one
    /// request). Each matching frame is passed to <paramref name="classify"/>: Skip drops it (e.g. a
    /// stale page from an earlier request), Continue keeps it, Last keeps it and finishes.
    /// Returns an empty list if nothing answered; throws <see cref="TimeoutException"/> if the
    /// stream stalls after the first page.
    /// </summary>
    public async Task<IReadOnlyList<UnidenFrame>> QueryPagedAsync(
        string command, Func<UnidenFrame, PageVerdict> classify, TimeSpan pageTimeout, CancellationToken ct)
    {
        await _queryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsClosed) throw new IOException($"{Description}: connection closed.");
            if (_resyncAfter is { } late) await ResyncAsync(late, ct).ConfigureAwait(false);
            var expected = UnidenFramer.CommandOf(command) ?? command.ToUpperInvariant();
            var pending = new PendingQuery(expected, multi: true);
            Volatile.Write(ref _pending, pending);
            var pages = new List<UnidenFrame>();
            try
            {
                await SendAsync(command, ct).ConfigureAwait(false);
                while (true)
                {
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(pageTimeout);
                    UnidenFrame frame;
                    try
                    {
                        frame = await pending.Frames!.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // More pages (or the whole answer) may still come after this.
                        _resyncAfter = expected;
                        if (pages.Count == 0) return pages;
                        throw new TimeoutException($"{Description}: {command} stopped after {pages.Count} page(s).");
                    }
                    catch (ChannelClosedException)
                    {
                        throw new IOException($"{Description}: connection closed during {command}.");
                    }

                    switch (classify(frame))
                    {
                        case PageVerdict.Skip:
                            continue;
                        case PageVerdict.Continue:
                            pages.Add(frame);
                            continue;
                        default:
                            pages.Add(frame);
                            return pages;
                    }
                }
            }
            finally
            {
                Interlocked.CompareExchange(ref _pending, null, pending);
            }
        }
        finally
        {
            _queryGate.Release();
        }
    }

    /// <summary>
    /// After an unanswered query: sends a marker command (MDL, or VER if MDL was the one unanswered) and drops every
    /// reply until the marker's own answer arrives. The scanner answers in order, so anything late has come by then.
    /// Late replies dropped here go to <see cref="Unsolicited"/> like any other unasked-for frame (bare ERR/NG are
    /// dropped). If the marker isn't answered either, the next query tries again. Called holding the query gate.
    /// </summary>
    private async Task ResyncAsync(string late, CancellationToken ct)
    {
        var marker = late == "MDL" ? "VER" : "MDL";
        var pending = new PendingQuery(marker, multi: true, only: true);
        Volatile.Write(ref _pending, pending);
        try
        {
            await SendAsync(marker, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ResyncTimeout);
            while (true)
            {
                var frame = await pending.Frames!.Reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
                if (frame.Command == marker)
                {
                    _resyncAfter = null;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var chars = new char[Wire.GetMaxCharCount(buffer.Length)];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await _transport.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0) break;
                BytesReceived?.Invoke(DateTimeOffset.UtcNow, buffer.AsMemory(0, n));
                var count = _decoder.GetChars(buffer, 0, n, chars, 0);
                IReadOnlyList<UnidenFrame> frames;
                lock (_framerLock) frames = _framer.Push(chars.AsSpan(0, count));
                foreach (var f in frames) Dispatch(f);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // shutting down
        }
        finally
        {
            _unsolicited.Writer.TryComplete();
            var p = Volatile.Read(ref _pending);
            p?.Tcs.TrySetException(new IOException($"{Description}: connection closed."));
            p?.Frames?.Writer.TryComplete();
        }
    }

    private async Task StaleLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                UnidenFrame? stale;
                lock (_framerLock) stale = _framer.FlushStale(XmlStaleAfter);
                if (stale is not null) Dispatch(stale);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Dispatch(UnidenFrame frame)
    {
        FrameReceived?.Invoke(frame);
        var pending = Volatile.Read(ref _pending);
        if (pending is { OnlyCommand: true } && !IsPush(frame) && frame.Command != pending.Command)
        {
            // Resyncing: everything before the marker's answer is late. Bare ERR/NG answer nothing now.
            if (frame.Text is not ("ERR" or "NG")) _unsolicited.Writer.TryWrite(frame);
            return;
        }
        if (pending is not null &&
            !IsPush(frame) &&
            (frame.Command == pending.Command || frame.Text is "ERR" or "NG"))
        {
            if (pending.Frames is { } frames)
            {
                frames.Writer.TryWrite(frame);
                return;
            }
            if (pending.Tcs.TrySetResult(frame)) return;
        }
        _unsolicited.Writer.TryWrite(frame);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        await _transport.DisposeAsync().ConfigureAwait(false);
        foreach (var t in new[] { _readLoop, _staleLoop })
        {
            if (t is null) continue;
            try { await t.ConfigureAwait(false); } catch { /* shutting down */ }
        }
        _cts.Dispose();
        _queryGate.Dispose();
    }

    private sealed class PendingQuery(string command, bool multi = false, bool only = false)
    {
        public string Command { get; } = command;

        /// <summary>A resync marker: only a frame with this command counts; others are late replies.</summary>
        public bool OnlyCommand { get; } = only;
        public TaskCompletionSource<UnidenFrame> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Set for paged queries: every matching frame is queued here instead of completing Tcs.</summary>
        public Channel<UnidenFrame>? Frames { get; } = multi ? Channel.CreateUnbounded<UnidenFrame>() : null;
    }
}

/// <summary>How a paged query treats one received frame.</summary>
public enum PageVerdict
{
    /// <summary>Not part of this answer (e.g. a stale page left over from an earlier request).</summary>
    Skip,
    /// <summary>A page; more follow.</summary>
    Continue,
    /// <summary>The final page (or a single-frame answer such as ERR/NG).</summary>
    Last,
}
