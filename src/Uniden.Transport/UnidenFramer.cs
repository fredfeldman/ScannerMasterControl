using System.Text;
using System.Text.RegularExpressions;

namespace Uniden.Transport;

/// <summary>One logical reply from the scanner.</summary>
/// <param name="Command">Leading 3-character token (e.g. "GSI", "ERR"), or null if none.</param>
/// <param name="Text">For plain replies, the whole line. For XML replies, the XML document only.</param>
/// <param name="Header">For XML replies, the header line (e.g. "GSI,&lt;XML&gt;,"). Otherwise equal to Text.</param>
/// <param name="IsXml">True for multi-line XML replies (GSI, GLT, PSI pushes).</param>
/// <param name="Complete">False when an XML block timed out or was interrupted before its closing tag.</param>
public sealed record UnidenFrame(
    DateTimeOffset Time,
    string? Command,
    string Text,
    string Header,
    bool IsXml,
    bool Complete)
{
    public override string ToString() => IsXml
        ? $"{Header} [{Text.Length} chars XML{(Complete ? "" : ", INCOMPLETE")}]"
        : Text;
}

/// <summary>
/// Splits the scanner's byte stream into frames.
/// Plain replies end at CR (LF tolerated). XML replies start with "CMD,&lt;XML&gt;," and run,
/// possibly across many lines and datagrams, until the root element closes.
/// </summary>
public sealed partial class UnidenFramer
{
    [GeneratedRegex(@"^([A-Z0-9]{3}),<XML>,?(.*)$")]
    private static partial Regex XmlHeaderRegex();

    [GeneratedRegex(@"<([A-Za-z_][\w\-.]*)")]
    private static partial Regex ElementStartRegex();

    [GeneratedRegex(@"^[A-Z0-9]{3}(,|$)")]
    private static partial Regex CommandLineRegex();

    private readonly StringBuilder _line = new();
    private readonly StringBuilder _xml = new();
    private string? _xmlHeader;
    private string? _xmlCommand;
    private string? _xmlRoot;
    private DateTimeOffset _xmlStarted;

    public bool InXml => _xmlHeader is not null;

    /// <summary>Feed decoded text; returns any frames completed by it.</summary>
    public IReadOnlyList<UnidenFrame> Push(ReadOnlySpan<char> text)
    {
        var frames = new List<UnidenFrame>();
        foreach (var c in text)
        {
            if (c is '\r' or '\n')
            {
                if (_line.Length > 0)
                {
                    var line = _line.ToString();
                    _line.Clear();
                    HandleLine(line, frames);
                }
            }
            else
            {
                _line.Append(c);
            }
        }
        return frames;
    }

    /// <summary>Emits an unterminated XML block as incomplete if it has been open longer than <paramref name="maxAge"/>.</summary>
    public UnidenFrame? FlushStale(TimeSpan maxAge)
    {
        if (!InXml || DateTimeOffset.UtcNow - _xmlStarted < maxAge) return null;
        if (_line.Length > 0)
        {
            _xml.Append(_line).Append('\n');
            _line.Clear();
        }
        return EndXml(complete: false);
    }

    private void HandleLine(string line, List<UnidenFrame> frames)
    {
        if (InXml)
        {
            // A fresh command reply in the middle of an XML block means the block was cut short.
            if (CommandLineRegex().IsMatch(line) && !line.StartsWith('<'))
            {
                frames.Add(EndXml(complete: false));
                HandleLine(line, frames);
                return;
            }
            AppendXmlLine(line, frames);
            return;
        }

        var m = XmlHeaderRegex().Match(line);
        if (m.Success)
        {
            _xmlHeader = line[..(line.Length - m.Groups[2].Length)];
            _xmlCommand = m.Groups[1].Value;
            _xmlRoot = null;
            _xmlStarted = DateTimeOffset.UtcNow;
            _xml.Clear();
            var rest = m.Groups[2].Value;
            if (rest.Length > 0) AppendXmlLine(rest, frames);
            return;
        }

        frames.Add(new UnidenFrame(DateTimeOffset.UtcNow, CommandOf(line), line, line, IsXml: false, Complete: true));
    }

    private void AppendXmlLine(string line, List<UnidenFrame> frames)
    {
        _xml.Append(line).Append('\n');

        if (_xmlRoot is null)
        {
            foreach (Match em in ElementStartRegex().Matches(line))
            {
                // Skip <?xml ...?> and <!-- --> which the regex can't match anyway; first real element is the root.
                _xmlRoot = em.Groups[1].Value;
                // Self-closing root, e.g. <ScannerInfo/>
                var after = line[(em.Index + em.Length)..];
                var close = after.IndexOf('>');
                if (close > 0 && after[close - 1] == '/' && !after[..close].Contains('<'))
                {
                    frames.Add(EndXml(complete: true));
                    return;
                }
                break;
            }
        }

        if (_xmlRoot is not null && line.Contains($"</{_xmlRoot}>", StringComparison.Ordinal))
            frames.Add(EndXml(complete: true));
    }

    private UnidenFrame EndXml(bool complete)
    {
        var frame = new UnidenFrame(_xmlStarted, _xmlCommand, _xml.ToString(), _xmlHeader ?? "", IsXml: true, complete);
        _xml.Clear();
        _xmlHeader = null;
        _xmlCommand = null;
        _xmlRoot = null;
        return frame;
    }

    internal static string? CommandOf(string line)
    {
        var comma = line.IndexOf(',');
        var token = comma < 0 ? line : line[..comma];
        return token.Length == 3 ? token.ToUpperInvariant() : null;
    }
}
