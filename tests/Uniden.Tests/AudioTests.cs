using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NAudio.Wave;
using Uniden.Audio;
using Uniden.Audio.Rtsp;
using Uniden.Session;

namespace Uniden.Tests;

public class RtpAndSdpTests
{
    private const string Sdp = """
        v=0
        o=- 0 0 IN IP4 192.168.50.175
        s=Scanner Audio
        c=IN IP4 0.0.0.0
        t=0 0
        a=control:*
        m=audio 0 RTP/AVP 0
        a=rtpmap:0 PCMU/8000
        a=control:trackID=1
        """;

    [Fact]
    public void Sdp_parses_codec_and_resolves_track_control()
    {
        var sdp = SdpAudio.Parse(Sdp);
        Assert.Equal((0, "PCMU", 8000, 1), (sdp.PayloadType, sdp.Encoding, sdp.ClockRate, sdp.Channels));
        Assert.True(sdp.IsSupported);
        Assert.Equal("rtsp://h:554/au:scanner.au/trackID=1", sdp.ResolveControl(new Uri("rtsp://h:554/au:scanner.au")).ToString());
        Assert.Equal("rtsp://h/x/trackID=1", sdp.ResolveControl(new Uri("rtsp://h/x/")).ToString());
    }

    [Fact]
    public void Sdp_static_payload_without_rtpmap_and_absolute_control()
    {
        var sdp = SdpAudio.Parse("m=audio 0 RTP/AVP 8\r\na=control:rtsp://other/track\r\n");
        Assert.Equal("PCMA", sdp.Encoding);
        Assert.Equal("rtsp://other/track", sdp.ResolveControl(new Uri("rtsp://h/")).ToString());
        Assert.Throws<RtspException>(() => SdpAudio.Parse("m=video 0 RTP/AVP 96\r\n"));
    }

    [Fact]
    public void Rtp_header_with_csrc_extension_and_padding()
    {
        // V=2 P=1 X=1 CC=1, PT=0, seq=0x1234, ts, ssrc, 1 CSRC, ext (1 word), payload 3 bytes, 2 bytes padding
        byte[] pkt =
        [
            0b1011_0001, 0x00, 0x12, 0x34, 0, 0, 0, 0, 0, 0, 0, 0,
            1, 2, 3, 4,
            0xBE, 0xDE, 0x00, 0x01, 9, 9, 9, 9,
            0xAA, 0xBB, 0xCC,
            0x00, 0x02,
        ];
        Assert.True(RtpPacket.TryParse(pkt, out var pt, out var seq, out var payload));
        Assert.Equal(0, pt);
        Assert.Equal(0x1234, seq);
        Assert.Equal([0xAA, 0xBB, 0xCC], payload.ToArray());

        Assert.False(RtpPacket.TryParse([0x40, 0, 0], out _, out _, out _)); // too short / wrong version
    }

    [Fact]
    public void G711_and_l16_decode()
    {
        var pcm = new byte[4];
        RtspAudioSource.Decode("PCMU", [0xFF, 0x00], pcm);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(pcm));        // μ-law 0xFF = silence
        Assert.Equal(-32124, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(2)));

        RtspAudioSource.Decode("PCMA", [0xD5, 0x55], pcm);
        Assert.Equal(8, BinaryPrimitives.ReadInt16LittleEndian(pcm));        // A-law near-zero codes
        Assert.Equal(-8, BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(2)));

        RtspAudioSource.Decode("L16", [0x12, 0x34, 0xFF, 0xFE], pcm);
        Assert.Equal([0x34, 0x12, 0xFE, 0xFF], pcm);
    }
}

/// <summary>
/// Minimal RTSP server modelled on what the SDS200 is expected to do: DESCRIBE → SDP (PCMU/8000),
/// SETUP over TCP interleaved (or 461 to force UDP), PLAY, then N RTP packets.
/// </summary>
internal sealed class FakeRtspServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly bool _refuseTcp;
    private readonly int _packets;
    private readonly Task _serve;

    public List<string> Requests { get; } = [];
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public Uri Uri => new($"rtsp://127.0.0.1:{Port}/au:scanner.au");

    public FakeRtspServer(bool refuseTcp, int packets)
    {
        _refuseTcp = refuseTcp;
        _packets = packets;
        _listener.Start();
        _serve = Task.Run(ServeAsync);
    }

    /// <summary>Payload of packet i: 160 μ-law bytes all equal to (byte)i, so receivers can check order.</summary>
    public static byte PayloadByte(int i) => (byte)(0x80 + i);

    private async Task ServeAsync()
    {
        using var client = await _listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII);
        int? clientRtpPort = null;
        var interleaved = false;

        while (true)
        {
            var requestLine = await reader.ReadLineAsync();
            if (requestLine is null) return;
            if (requestLine.Length == 0) continue;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var l = await reader.ReadLineAsync(); !string.IsNullOrEmpty(l); l = await reader.ReadLineAsync())
                headers[l[..l.IndexOf(':')]] = l[(l.IndexOf(':') + 1)..].Trim();
            lock (Requests) Requests.Add(requestLine.Split(' ')[0]);
            var cseq = headers["CSeq"];
            var method = requestLine.Split(' ')[0];

            async Task Reply(string status, string extra = "", string body = "")
            {
                var msg = $"RTSP/1.0 {status}\r\nCSeq: {cseq}\r\n{extra}" +
                          (body.Length > 0 ? $"Content-Type: application/sdp\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\n" : "") +
                          "\r\n" + body;
                var bytes = Encoding.ASCII.GetBytes(msg);
                await stream.WriteAsync(bytes);
            }

            switch (method)
            {
                case "DESCRIBE":
                    await Reply("200 OK", body: "v=0\r\ns=Scanner\r\nm=audio 0 RTP/AVP 0\r\na=rtpmap:0 PCMU/8000\r\na=control:trackID=1\r\n");
                    break;
                case "SETUP":
                    var transport = headers["Transport"];
                    if (transport.Contains("TCP"))
                    {
                        if (_refuseTcp) { await Reply("461 Unsupported Transport"); break; }
                        interleaved = true;
                        await Reply("200 OK", $"Transport: {transport}\r\nSession: ABC123;timeout=60\r\n");
                    }
                    else
                    {
                        var cp = transport.Split(';').First(p => p.StartsWith("client_port="))["client_port=".Length..];
                        clientRtpPort = int.Parse(cp.Split('-')[0]);
                        await Reply("200 OK", $"Transport: {transport};server_port=6970-6971\r\nSession: ABC123;timeout=60\r\n");
                    }
                    break;
                case "PLAY":
                    await Reply("200 OK", "Session: ABC123\r\n");
                    await SendMediaAsync(stream, interleaved, clientRtpPort);
                    break;
                case "TEARDOWN":
                    await Reply("200 OK");
                    return;
                default:
                    await Reply("200 OK");
                    break;
            }
        }
    }

    private async Task SendMediaAsync(NetworkStream stream, bool interleaved, int? udpPort)
    {
        using var udp = new UdpClient();
        for (var i = 0; i < _packets; i++)
        {
            var rtp = new byte[12 + 160];
            rtp[0] = 0x80;
            rtp[1] = 0; // PCMU
            BinaryPrimitives.WriteUInt16BigEndian(rtp.AsSpan(2), (ushort)i);
            rtp.AsSpan(12).Fill(PayloadByte(i));
            if (interleaved)
            {
                var frame = new byte[4 + rtp.Length];
                frame[0] = (byte)'$';
                frame[1] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)rtp.Length);
                rtp.CopyTo(frame, 4);
                await stream.WriteAsync(frame);
            }
            else
            {
                await udp.SendAsync(rtp, new IPEndPoint(IPAddress.Loopback, udpPort!.Value));
                await Task.Delay(2);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        try { await _serve.WaitAsync(TimeSpan.FromSeconds(2)); } catch { /* ended */ }
    }
}

[Collection(NetworkTestCollection.Name)]
public class RtspClientTests
{
    private static async Task<(List<short> Samples, RtspAudioSource Src, FakeRtspServer Server)> StreamAsync(bool refuseTcp, int packets)
    {
        var server = new FakeRtspServer(refuseTcp, packets);
        var src = new RtspAudioSource(server.Uri);
        var samples = new List<short>();
        var done = new TaskCompletionSource();
        src.DataAvailable += pcm =>
        {
            lock (samples)
            {
                for (var i = 0; i + 1 < pcm.Length; i += 2) samples.Add(BinaryPrimitives.ReadInt16LittleEndian(pcm.Span[i..]));
                if (samples.Count >= packets * 160) done.TrySetResult();
            }
        };
        await src.StartAsync(CancellationToken.None);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return (samples, src, server);
    }

    [Fact]
    public async Task Streams_over_tcp_interleaved_and_tears_down()
    {
        var (samples, src, server) = await StreamAsync(refuseTcp: false, packets: 50);
        await using var _ = server;

        Assert.Equal("TCP interleaved", src.TransportMode);
        Assert.Equal("PCMU/8000", src.Codec);
        Assert.Equal(new WaveFormat(8000, 16, 1), src.Format);
        Assert.Equal(50 * 160, samples.Count);
        // Packets arrive in order with the expected decoded value.
        Assert.Equal(NAudio.Codecs.MuLawDecoder.MuLawToLinearSample(FakeRtspServer.PayloadByte(0)), samples[0]);
        Assert.Equal(NAudio.Codecs.MuLawDecoder.MuLawToLinearSample(FakeRtspServer.PayloadByte(49)), samples[^1]);

        await src.StopAsync();
        await Task.Delay(200);
        lock (server.Requests) Assert.Equal(["DESCRIBE", "SETUP", "PLAY", "TEARDOWN"], server.Requests);
    }

    [Fact]
    public async Task Falls_back_to_udp_when_tcp_transport_is_refused()
    {
        var (samples, src, server) = await StreamAsync(refuseTcp: true, packets: 20);
        await using var _ = server;

        Assert.Equal("UDP", src.TransportMode);
        Assert.True(samples.Count >= 20 * 160);
        await src.StopAsync();
        await Task.Delay(200);
        lock (server.Requests) Assert.Equal(["DESCRIBE", "SETUP", "SETUP", "PLAY", "TEARDOWN"], server.Requests);
    }

    [Fact]
    public async Task Refused_connection_explains_likely_causes()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop(); // nothing listening now

        await using var src = new RtspAudioSource(new Uri($"rtsp://127.0.0.1:{port}/au:scanner.au"));
        var ex = await Assert.ThrowsAsync<RtspException>(() => src.StartAsync(CancellationToken.None));
        Assert.Contains("power-cycle", ex.Message);
    }
}

/// <summary>An audio source the test pushes PCM into by hand.</summary>
internal sealed class ManualAudioSource : IAudioSource
{
    public string Description => "manual";
    public WaveFormat Format { get; } = new(8000, 16, 1);
    public bool IsRunning => true;
    public event Action<ReadOnlyMemory<byte>>? DataAvailable;
    public event Action<Exception?>? Stopped { add { } remove { } }
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Pushes <paramref name="ms"/> milliseconds of a constant sample value.</summary>
    public void Push(int ms, short value)
    {
        var bytes = new byte[8 * ms * 2];
        for (var i = 0; i < bytes.Length; i += 2) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i), value);
        DataAvailable?.Invoke(bytes);
    }
}

public sealed class RecorderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smc-rec-" + Guid.NewGuid().ToString("N"));

    private static CallRecord Call(string channel, string? tg) =>
        new(new DateTimeOffset(2026, 12, 1, 15, 4, 5, TimeSpan.Zero), null, "S", "D", channel, tg, null, null, null, null);

    [Fact]
    public void Writes_preroll_plus_call_audio_to_a_named_wav()
    {
        var src = new ManualAudioSource();
        using var rec = new CallAudioRecorder(src, _dir, TimeSpan.FromMilliseconds(500));

        src.Push(2000, 1);              // older than the pre-roll window: dropped
        src.Push(500, 2);               // pre-roll
        var path = rec.Begin(Call("DFD Fire/2", "32021"));
        src.Push(1000, 3);              // the call
        Assert.Equal(path, rec.End());
        src.Push(500, 4);               // after the call: not recorded

        Assert.Matches(@"\\\d{4}-\d{2}-\d{2}\\\d{6}_DFD_Fire_2_TG32021\.wav$", path);
        using var wav = new WaveFileReader(path);
        Assert.Equal(src.Format, wav.WaveFormat);
        Assert.Equal(1.5, wav.TotalTime.TotalSeconds, 2);
        var buf = new byte[(int)wav.Length];
        wav.ReadExactly(buf);
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(buf));
        Assert.Equal(3, BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(buf.Length - 2)));
    }

    [Fact]
    public void Back_to_back_calls_get_separate_files()
    {
        var src = new ManualAudioSource();
        using var rec = new CallAudioRecorder(src, _dir, TimeSpan.Zero);

        var a = rec.Begin(Call("A", null));
        src.Push(100, 1);
        var b = rec.Begin(Call("A", null));   // same second, same name → suffixed
        src.Push(100, 1);
        rec.End();

        Assert.NotEqual(a, b);
        Assert.EndsWith("_2.wav", b);
        Assert.True(File.Exists(a) && File.Exists(b));
        Assert.False(rec.IsRecording);
        Assert.Null(rec.End());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
