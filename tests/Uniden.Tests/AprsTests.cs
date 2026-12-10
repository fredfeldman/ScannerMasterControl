using System.Text;
using ScannerMaster.Aprs;

namespace Uniden.Tests;

public class AprsDecoderTests
{
    private static List<AprsDecoded> Decode(float[] audio, int rate)
    {
        var d = new AprsDecoder(rate);
        var got = new List<AprsDecoded>();
        d.Decoded += got.Add;
        // Feed in uneven chunks, as audio arrives from a device.
        for (var i = 0; i < audio.Length; i += 333) d.Process(audio.AsSpan(i, Math.Min(333, audio.Length - i)));
        return got;
    }

    private static float[] Concat(params float[][] parts) => parts.SelectMany(p => p).ToArray();

    private static float[] Silence(int rate, double seconds) => new float[(int)(rate * seconds)];

    /// <summary>First-order low-pass at <paramref name="corner"/> Hz: the de-emphasis a receiver applies (space ~5 dB down at 300 Hz).</summary>
    private static float[] DeEmphasis(float[] x, int rate, double corner = 300)
    {
        var a = (float)(1 - Math.Exp(-2 * Math.PI * corner / rate));
        var y = new float[x.Length];
        float s = 0;
        for (var i = 0; i < x.Length; i++) y[i] = s += a * (x[i] - s);
        var peak = y.Max(Math.Abs);
        return y.Select(v => v / peak * 0.5f).ToArray();
    }

    /// <summary>First-order high-pass (pre-emphasis without de-emphasis: space louder than mark).</summary>
    private static float[] PreEmphasis(float[] x)
    {
        var y = new float[x.Length];
        for (var i = 1; i < x.Length; i++) y[i] = x[i] - 0.8f * x[i - 1];
        var peak = y.Max(Math.Abs);
        return y.Select(v => v / peak * 0.5f).ToArray();
    }

    private static float[] AddNoise(float[] x, double rms, int seed = 1)
    {
        var r = new Random(seed);
        return x.Select(v => v + (float)(rms * Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble()))).ToArray();
    }

    private static readonly byte[] Frame = Ax25Frame.BuildUi("N0CALL-9", "APRS", "WIDE1-1,WIDE2-1", "!4903.50N/07201.75W>Test ~~ }} 0123456789");

    [Fact]
    public void Crc_matches_the_X25_check_value()
    {
        Assert.Equal(0x906E, Crc16.Compute("123456789"u8));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(48000)]
    public void Decodes_clean_audio_at_common_sample_rates(int rate)
    {
        var audio = Concat(Silence(rate, 0.2), AfskModulator.Modulate(Frame, rate), Silence(rate, 0.2));
        var d = Assert.Single(Decode(audio, rate));
        Assert.Equal("N0CALL-9>APRS,WIDE1-1,WIDE2-1:!4903.50N/07201.75W>Test ~~ }} 0123456789", d.Tnc2);
        Assert.NotNull(d.Packet);
        Assert.Equal(49.058333, d.Packet!.Latitude!.Value, 5);
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(16000)]
    public void Decodes_scanner_like_audio_with_emphasis_and_noise(int rate)
    {
        var frames = Enumerable.Range(0, 10)
            .Select(i => Ax25Frame.BuildUi($"K5TST-{i}", "APDW16", "WIDE2-1", $"=3258.00N/09648.00W-Packet {i} with some text"))
            .ToList();
        var clean = Concat(frames.SelectMany(f => new[] { AfskModulator.Modulate(f, rate, 16), Silence(rate, 0.3) }).ToArray());

        foreach (var shaped in new[] { DeEmphasis(clean, rate), PreEmphasis(clean), clean })
        {
            var noisy = AddNoise(shaped, rms: 0.08); // about 13 dB SNR
            var got = Decode(noisy, rate);
            Assert.Equal(frames.Count, got.Count);
            Assert.Equal(Enumerable.Range(0, 10).Select(i => i == 0 ? "K5TST" : $"K5TST-{i}"), got.Select(g => g.Packet!.Source));
        }
    }

    [Fact]
    public void Quiet_and_dc_offset_audio_still_decodes()
    {
        const int rate = 16000;
        var audio = AfskModulator.Modulate(Frame, rate).Select(v => v * 0.02f + 0.1f).ToArray();
        Assert.Single(Decode(audio, rate));
    }

    [Fact]
    public void Noise_and_voice_like_tones_produce_no_frames()
    {
        const int rate = 16000;
        var noise = AddNoise(new float[rate * 60], 0.3, seed: 7);
        var tones = Enumerable.Range(0, rate * 20).Select(i => (float)(0.3 * Math.Sin(2 * Math.PI * (500 + 300 * Math.Sin(i / 4000.0)) * i / rate))).ToArray();
        Assert.Empty(Decode(Concat(noise, tones), rate));
    }

    [Fact]
    public void A_damaged_frame_is_rejected()
    {
        const int rate = 16000;
        var audio = AfskModulator.Modulate(Frame, rate);
        // Wipe out a few bits in the middle of the frame.
        var mid = audio.Length * 2 / 3;
        for (var i = mid; i < mid + 40; i++) audio[i] = 0;
        Assert.Empty(Decode(audio, rate));
    }

    [Fact]
    public void Parses_the_ax25_header_and_repeated_flag()
    {
        var f = Ax25Frame.TryParse(Ax25Frame.BuildUi("W5ABC-7", "APRS", "N5XYZ-1*,WIDE2-1", ">Hello"))!;
        Assert.Equal("W5ABC-7", f.Source.ToString());
        Assert.Equal("N5XYZ-1*,WIDE2-1", f.Path);
        Assert.True(f.IsAprs);
        Assert.Equal("W5ABC-7>APRS,N5XYZ-1*,WIDE2-1:>Hello", f.ToTnc2());
        Assert.Null(Ax25Frame.TryParse(new byte[] { 1, 2, 3 }));
    }
}

public class AprsPacketTests
{
    private static AprsPacket P(string info, string dest = "APRS") => AprsPacket.Parse("N0CALL", dest, "WIDE1-1", info);

    [Fact]
    public void Uncompressed_position()
    {
        var p = P("!4903.50N/07201.75W-Test 001234");
        Assert.Equal((AprsType.Position, 49.058333, -72.029167, '/', '-', "Test 001234"), (p.Type, p.Latitude!.Value, p.Longitude!.Value, p.SymbolTable, p.SymbolCode, p.Comment));
        Assert.Equal("House", p.SymbolName);
    }

    [Fact]
    public void Position_with_timestamp_course_speed_and_altitude()
    {
        var p = P("@092345z4903.50S/07201.75E>088/036/A=001234Hello");
        Assert.Equal((-49.058333, 72.029167, 88, 36.0, 1234, "Hello", "Car"),
            (p.Latitude!.Value, p.Longitude!.Value, p.Course!.Value, p.SpeedKnots!.Value, p.AltitudeFeet!.Value, p.Comment, p.SymbolName));
    }

    [Fact]
    public void Compressed_position()
    {
        // APRS 1.0.1 spec example: 49°30'N 72°45'W, course 88°, speed 36.2 knots.
        var p = P("=/5L!!<*e7>7P[");
        Assert.Equal(49.5, p.Latitude!.Value, 4);
        Assert.Equal(-72.75, p.Longitude!.Value, 4);
        Assert.Equal((88, '>'), (p.Course!.Value, p.SymbolCode));
        Assert.Equal(36.2, p.SpeedKnots!.Value, 1);
    }

    [Fact]
    public void Mic_e()
    {
        // 33°25.64'N 72°07.74'W, 20 knots, course 251°, altitude 100 m, "Returning".
        var p = P("`d#fn\"O>/\"4{}Test", dest: "S32U6T");
        Assert.Equal(AprsType.MicE, p.Type);
        Assert.Equal(33.427333, p.Latitude!.Value, 5);
        Assert.Equal(-72.129, p.Longitude!.Value, 3);
        Assert.Equal((20.0, 251, 328, "Returning", "Test", "Car"), (p.SpeedKnots!.Value, p.Course!.Value, p.AltitudeFeet!.Value, p.MicEStatus, p.Comment, p.SymbolName));
    }

    [Fact]
    public void Messages_for_me_match_any_ssid_but_not_acks()
    {
        Assert.True(AprsMessages.IsFor(P(":W5ABC-9  :Meet at the club{7"), "w5abc"));
        Assert.True(AprsMessages.IsFor(P(":W5ABC    :Hi"), "W5ABC-10"));
        Assert.False(AprsMessages.IsFor(P(":W5ABCD   :Hi"), "W5ABC"));
        Assert.False(AprsMessages.IsFor(P(":W5ABC-9  :ack7"), "W5ABC"));
        Assert.False(AprsMessages.IsFor(P(":W5ABC-9  :rej12"), "W5ABC"));
        Assert.True(AprsMessages.IsFor(P(":W5ABC-9  :acknowledged, see you"), "W5ABC"));
        Assert.False(AprsMessages.IsFor(P("!3258.00N/09648.00W>W5ABC"), "W5ABC"));
        Assert.False(AprsMessages.IsFor(P(":W5ABC    :Hi"), ""));
    }

    [Fact]
    public void The_simulators_sample_packets_all_build_and_parse()
    {
        // A packet that couldn't be formatted used to stop the simulator's audio (and its recordings) for 10 s.
        var utc = new DateTime(2026, 12, 9, 14, 30, 0, DateTimeKind.Utc);
        for (var i = 0; i < ScannerMaster.App.SimulatedAudioSource.AprsPacketCount; i++)
        {
            var (src, dest, path, info) = ScannerMaster.App.SimulatedAudioSource.AprsPacket(i, utc);
            Assert.DoesNotContain("{0}", info);
            var frame = Ax25Frame.TryParse(Ax25Frame.BuildUi(src, dest, path, info));
            Assert.NotNull(frame);
            Assert.NotEqual(AprsType.Other, AprsPacket.Parse(frame).Type);
        }
        var (s, d, p, text) = ScannerMaster.App.SimulatedAudioSource.AprsPacket(3, utc);
        var message = AprsPacket.Parse(s, d, p, text);
        Assert.Equal(AprsType.Message, message.Type);
        Assert.Equal("Hello from the simulator", message.MessageText);
    }

    [Fact]
    public void Message_object_item_status()
    {
        var m = P(":WB4APR-14:Hello there{001");
        Assert.Equal((AprsType.Message, "WB4APR-14", "Hello there", "001"), (m.Type, m.Addressee, m.MessageText, m.MessageId));

        var o = P(";LEADER   *092345z4903.50N/07201.75W>088/036");
        Assert.Equal((AprsType.Object, "LEADER", true, 88), (o.Type, o.ObjectName, o.ObjectAlive, o.Course!.Value));
        Assert.Equal("LEADER", o.Station);

        var i = P(")AID #2_4903.50N/07201.75WA");
        Assert.Equal((AprsType.Item, "AID #2", false, "Aid station"), (i.Type, i.ObjectName, i.ObjectAlive, i.SymbolName));

        var s = P(">Net Control Center");
        Assert.Equal((AprsType.Status, "Net Control Center"), (s.Type, s.Comment));
    }

    [Fact]
    public void Weather()
    {
        var w = P("@092345z4903.50N/07201.75W_220/004g005t077r001p000P000h50b09900wRSW");
        Assert.Equal(AprsType.Weather, w.Type);
        Assert.Equal("77°F, wind 220° 4 mph gust 5, 50% humidity, 990.0 hPa, rain 0.01 in/h", w.Weather);
        Assert.True(w.HasPosition);

        var pl = P("_10090556c220s004g005t-05r000p000P000h00b10132");
        Assert.Equal("-5°F, wind 220° 4 mph gust 5, 100% humidity, 1013.2 hPa, rain 0.00 in/h", pl.Weather);
    }

    [Fact]
    public void Nmea_and_third_party()
    {
        var n = P("$GPRMC,063909,A,3349.4302,N,11700.3721,W,43.022,89.3,291099,13.6,E*52");
        Assert.Equal((AprsType.Nmea, 33.823837, -117.006202, 89), (n.Type, n.Latitude!.Value, n.Longitude!.Value, n.Course!.Value));

        var t = P("}W1XYZ>APRS,TCPIP,N0CALL*:>Relayed status");
        Assert.Equal((AprsType.Status, "W1XYZ", "Relayed status"), (t.Type, t.Source, t.Comment));
        Assert.StartsWith("via N0CALL", t.Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("!")]
    [InlineData("!99XX.XXN/")]
    [InlineData("`")]
    [InlineData(";short")]
    [InlineData(":short")]
    [InlineData("@0923")]
    [InlineData("=/!!!!")]
    [InlineData("_")]
    [InlineData("random text")]
    public void Malformed_packets_do_not_throw(string info)
    {
        var p = P(info, dest: "S32U6T");
        Assert.Equal(info, p.Info);
    }
}

public sealed class AprsLogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "smc-aprs-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Stores_queries_and_exports_packets()
    {
        using var log = new ScannerMaster.Core.AprsLog(Path.Combine(_dir, "aprs.db"));
        var t0 = new DateTimeOffset(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
        log.Add(t0, "SDS200", "APRS 144.39000 MHz FM", AprsPacket.Parse("W5ABC-9", "APRS", "WIDE1-1", "!3258.00N/09648.00W>Mobile, on the road"));
        log.Add(t0.AddMinutes(1), "SDS200", "", AprsPacket.Parse("K5XYZ", "APRS", "", ":W5ABC-9  :Hi{12"));

        var all = log.Query();
        Assert.Equal(2, log.Count());
        Assert.Equal(["K5XYZ", "W5ABC-9"], all.Select(a => a.Packet.Source));     // newest first
        Assert.Equal(AprsType.Message, all[0].Packet.Type);
        Assert.Equal(32.966667, all[1].Packet.Latitude!.Value, 5);                 // re-parsed on read
        Assert.Equal("W5ABC-9>APRS,WIDE1-1:!3258.00N/09648.00W>Mobile, on the road", all[1].Tnc2);

        Assert.Single(log.Query("road"));
        Assert.Empty(log.Query("100%_"));                                          // LIKE wildcards are literal

        var csv = new StringWriter();
        Assert.Equal(2, ScannerMaster.Core.AprsLog.WriteCsv(csv, all));
        var lines = csv.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("time_local,scanner,channel,from,", lines[0]);
        Assert.Contains("\"Mobile, on the road\"", lines[2]);

        log.Clear();
        Assert.Equal(0, log.Count());
    }

    [Fact]
    public void Decodes_packets_from_a_wav_recording()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "call.wav");
        var frame1 = Ax25Frame.BuildUi("W5ABC-9", "APRS", "WIDE1-1", "!3258.00N/09648.00W>One");
        var frame2 = Ax25Frame.BuildUi("K5XYZ", "APRS", "", ">Two");
        const int rate = 8000;
        var audio = new float[rate / 2].Concat(AfskModulator.Modulate(frame1, rate)).Concat(new float[rate]).Concat(AfskModulator.Modulate(frame2, rate)).ToArray();
        using (var w = new NAudio.Wave.WaveFileWriter(path, new NAudio.Wave.WaveFormat(rate, 16, 2)))   // stereo: first channel used
            foreach (var s in audio) { w.WriteSample(s); w.WriteSample(0); }
        var written = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(path, written);

        var got = ScannerMaster.App.ViewModels.AprsViewModel.DecodeFile(path);

        Assert.Equal(["W5ABC-9", "K5XYZ"], got.Select(g => g.Decoded.Frame.Source.ToString()));
        Assert.Equal("Two", got[1].Decoded.Packet!.Comment);
        // Timed from the end of the recording: the first packet ends about 1.1 s in, the file is about 2.4 s long.
        Assert.InRange((written - got[0].Time.LocalDateTime).TotalSeconds, 0.8, 1.8);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}

public class AprsAudioTapTests
{
    private sealed class FakeSource(int rate) : Uniden.Audio.IAudioSource
    {
        public string Description => "fake";
        public NAudio.Wave.WaveFormat Format { get; } = new(rate, 16, 1);
        public bool IsRunning => true;
        public event Action<ReadOnlyMemory<byte>>? DataAvailable;
        public event Action<Exception?>? Stopped { add { } remove { } }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public int Listeners => DataAvailable?.GetInvocationList().Length ?? 0;

        public void Push(float[] audio)
        {
            // 20 ms chunks of 16-bit PCM, like a capture device.
            var chunk = Format.SampleRate / 50;
            for (var i = 0; i < audio.Length; i += chunk)
            {
                var n = Math.Min(chunk, audio.Length - i);
                var bytes = new byte[n * 2];
                for (var k = 0; k < n; k++) BitConverter.TryWriteBytes(bytes.AsSpan(k * 2), (short)(audio[i + k] * 32767));
                DataAvailable?.Invoke(bytes);
            }
        }
    }

    [Fact]
    public async Task Decodes_live_audio_off_the_audio_thread_and_detaches()
    {
        var source = new FakeSource(16000);
        var got = new TaskCompletionSource<AprsDecoded>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var tap = new ScannerMaster.App.AprsAudioTap(source))
        {
            tap.Decoded += d => got.TrySetResult(d);
            Assert.Equal(1, source.Listeners);
            source.Push(AfskModulator.Modulate(Ax25Frame.BuildUi("W5ABC-9", "APRS", "WIDE1-1", ">Live"), 16000).Concat(new float[3200]).ToArray());
            var d = await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("W5ABC-9>APRS,WIDE1-1:>Live", d.Tnc2);
        }
        Assert.Equal(0, source.Listeners);
    }
}
