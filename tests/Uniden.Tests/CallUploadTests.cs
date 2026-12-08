using System.Net;
using ScannerMaster.Core;
using Xunit;

namespace Uniden.Tests;

public class CallUploadTests : IDisposable
{
    private readonly string _wav = Path.Combine(Path.GetTempPath(), $"smc-upload-test-{Guid.NewGuid():N}.wav");

    public CallUploadTests() => File.WriteAllBytes(_wav, [1, 2, 3, 4]);

    public void Dispose() => File.Delete(_wav);

    private sealed class FakeServer : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, Dictionary<string, string> Fields, byte[]? File)> Requests { get; } = [];
        public Queue<HttpResponseMessage> Replies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var fields = new Dictionary<string, string>();
            byte[]? file = null;
            if (request.Content is MultipartFormDataContent form)
                foreach (var part in form)
                {
                    if (part.Headers.ContentDisposition?.FileName is not null) file = await part.ReadAsByteArrayAsync(ct);
                    else fields[part.Headers.ContentDisposition!.Name!.Trim('"')] = await part.ReadAsStringAsync(ct);
                }
            else if (request.Content is not null) file = await request.Content.ReadAsByteArrayAsync(ct);
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.ToString(), fields, file));
            lock (Replies) return Replies.Count > 0 ? Replies.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private UploadCall Call(long tg = 1234) =>
        new(_wav, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), 4.5, tg, 7001, 851_012_500, "County P25", "Fire Dispatch", "SDS200");

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    private static Task<byte[]> FakeM4a(string path, CancellationToken ct) => Task.FromResult(new byte[] { 0xAA, 0xBB });

    [Fact]
    public async Task Rdio_scanner_gets_the_wav_and_the_call_details()
    {
        var server = new FakeServer();
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a);
        uploader.Targets = [new UploadTarget(UploadKind.RdioScanner, true, "http://rdio.local:3000/", "k3y", "5")];
        Assert.Equal(1, uploader.Enqueue(Call()));
        await Until(() => uploader.Sent == 1);

        var r = Assert.Single(server.Requests);
        Assert.Equal("http://rdio.local:3000/api/call-upload", r.Url);
        Assert.Equal("k3y", r.Fields["key"]);
        Assert.Equal("5", r.Fields["system"]);
        Assert.Equal("1234", r.Fields["talkgroup"]);
        Assert.Equal("7001", r.Fields["source"]);
        Assert.Equal("851012500", r.Fields["frequency"]);
        Assert.Equal("1800000000", r.Fields["dateTime"]);
        Assert.Equal("Fire Dispatch", r.Fields["talkgroupLabel"]);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, r.File);
    }

    [Fact]
    public async Task OpenMhz_gets_aac_at_the_systems_upload_address()
    {
        var server = new FakeServer();
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a);
        uploader.Targets = [new UploadTarget(UploadKind.OpenMhz, true, "", "key", "county")];
        uploader.Enqueue(Call());
        await Until(() => uploader.Sent == 1);

        var r = Assert.Single(server.Requests);
        Assert.Equal("https://api.openmhz.com/county/upload", r.Url);
        Assert.Equal("1234", r.Fields["talkgroup_num"]);
        Assert.Equal("1800000005", r.Fields["stop_time"]);
        Assert.Contains("7001", r.Fields["source_list"]);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, r.File);
    }

    [Fact]
    public async Task Broadcastify_describes_the_call_then_puts_the_audio_where_it_is_told()
    {
        var server = new FakeServer();
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("0 https://upload.example/abc?sig=1") });
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a);
        uploader.Targets = [new UploadTarget(UploadKind.Broadcastify, true, "", "key", "42")];
        uploader.Enqueue(Call());
        await Until(() => uploader.Sent == 1);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("https://api.broadcastify.com/call-upload", server.Requests[0].Url);
        Assert.Equal("42", server.Requests[0].Fields["systemId"]);
        Assert.Equal("851.0125", server.Requests[0].Fields["freq"]);
        Assert.Equal("m4a", server.Requests[0].Fields["enc"]);
        Assert.Equal(HttpMethod.Put, server.Requests[1].Method);
        Assert.Equal("https://upload.example/abc?sig=1", server.Requests[1].Url);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, server.Requests[1].File);
    }

    [Fact]
    public async Task A_server_error_is_retried_but_a_wrong_key_is_not()
    {
        var server = new FakeServer();
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.OK));
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Invalid API key") });
        var logs = new List<string>();
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a, delay: (_, _) => Task.CompletedTask);
        uploader.Log += m => { lock (logs) logs.Add(m); };
        uploader.Targets = [new UploadTarget(UploadKind.RdioScanner, true, "http://rdio", "k", "1")];

        uploader.Enqueue(Call());
        await Until(() => uploader.Sent == 1);
        uploader.Enqueue(Call());
        await Until(() => uploader.Failed == 1);
        Assert.Equal(3, server.Requests.Count);
        Assert.Equal(0, uploader.Pending);
        Assert.Contains(logs, m => m.Contains("Invalid API key"));
    }

    private sealed class StuckServer : HttpMessageHandler
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Started;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Started);
            await Release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Conventional_calls_go_out_only_on_the_channels_listed()
    {
        var server = new FakeServer();
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("0 https://bcfy.upload/abc") });
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a);
        var target = new UploadTarget(UploadKind.Broadcastify, true, "", "k", "42", Channels: "154.430=1, 155.1 = 2");
        uploader.Targets = [target];

        var onChannel = Call() with { Talkgroup = null, FrequencyHz = 154_430_500 };   // within the 1 kHz the scanner may round by
        Assert.Equal(1, target.Resolve(onChannel)!.Talkgroup);
        Assert.Equal(2, target.Resolve(Call() with { Talkgroup = null, FrequencyHz = 155_100_000 })!.Talkgroup);
        Assert.Null(target.Resolve(Call() with { Talkgroup = null, FrequencyHz = 154_440_000 }));
        Assert.Null(target.Resolve(Call() with { Talkgroup = null, FrequencyHz = null }));
        Assert.True(target.Wants(Call()));   // trunked calls still go by talkgroup

        Assert.Equal(1, uploader.Enqueue(onChannel));
        await Until(() => uploader.Sent == 1);
        Assert.Equal("1", server.Requests[0].Fields["tg"]);
        Assert.Equal("154.4305", server.Requests[0].Fields["freq"]);

        Assert.Contains("channel list", (target with { Channels = "154.430, marine 16" }).Problem());
        Assert.Null(ChannelMap.Find("154.430=1, oops", 154_430_000));   // a list that can't all be read sends nothing
    }

    [Fact]
    public async Task Each_calls_outcome_is_reported_as_it_happens()
    {
        var server = new FakeServer();
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.OK));
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Invalid API key") });
        var results = new List<(long? Id, string Status)>();
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a, delay: (_, _) => Task.CompletedTask);
        uploader.Result += (c, _, s) => { lock (results) results.Add((c.CallId, s)); };
        uploader.Targets = [new UploadTarget(UploadKind.RdioScanner, true, "http://rdio", "k", "1")];

        uploader.Enqueue(Call() with { CallId = 5 });
        await Until(() => uploader.Sent == 1);
        uploader.Enqueue(Call() with { CallId = 6 });
        await Until(() => uploader.Failed == 1);
        lock (results)
        {
            Assert.Equal(["waiting", "trying again", "sent"], results.Where(r => r.Id == 5).Select(r => r.Status.Split(' ')[0] == "trying" ? "trying again" : r.Status));
            Assert.Equal("failed (401 Unauthorized: Invalid API key)", results.Last(r => r.Id == 6).Status);
        }
    }

    [Fact]
    public async Task Send_test_goes_straight_out_and_says_why_not()
    {
        var server = new FakeServer();
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.OK));
        server.Replies.Enqueue(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("Invalid API key") });
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a);
        var target = new UploadTarget(UploadKind.RdioScanner, true, "http://rdio", "k", "1");

        Assert.Null(await uploader.TestAsync(target, Call()));
        Assert.Equal("401 Unauthorized: Invalid API key", await uploader.TestAsync(target, Call()));
        Assert.Contains("API key", await uploader.TestAsync(target with { ApiKey = "" }, Call()));
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(0, uploader.Sent + uploader.Failed + uploader.Pending);   // tests don't count as uploads
    }

    [Fact]
    public async Task A_call_that_finds_the_queue_full_counts_as_failed_not_waiting()
    {
        var server = new StuckServer();
        await using var uploader = new CallUploader(new HttpClient(server), FakeM4a, capacity: 1);
        var logs = new List<string>();
        uploader.Log += m => { lock (logs) logs.Add(m); };
        uploader.Targets = [new UploadTarget(UploadKind.RdioScanner, true, "http://rdio.local", "k", "1")];

        Assert.Equal(1, uploader.Enqueue(Call()));
        await Until(() => Volatile.Read(ref server.Started) == 1);   // the first is being sent; the queue is empty
        Assert.Equal(1, uploader.Enqueue(Call()));                    // fills the one slot
        Assert.Equal(0, uploader.Enqueue(Call()));                    // no room
        Assert.Equal(1, uploader.Failed);
        Assert.Equal(2, uploader.Pending);
        lock (logs) Assert.Contains(logs, m => m.Contains("too many calls waiting"));

        server.Release.SetResult();
        await Until(() => uploader.Sent == 2);
        Assert.Equal(0, uploader.Pending);
    }

    [Fact]
    public void Targets_pick_their_calls_by_system_and_talkgroup()
    {
        var t = new UploadTarget(UploadKind.RdioScanner, true, "http://x", "k", "1", Systems: "county p25, City", Talkgroups: "1000, 1200..1299");
        Assert.False(t.Wants(Call(1500)));
        Assert.True(t.Wants(Call(1250)));
        Assert.True(t.Wants(Call(1000)));
        Assert.False(t.Wants(Call(1000) with { System = "State" }));
        Assert.False((t with { Enabled = false }).Wants(Call(1000)));
        Assert.True(new UploadTarget(UploadKind.RdioScanner, true, "http://x", "k", "1").Wants(Call(5)));

        // A list that was filled in but can't be read sends nothing, and says why.
        var words = new UploadTarget(UploadKind.RdioScanner, true, "http://x", "k", "1", Talkgroups: "Fire dispatch");
        Assert.False(words.Wants(Call(1000)));
        Assert.Contains("Fire", words.Problem());
        Assert.False((t with { Talkgroups = "1000, TG1200" }).Wants(Call(1000)));
        Assert.NotNull((t with { Talkgroups = "1000, TG1200" }).Problem());
        Assert.Null(t.Problem());

        // Spaces round the dash or dots still read as one range.
        var spaced = t with { Talkgroups = "1000, 1200 - 1299; 1400 .. 1410" };
        Assert.Null(spaced.Problem());
        Assert.True(spaced.Wants(Call(1250)));
        Assert.True(spaced.Wants(Call(1405)));
        Assert.False(spaced.Wants(Call(1350)));

        var conventional = UploadCall.From("s", _wav, DateTimeOffset.Now, null, "Sys", null, null, null, 154_430_000)!;
        Assert.Null(conventional.Talkgroup);
        Assert.False(t.Wants(conventional));                                                               // no channels listed
        Assert.Null(UploadCall.From("s", null, DateTimeOffset.Now, null, "Sys", "1234", null, null, 0));   // not recorded
        Assert.Equal(1234, UploadCall.From("s", _wav, DateTimeOffset.Now, null, "Sys", " 01234", null, "x", 0)!.Talkgroup);

        Assert.NotNull(new UploadTarget(UploadKind.Broadcastify, true, "", "", "42").Problem());
        Assert.NotNull(new UploadTarget(UploadKind.Broadcastify, true, "", "k", "abc").Problem());
        Assert.Null(new UploadTarget(UploadKind.Broadcastify, true, "", "k", "42").Problem());
    }
}
