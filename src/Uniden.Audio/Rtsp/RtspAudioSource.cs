using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NAudio.Codecs;
using NAudio.Wave;

namespace Uniden.Audio.Rtsp;

/// <summary>
/// RTSP/RTP audio client for the SDS200 network stream. One TCP connection carries every request.
/// It tries RTP interleaved over that connection first, then falls back to RTP over UDP. It decodes
/// PCMU, PCMA or L16 to 16-bit PCM.
///
/// The scanner's RTSP server looks fragile: it may accept only one client, and it stopped accepting
/// connections after a client left without a TEARDOWN. So this class always tears down on stop.
/// </summary>
public sealed class RtspAudioSource : IAudioSource
{
    public const int DefaultPort = 554;

    private readonly Uri _uri;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private TcpClient? _tcp;
    private Stream? _stream;
    private RtspReader? _reader;
    private UdpClient? _rtpUdp;
    private UdpClient? _rtcpUdp;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private Task? _keepAliveLoop;
    private int _cseq;
    private string? _session;
    private TimeSpan _sessionTimeout = TimeSpan.FromSeconds(60);
    private int _rtpChannel;
    private SdpAudio? _sdp;
    private bool _stopping;

    public RtspAudioSource(Uri uri, TimeSpan? timeout = null)
    {
        _uri = uri;
        _timeout = timeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>The SDS200 audio stream URL as used by ProScan and VLC.</summary>
    public static Uri ScannerUri(string host, int port = DefaultPort) => new($"rtsp://{host}:{port}/au:scanner.au");

    public string Description => _uri.ToString();

    public WaveFormat Format { get; private set; } = new(8000, 16, 1);

    public bool IsRunning => _receiveLoop is { IsCompleted: false };

    /// <summary>"TCP interleaved" or "UDP" once playing.</summary>
    public string? TransportMode { get; private set; }

    /// <summary>Codec description from the SDP, e.g. "PCMU/8000".</summary>
    public string? Codec => _sdp is null ? null : $"{_sdp.Encoding}/{_sdp.ClockRate}{(_sdp.Channels > 1 ? $"/{_sdp.Channels}" : "")}";

    public event Action<ReadOnlyMemory<byte>>? DataAvailable;
    public event Action<Exception?>? Stopped;

    public async Task StartAsync(CancellationToken ct)
    {
        if (_tcp is not null) throw new InvalidOperationException("Already started.");
        _stopping = false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        var t = timeout.Token;

        try
        {
            _tcp = new TcpClient { NoDelay = true };
            try
            {
                await _tcp.ConnectAsync(_uri.Host, _uri.IsDefaultPort || _uri.Port < 0 ? DefaultPort : _uri.Port, t);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                throw new RtspException(
                    $"{_uri.Host} refused the RTSP connection. Another client (ProScan, VLC) may be streaming, or the " +
                    "scanner's audio server is stuck: power-cycle the scanner.");
            }
            _stream = _tcp.GetStream();
            _reader = new RtspReader(_stream);

            var describe = await RequestAsync("DESCRIBE", _uri, t, ("Accept", "application/sdp"));
            if (!describe.IsSuccess) throw new RtspException($"DESCRIBE failed: {describe}", describe.Status);
            _sdp = SdpAudio.Parse(describe.Body);
            if (!_sdp.IsSupported) throw new RtspException($"Unsupported audio codec {_sdp.Encoding}.");
            Format = new WaveFormat(_sdp.ClockRate, 16, _sdp.Channels);

            var baseUri = describe.Header("Content-Base") is { } cb ? new Uri(cb) : _uri;
            var track = _sdp.ResolveControl(baseUri);

            // Interleaved first (one socket, survives NAT/firewalls), UDP if refused.
            var setup = await RequestAsync("SETUP", track, t, ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1"));
            if (setup.IsSuccess)
            {
                TransportMode = "TCP interleaved";
                _rtpChannel = ParseInterleaved(setup.Header("Transport")) ?? 0;
            }
            else
            {
                (_rtpUdp, _rtcpUdp) = OpenUdpPair();
                var rtpPort = ((IPEndPoint)_rtpUdp.Client.LocalEndPoint!).Port;
                setup = await RequestAsync("SETUP", track, t, ("Transport", $"RTP/AVP;unicast;client_port={rtpPort}-{rtpPort + 1}"));
                if (!setup.IsSuccess) throw new RtspException($"SETUP failed: {setup}", setup.Status);
                TransportMode = "UDP";
            }
            ParseSession(setup.Header("Session"));

            var play = await RequestAsync("PLAY", baseUri, t, ("Range", "npt=0.000-"));
            if (!play.IsSuccess) throw new RtspException($"PLAY failed: {play}", play.Status);

            _cts = new CancellationTokenSource();
            _receiveLoop = Task.Run(() => TransportMode == "UDP" ? ReceiveUdpAsync(_cts.Token) : ReceiveInterleavedAsync(_cts.Token));
            _keepAliveLoop = Task.Run(() => KeepAliveAsync(_cts.Token));
        }
        catch
        {
            await TearDownAsync(sendTeardown: _session is not null);
            throw;
        }
    }

    public Task StopAsync()
    {
        _stopping = true;
        return TearDownAsync(sendTeardown: true);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    // ------------------------------------------------------------------ requests

    private async Task<RtspResponse> RequestAsync(string method, Uri uri, CancellationToken ct, params (string Name, string Value)[] headers)
    {
        await SendRequestAsync(method, uri, ct, headers);
        // Only used before PLAY (or in UDP mode), when no interleaved data shares the socket.
        return await _reader!.ReadResponseAsync(ct);
    }

    private async Task SendRequestAsync(string method, Uri uri, CancellationToken ct, params (string Name, string Value)[] headers)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{method} {uri} RTSP/1.0\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"CSeq: {Interlocked.Increment(ref _cseq)}\r\n");
        sb.Append("User-Agent: ScannerMasterControl\r\n");
        if (_session is not null) sb.Append(CultureInfo.InvariantCulture, $"Session: {_session}\r\n");
        foreach (var (name, value) in headers) sb.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
        sb.Append("\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());

        await _writeLock.WaitAsync(ct);
        try
        {
            await _stream!.WriteAsync(bytes, ct);
            await _stream.FlushAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void ParseSession(string? header)
    {
        if (header is null) throw new RtspException("SETUP reply has no Session header.");
        var parts = header.Split(';');
        _session = parts[0].Trim();
        foreach (var p in parts.Skip(1))
        {
            var kv = p.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim().Equals("timeout", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(kv[1].Trim(), out var secs) && secs > 0)
                _sessionTimeout = TimeSpan.FromSeconds(secs);
        }
    }

    private static int? ParseInterleaved(string? transport)
    {
        if (transport is null) return null;
        foreach (var p in transport.Split(';'))
        {
            var kv = p.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim() == "interleaved")
            {
                var first = kv[1].Split('-')[0];
                if (int.TryParse(first, out var ch)) return ch;
            }
        }
        return null;
    }

    private static (UdpClient Rtp, UdpClient Rtcp) OpenUdpPair()
    {
        // RTP wants an even port with RTCP on the next one.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var rtp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            var port = ((IPEndPoint)rtp.Client.LocalEndPoint!).Port;
            if (port % 2 == 0 && port < 65535)
            {
                try { return (rtp, new UdpClient(new IPEndPoint(IPAddress.Any, port + 1))); }
                catch (SocketException) { }
            }
            rtp.Dispose();
        }
        throw new RtspException("Could not allocate a UDP port pair for RTP.");
    }

    // ------------------------------------------------------------------ receive

    private async Task ReceiveInterleavedAsync(CancellationToken ct)
    {
        Exception? error = null;
        var header = new byte[3];
        var payload = new byte[65536];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var first = await _reader!.PeekByteAsync(ct);
                if (first < 0) break;
                if (first == '$')
                {
                    await _reader.ReadByteAsync(ct);
                    await _reader.ReadExactAsync(header, ct);
                    var channel = header[0];
                    var len = header[1] << 8 | header[2];
                    await _reader.ReadExactAsync(payload.AsMemory(0, len), ct);
                    if (channel == _rtpChannel) HandleRtp(payload.AsSpan(0, len));
                }
                else
                {
                    // A reply to a keep-alive, interleaved between media frames.
                    await _reader.ReadResponseAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            error = ex;
        }
        if (!_stopping) Stopped?.Invoke(error ?? new RtspException("Scanner closed the audio stream."));
    }

    private async Task ReceiveUdpAsync(CancellationToken ct)
    {
        Exception? error = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var r = await _rtpUdp!.ReceiveAsync(ct);
                HandleRtp(r.Buffer);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            error = ex;
        }
        if (!_stopping) Stopped?.Invoke(error);
    }

    private byte[] _pcm = new byte[4096];

    private void HandleRtp(ReadOnlySpan<byte> packet)
    {
        if (!RtpPacket.TryParse(packet, out var pt, out _, out var payload) || pt != _sdp!.PayloadType || payload.IsEmpty)
            return;

        var samples = _sdp.Encoding == "L16" ? payload.Length / 2 : payload.Length;
        if (_pcm.Length < samples * 2) _pcm = new byte[samples * 2];
        var outSpan = _pcm.AsSpan(0, samples * 2);
        Decode(_sdp.Encoding, payload, outSpan);
        DataAvailable?.Invoke(_pcm.AsMemory(0, samples * 2));
    }

    /// <summary>Decodes one RTP payload to little-endian 16-bit PCM.</summary>
    public static void Decode(string encoding, ReadOnlySpan<byte> payload, Span<byte> pcm)
    {
        switch (encoding)
        {
            case "PCMU":
                for (var i = 0; i < payload.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm[(i * 2)..], MuLawDecoder.MuLawToLinearSample(payload[i]));
                break;
            case "PCMA":
                for (var i = 0; i < payload.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm[(i * 2)..], ALawDecoder.ALawToLinearSample(payload[i]));
                break;
            case "L16": // network byte order
                for (var i = 0; i + 1 < payload.Length; i += 2)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm[i..], BinaryPrimitives.ReadInt16BigEndian(payload[i..]));
                break;
            default:
                throw new NotSupportedException(encoding);
        }
    }

    private async Task KeepAliveAsync(CancellationToken ct)
    {
        var every = TimeSpan.FromSeconds(Math.Max(5, _sessionTimeout.TotalSeconds / 2));
        try
        {
            using var timer = new PeriodicTimer(every);
            while (await timer.WaitForNextTickAsync(ct))
            {
                // In TCP mode the receive loop consumes the reply; in UDP mode nobody reads the
                // control socket, so read it here.
                if (TransportMode == "UDP")
                    await RequestAsync("GET_PARAMETER", _uri, ct);
                else
                    await SendRequestAsync("GET_PARAMETER", _uri, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------ shutdown

    private async Task TearDownAsync(bool sendTeardown)
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();

        if (sendTeardown && _stream is not null && _session is not null)
        {
            try
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await SendRequestAsync("TEARDOWN", _uri, t.Token);
                // Give the server a moment to process it before the socket closes.
                await Task.Delay(100, CancellationToken.None);
            }
            catch { /* best effort */ }
        }

        _rtpUdp?.Dispose();
        _rtcpUdp?.Dispose();
        _tcp?.Dispose();
        foreach (var task in new[] { _receiveLoop, _keepAliveLoop })
        {
            if (task is null) continue;
            try { await task; } catch { /* already reported */ }
        }
        _tcp = null;
        _stream = null;
        _reader = null;
        _rtpUdp = _rtcpUdp = null;
        _receiveLoop = _keepAliveLoop = null;
        _session = null;
        cts?.Dispose();
    }
}
