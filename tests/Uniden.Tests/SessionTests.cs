using Uniden.Protocol;
using Uniden.Session;

namespace Uniden.Tests;

public class SessionTests
{
    private static readonly ScannerSessionOptions Fast = new()
    {
        QueryTimeout = TimeSpan.FromMilliseconds(300),
        QueryRetries = 0,
        PushStallTimeout = TimeSpan.FromMilliseconds(400),
        KeepAliveInterval = TimeSpan.FromMilliseconds(400),
        ReconnectDelays = [TimeSpan.FromMilliseconds(50)],
        HealthCheckPeriod = TimeSpan.FromMilliseconds(25),
    };

    private static async Task<(FakeScanner Device, ScannerSession Session)> ConnectAsync(int pushMs = 0)
    {
        var device = new FakeScanner();
        var session = new ScannerSession(device.CreateTransport, Fast);
        if (pushMs > 0) await session.SetPushIntervalAsync(pushMs);
        session.Start();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        return (device, session);
    }

    private static async Task WaitUntil(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) Assert.Fail($"Timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Connects_identifies_and_streams_status()
    {
        var (device, session) = await ConnectAsync(pushMs: 20);
        await using var _ = session;

        Assert.Equal(ConnectionState.Connected, session.State);
        Assert.Equal(new ScannerIdentity("SDS200", "1.23.01"), session.Identity);
        Assert.True(session.Identity!.IsSds200);

        ScannerInfo? seen = null;
        session.StatusReceived += i => seen = i;
        await WaitUntil(() => seen is not null, "a PSI push");
        Assert.Equal("502", seen!.TalkgroupId);
        Assert.Equal(0, session.ParseErrors);
        Assert.Equal(1, device.CountReceived("PSI,20"));
    }

    [Fact]
    public async Task Plain_and_xml_queries()
    {
        var (_, session) = await ConnectAsync();
        await using var __ = session;

        Assert.Equal(5, Replies.Volume(await session.QueryPlainAsync(UnidenCommands.GetVolume)));
        await session.QueryPlainAsync(UnidenCommands.SetVolume(9));
        Assert.Equal(9, Replies.Volume(await session.QueryPlainAsync(UnidenCommands.GetVolume)));

        var info = await session.GetScannerInfoAsync();
        Assert.Equal("Trunk Scan", info.Mode);
        Assert.Same(info, session.Status);

        var lists = await session.GetListAsync(GltListType.FavoritesLists);
        Assert.True(lists.EndOfTransfer);

        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync("XYZ"));
        await Assert.ThrowsAsync<ScannerCommandException>(() => session.QueryPlainAsync("KEY"));
    }

    [Fact]
    public async Task Psi_replies_are_never_confused_with_psi_pushes()
    {
        // 1 ms pushes: a push lands between nearly every PSI,n command and its PSI,OK.
        var (_, session) = await ConnectAsync(pushMs: 1);
        await using var _ = session;

        for (var i = 0; i < 30; i++)
        {
            await session.SetPushIntervalAsync(i % 2 == 0 ? 0 : 1);
            Assert.Equal(5, Replies.Volume(await session.QueryPlainAsync(UnidenCommands.GetVolume)));
        }
        Assert.Equal(0, session.ParseErrors);
    }

    [Fact]
    public async Task Usb_unplug_and_replug_reconnects_and_restores_pushes()
    {
        var (device, session) = await ConnectAsync(pushMs: 20);
        await using var _ = session;
        var states = new List<ConnectionState>();
        session.StateChanged += s => { lock (states) states.Add(s); };

        device.Unplug();
        await WaitUntil(() => session.State == ConnectionState.Reconnecting, "Reconnecting");
        await Assert.ThrowsAsync<ScannerNotConnectedException>(() => session.QueryAsync("MDL"));

        await Task.Delay(200); // several failed open attempts while unplugged
        device.Plug();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, session.Reconnects);
        Assert.Equal(2, device.CountReceived("PSI,20"));
        var before = session.PushesReceived;
        await WaitUntil(() => session.PushesReceived > before + 3, "pushes after reconnect");
        lock (states) Assert.Equal([ConnectionState.Reconnecting, ConnectionState.Connected], states);
    }

    [Fact]
    public async Task Silent_link_is_detected_and_reconnected()
    {
        var (device, session) = await ConnectAsync(pushMs: 20);
        await using var _ = session;

        device.Frozen = true; // transport stays open but nothing comes back (e.g. UDP path lost)
        await WaitUntil(() => session.State == ConnectionState.Reconnecting, "stall detection");
        Assert.IsType<TimeoutException>(session.LastError);

        device.Frozen = false;
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, session.Reconnects);
    }

    [Fact]
    public async Task Pushes_stopped_by_someone_else_are_restored_without_reconnecting()
    {
        var (device, session) = await ConnectAsync(pushMs: 20);
        await using var _ = session;

        device.Handle(new FakeTransport(device), "PSI,0"); // another program turns pushes off
        await WaitUntil(() => device.CountReceived("PSI,20") >= 2, "PSI re-sent by watchdog");
        Assert.Equal(0, session.Reconnects);
        Assert.Equal(ConnectionState.Connected, session.State);
    }

    [Fact]
    public async Task Stop_turns_pushes_off()
    {
        var (device, session) = await ConnectAsync(pushMs: 20);
        await session.StopAsync();

        Assert.Equal(ConnectionState.Disconnected, session.State);
        Assert.Equal("PSI,0", device.Received.Last());
        await Assert.ThrowsAsync<ScannerNotConnectedException>(() => session.QueryAsync("MDL"));
    }

    [Fact]
    public async Task Scanner_absent_at_start_keeps_retrying()
    {
        var device = new FakeScanner();
        device.Unplug();
        await using var session = new ScannerSession(device.CreateTransport, Fast);
        session.Start();

        await WaitUntil(() => session.LastError is IOException, "first failed open");
        Assert.Equal(ConnectionState.Connecting, session.State);
        device.Plug();
        await session.WaitConnectedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, session.Reconnects);
    }
}
