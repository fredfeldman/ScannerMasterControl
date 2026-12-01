using System.Globalization;
using System.Text;

namespace Uniden.Audio.Rtsp;

public sealed class RtspResponse
{
    public RtspResponse(int status, string reason, IReadOnlyDictionary<string, string> headers, string body)
    {
        Status = status;
        Reason = reason;
        Headers = headers;
        Body = body;
    }

    public int Status { get; }
    public string Reason { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public string Body { get; }

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    public bool IsSuccess => Status is >= 200 and < 300;

    public override string ToString() => $"RTSP {Status} {Reason}";
}

public sealed class RtspException(string message, int? status = null) : IOException(message)
{
    public int? Status { get; } = status;
}

/// <summary>
/// Buffered reader over the RTSP TCP connection. Handles both text responses and, once playing,
/// interleaved binary frames ('$' channel length payload) on the same socket.
/// </summary>
internal sealed class RtspReader(Stream stream)
{
    private readonly byte[] _buf = new byte[64 * 1024];
    private int _start;
    private int _end;

    public async ValueTask<int> PeekByteAsync(CancellationToken ct)
    {
        if (_start == _end && !await FillAsync(ct)) return -1;
        return _buf[_start];
    }

    public async ValueTask<byte> ReadByteAsync(CancellationToken ct)
    {
        if (_start == _end && !await FillAsync(ct)) throw new EndOfStreamException("RTSP connection closed.");
        return _buf[_start++];
    }

    public async ValueTask ReadExactAsync(Memory<byte> dest, CancellationToken ct)
    {
        var done = 0;
        while (done < dest.Length)
        {
            if (_start == _end && !await FillAsync(ct)) throw new EndOfStreamException("RTSP connection closed.");
            var n = Math.Min(_end - _start, dest.Length - done);
            _buf.AsMemory(_start, n).CopyTo(dest[done..]);
            _start += n;
            done += n;
        }
    }

    public async ValueTask<string> ReadLineAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            var b = await ReadByteAsync(ct);
            if (b == '\n') break;
            if (b != '\r') sb.Append((char)b);
            if (sb.Length > 8192) throw new RtspException("RTSP header line too long.");
        }
        return sb.ToString();
    }

    public async Task<RtspResponse> ReadResponseAsync(CancellationToken ct)
    {
        string status;
        do status = await ReadLineAsync(ct); while (status.Length == 0);

        // "RTSP/1.0 200 OK"
        var parts = status.Split(' ', 3);
        if (parts.Length < 2 || !parts[0].StartsWith("RTSP/", StringComparison.Ordinal) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            throw new RtspException($"Not an RTSP response: '{status}'");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            var line = await ReadLineAsync(ct);
            if (line.Length == 0) break;
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var body = "";
        if (headers.TryGetValue("Content-Length", out var len) && int.TryParse(len, out var n) && n > 0)
        {
            if (n > 1 << 20) throw new RtspException("RTSP body too large.");
            var bytes = new byte[n];
            await ReadExactAsync(bytes, ct);
            body = Encoding.UTF8.GetString(bytes);
        }
        return new RtspResponse(code, parts.Length > 2 ? parts[2] : "", headers, body);
    }

    private async ValueTask<bool> FillAsync(CancellationToken ct)
    {
        if (_start > 0 && _start == _end) _start = _end = 0;
        if (_end == _buf.Length)
        {
            Buffer.BlockCopy(_buf, _start, _buf, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }
        var n = await stream.ReadAsync(_buf.AsMemory(_end), ct).ConfigureAwait(false);
        if (n <= 0) return false;
        _end += n;
        return true;
    }
}

/// <summary>Audio description from an SDP body: payload type, encoding, rate, channels and control URL.</summary>
public sealed record SdpAudio(int PayloadType, string Encoding, int ClockRate, int Channels, string? Control, string? SessionControl)
{
    public static SdpAudio Parse(string sdp)
    {
        int? pt = null;
        string? control = null, sessionControl = null;
        var maps = new Dictionary<int, (string Enc, int Rate, int Ch)>();
        var inAudio = false;
        var seenMedia = false;

        foreach (var raw in sdp.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                seenMedia = true;
                inAudio = line.StartsWith("m=audio", StringComparison.Ordinal);
                if (inAudio && pt is null)
                {
                    // m=audio <port> RTP/AVP <pt> [<pt>...]
                    var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length >= 4 && int.TryParse(f[3], out var p)) pt = p;
                }
            }
            else if (line.StartsWith("a=control:", StringComparison.Ordinal))
            {
                var value = line["a=control:".Length..].Trim();
                if (!seenMedia) sessionControl = value;
                else if (inAudio && control is null) control = value;
            }
            else if (inAudio && line.StartsWith("a=rtpmap:", StringComparison.Ordinal))
            {
                // a=rtpmap:<pt> <enc>/<rate>[/<channels>]
                var rest = line["a=rtpmap:".Length..];
                var sp = rest.IndexOf(' ');
                if (sp > 0 && int.TryParse(rest[..sp], out var mpt))
                {
                    var enc = rest[(sp + 1)..].Split('/');
                    var rate = enc.Length > 1 && int.TryParse(enc[1], out var r) ? r : 8000;
                    var ch = enc.Length > 2 && int.TryParse(enc[2], out var c) ? c : 1;
                    maps[mpt] = (enc[0].ToUpperInvariant(), rate, ch);
                }
            }
        }

        if (pt is null) throw new RtspException("SDP has no audio stream.");
        var (encoding, clock, channels) = maps.TryGetValue(pt.Value, out var m) ? m : StaticPayload(pt.Value);
        return new SdpAudio(pt.Value, encoding, clock, channels, control, sessionControl);
    }

    /// <summary>RFC 3551 static payload types.</summary>
    private static (string, int, int) StaticPayload(int pt) => pt switch
    {
        0 => ("PCMU", 8000, 1),
        8 => ("PCMA", 8000, 1),
        10 => ("L16", 44100, 2),
        11 => ("L16", 44100, 1),
        _ => throw new RtspException($"Unsupported RTP payload type {pt} with no rtpmap."),
    };

    public bool IsSupported => Encoding is "PCMU" or "PCMA" or "L16";

    /// <summary>Resolves the track URL against the content base (RFC 2326 C.1.1).</summary>
    public Uri ResolveControl(Uri contentBase)
    {
        var c = Control ?? SessionControl;
        if (string.IsNullOrEmpty(c) || c == "*") return contentBase;
        if (c.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)) return new Uri(c);
        var b = contentBase.ToString();
        return new Uri(b.EndsWith('/') ? b + c : b + "/" + c);
    }
}

/// <summary>RTP fixed header parsing (RFC 3550 §5.1).</summary>
public static class RtpPacket
{
    /// <summary>Returns the payload type and payload slice, or false for a malformed/unsupported packet.</summary>
    public static bool TryParse(ReadOnlySpan<byte> packet, out int payloadType, out ushort sequence, out ReadOnlySpan<byte> payload)
    {
        payloadType = 0;
        sequence = 0;
        payload = default;
        if (packet.Length < 12 || packet[0] >> 6 != 2) return false;

        var padding = (packet[0] & 0x20) != 0;
        var extension = (packet[0] & 0x10) != 0;
        var csrcCount = packet[0] & 0x0F;
        payloadType = packet[1] & 0x7F;
        sequence = (ushort)(packet[2] << 8 | packet[3]);

        var offset = 12 + csrcCount * 4;
        if (extension)
        {
            if (packet.Length < offset + 4) return false;
            var words = packet[offset + 2] << 8 | packet[offset + 3];
            offset += 4 + words * 4;
        }
        var end = packet.Length;
        if (padding && end > 0) end -= packet[end - 1];
        if (offset > end) return false;
        payload = packet[offset..end];
        return true;
    }
}
