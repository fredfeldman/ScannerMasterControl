using System.Text;
using Uniden.Protocol;
using Uniden.Transport;

namespace Uniden.Tests;

public class FramerTests
{
    private static List<UnidenFrame> FrameInChunks(byte[] bytes, int seed, int maxChunk)
    {
        var rng = new Random(seed);
        var decoder = Encoding.UTF8.GetDecoder();
        var framer = new UnidenFramer();
        var frames = new List<UnidenFrame>();
        var chars = new char[maxChunk * 2];
        for (var pos = 0; pos < bytes.Length;)
        {
            var n = Math.Min(rng.Next(1, maxChunk + 1), bytes.Length - pos);
            var count = decoder.GetChars(bytes, pos, n, chars, 0);
            frames.AddRange(framer.Push(chars.AsSpan(0, count)));
            pos += n;
        }
        return frames;
    }

    [Theory]
    [InlineData(1, 7)]      // tiny chunks: every split point gets exercised
    [InlineData(2, 64)]     // typical USB packet sizes
    [InlineData(3, 4096)]
    [InlineData(4, 100000)] // whole stream at once
    public void Real_psi_stream_frames_identically_regardless_of_chunking(int seed, int maxChunk)
    {
        var frames = FrameInChunks(TestData.PsiStream, seed, maxChunk);

        var plain = frames.Where(f => !f.IsXml).Select(f => f.Text).ToList();
        var pushes = frames.Where(UnidenLink.IsPush).ToList();

        Assert.Equal(["PSI,OK", "PSI,OK"], plain);
        Assert.Equal(220, pushes.Count);
        Assert.All(pushes, p => Assert.True(p.Complete));
        Assert.All(pushes, p => Assert.True(ScannerInfo.TryParse(p.Text, out _), p.Text));
    }

    [Fact]
    public void Xml_interrupted_by_a_command_reply_is_flagged_incomplete_and_the_reply_still_arrives()
    {
        var framer = new UnidenFramer();
        var frames = framer.Push("GSI,<XML>,\r<?xml version=\"1.0\"?>\r<ScannerInfo Mode=\"x\">\rVOL,5\r");

        Assert.Equal(2, frames.Count);
        Assert.True(frames[0].IsXml);
        Assert.False(frames[0].Complete);
        Assert.Equal("VOL,5", frames[1].Text);
    }

    [Fact]
    public void Stale_xml_is_flushed_as_incomplete()
    {
        var framer = new UnidenFramer();
        Assert.Empty(framer.Push("GLT,<XML>,\r<GLT>\r<FL Index=\"0\""));
        var stale = framer.FlushStale(TimeSpan.Zero);

        Assert.NotNull(stale);
        Assert.False(stale.Complete);
        Assert.Contains("<FL Index=\"0\"", stale.Text);
        Assert.False(framer.InXml);
    }

    [Fact]
    public void Single_line_xml_and_self_closing_root_complete_immediately()
    {
        var framer = new UnidenFramer();
        var frames = framer.Push("GLT,<XML>,<GLT><Footer No=\"1\" EOT=\"1\"/></GLT>\rGSI,<XML>,\r<ScannerInfo/>\r");

        Assert.Equal(2, frames.Count);
        Assert.All(frames, f => Assert.True(f.Complete));
        Assert.Equal("GLT", frames[0].Command);
        Assert.Equal("GSI", frames[1].Command);
    }

    [Fact]
    public void Lf_and_crlf_line_endings_are_tolerated()
    {
        var framer = new UnidenFramer();
        var frames = framer.Push("MDL,SDS200\r\nVER,Version 1.23.01\nERR\r");
        Assert.Equal(["MDL,SDS200", "VER,Version 1.23.01", "ERR"], frames.Select(f => f.Text));
        Assert.Equal(["MDL", "VER", "ERR"], frames.Select(f => f.Command));
    }
}
