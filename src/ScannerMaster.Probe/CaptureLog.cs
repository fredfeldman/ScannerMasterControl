using System.Text;
using Uniden.Transport;

namespace ScannerMaster.Probe;

/// <summary>
/// Writes everything a probe run sees into captures/&lt;timestamp&gt;-&lt;verb&gt;/:
///   traffic.log  – timestamped >> sent / &lt;&lt; received frames
///   rx.bin       – every received byte, untouched (for re-framing later)
///   xml/NNNN-CMD.xml – each XML reply as its own file (golden samples for parser tests)
/// </summary>
internal sealed class CaptureLog : IDisposable
{
    private readonly StreamWriter _traffic;
    private readonly FileStream _raw;
    private readonly object _lock = new();
    private int _xmlCount;

    public string Directory { get; }

    public CaptureLog(string root, string verb, string endpoint)
    {
        Directory = Path.Combine(root, $"{DateTime.Now:yyyyMMdd-HHmmss}-{verb}");
        System.IO.Directory.CreateDirectory(Path.Combine(Directory, "xml"));
        _traffic = new StreamWriter(Path.Combine(Directory, "traffic.log"), append: false, new UTF8Encoding(false)) { AutoFlush = true };
        _raw = new FileStream(Path.Combine(Directory, "rx.bin"), FileMode.Create, FileAccess.Write, FileShare.Read);
        _traffic.WriteLine($"# smc-probe {verb} on {endpoint}, started {DateTimeOffset.Now:O}");
    }

    public void Attach(UnidenLink link)
    {
        link.LineSent += (t, line) => Write(t, ">>", line);
        link.BytesReceived += (_, bytes) =>
        {
            lock (_lock) { _raw.Write(bytes.Span); _raw.Flush(); }
        };
        link.FrameReceived += OnFrame;
    }

    public void Attach(Uniden.Session.ScannerSession session)
    {
        session.LineSent += (t, line) => Write(t, ">>", line);
        session.FrameReceived += OnFrame;
        session.StateChanged += s => Note($"state {s}{(session.LastError is { } e ? $" ({e.Message})" : "")}");
    }

    public void Note(string text) => Write(DateTimeOffset.UtcNow, "##", text);

    public string WriteFile(string name, string content)
    {
        var path = Path.Combine(Directory, name);
        File.WriteAllText(path, content, new UTF8Encoding(false));
        return path;
    }

    private void OnFrame(UnidenFrame f)
    {
        if (!f.IsXml)
        {
            Write(f.Time, "<<", f.Text);
            return;
        }
        var n = Interlocked.Increment(ref _xmlCount);
        var file = $"xml/{n:D4}-{f.Command ?? "UNK"}{(f.Complete ? "" : "-INCOMPLETE")}.xml";
        File.WriteAllText(Path.Combine(Directory, file), f.Text, new UTF8Encoding(false));
        Write(f.Time, "<<", $"{f.Header} [{f.Text.Length} chars -> {file}]");
    }

    private void Write(DateTimeOffset time, string dir, string text)
    {
        lock (_lock) _traffic.WriteLine($"{time.ToLocalTime():HH:mm:ss.fff} {dir} {Escape(text)}");
    }

    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c < 0x20 || c == 0x7F) sb.Append($"\\x{(int)c:X2}");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _traffic.WriteLine($"# ended {DateTimeOffset.Now:O}");
            _traffic.Dispose();
            _raw.Dispose();
        }
    }
}
