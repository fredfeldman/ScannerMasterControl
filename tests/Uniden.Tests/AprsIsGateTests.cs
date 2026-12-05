using System.Net;
using System.Net.Sockets;
using System.Text;
using ScannerMaster.Aprs;
using Xunit;

namespace Uniden.Tests;

public class AprsIsGateTests
{
    private static Ax25Frame Frame(string src, string dest, string path, string info) =>
        Ax25Frame.TryParse(Ax25Frame.BuildUi(src, dest, path, info))!;

    [Fact]
    public void Passcodes_match_the_published_ones()
    {
        Assert.Equal(13023, AprsIsGate.Passcode("N0CALL"));
        Assert.Equal(13023, AprsIsGate.Passcode("n0call-10"));
        Assert.True(AprsIsGate.IsCallsign("N0CALL-10"));
        Assert.False(AprsIsGate.IsCallsign("NOCALL"));
        Assert.False(AprsIsGate.IsCallsign("N0CALL-16"));
    }

    [Fact]
    public void Only_ordinary_packets_are_gated_with_qAR_added()
    {
        Assert.Equal("W1AW-9>APRS,WIDE1*,WIDE2-1,qAR,N0CALL-10:!4140.00N/07245.00W>hello",
            AprsIsGate.FormatForIs(Frame("W1AW-9", "APRS", "WIDE1*,WIDE2-1", "!4140.00N/07245.00W>hello\r"), "N0CALL-10"));
        Assert.Equal("W1AW>APRS,qAR,N0CALL:>status", AprsIsGate.FormatForIs(Frame("W1AW", "APRS", "", ">status"), "N0CALL"));
        Assert.Null(AprsIsGate.FormatForIs(Frame("W1AW", "APRS", "TCPIP*", "!4140.00N/07245.00W>"), "N0CALL"));
        Assert.Null(AprsIsGate.FormatForIs(Frame("W1AW", "APRS", "WIDE1-1,NOGATE", "!4140.00N/07245.00W>"), "N0CALL"));
        Assert.Null(AprsIsGate.FormatForIs(Frame("W1AW", "APRS", "RFONLY", ">x"), "N0CALL"));
        Assert.Null(AprsIsGate.FormatForIs(Frame("W1AW", "APRS", "", "}K1ABC>APRS,TCPIP,W1AW*:>third party"), "N0CALL"));
        Assert.Null(AprsIsGate.FormatForIs(Frame("W1AW", "APRS", "", "?APRS?"), "N0CALL"));
    }

    [Fact]
    public async Task Logs_in_then_gates_heard_packets_once_and_beacons()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var now = DateTimeOffset.UtcNow;
        await using var gate = new AprsIsGate("n0call-10", "127.0.0.1", port, "1.28", 41.5, -72.75, () => now);
        using var client = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.Latin1);
        var writer = new StreamWriter(stream, Encoding.Latin1) { AutoFlush = true };
        await writer.WriteAsync("# aprsc 2.1.14\r\n");

        var login = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("user N0CALL-10 pass 13023 vers ScannerMasterControl 1.28 filter m/1", login);
        Assert.False(await gate.GateAsync(Frame("W1AW", "APRS", "", ">early")));   // not logged in yet
        await writer.WriteAsync("# logresp N0CALL-10 verified, server T2TEST\r\n");

        var beacon = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("N0CALL-10>APZSMC,TCPIP*:!4130.00NR07245.00W&Receive-only iGate (Scanner Master Control)", beacon);
        Assert.Equal(IGateState.Connected, gate.State);

        var heard = Frame("W1AW", "APRS", "WIDE2-1", ">hello");
        Assert.True(await gate.GateAsync(heard));
        Assert.False(await gate.GateAsync(heard));          // a digipeated copy, seconds later
        now += TimeSpan.FromSeconds(31);
        Assert.True(await gate.GateAsync(heard));
        Assert.Equal("W1AW>APRS,WIDE2-1,qAR,N0CALL-10:>hello", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("W1AW>APRS,WIDE2-1,qAR,N0CALL-10:>hello", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, gate.Gated);
        listener.Stop();
    }

    [Fact]
    public void A_made_up_callsign_is_refused() =>
        Assert.Throws<ArgumentException>(() => new AprsIsGate("hello"));
}
