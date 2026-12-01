using Uniden.Transport;

namespace ScannerMaster.Probe;

/// <summary>Tiny hand-rolled parser: first token is the verb, then --key value / --flag, then positionals.</summary>
internal sealed class Options
{
    private readonly Dictionary<string, string?> _named = new(StringComparer.OrdinalIgnoreCase);

    public string Verb { get; }
    public List<string> Positional { get; } = [];

    public Options(string[] args)
    {
        Verb = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                var key = a[2..];
                var eq = key.IndexOf('=');
                if (eq >= 0)
                {
                    _named[key[..eq]] = key[(eq + 1)..];
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && !IsFlag(key))
                {
                    _named[key] = args[++i];
                }
                else
                {
                    _named[key] = null;
                }
            }
            else
            {
                Positional.Add(a);
            }
        }
    }

    private static bool IsFlag(string key) => key is "yes" or "verbose" or "no-psi-off";

    public bool Has(string key) => _named.ContainsKey(key);

    public string? Get(string key) => _named.TryGetValue(key, out var v) ? v : null;

    public int GetInt(string key, int fallback) =>
        _named.TryGetValue(key, out var v) && int.TryParse(v, out var n) ? n : fallback;

    public TimeSpan Timeout => TimeSpan.FromMilliseconds(GetInt("timeout", 1500));

    public string OutputRoot => Get("out") ?? Path.Combine(Environment.CurrentDirectory, "captures");

    public ITransport CreateTransport()
    {
        var port = Get("port");
        var host = Get("host");
        if (port is not null && host is not null)
            throw new UsageException("Use either --port (USB serial) or --host (SDS200 network), not both.");
        if (port is not null)
            return new SerialTransport(port, GetInt("baud", SerialTransport.DefaultBaudRate));
        if (host is not null)
            return new UdpTransport(host, GetInt("udp-port", UdpTransport.DefaultPort));
        throw new UsageException("Specify a scanner: --port COM5 (USB serial) or --host 192.168.1.50 (SDS200 network).");
    }
}

internal sealed class UsageException(string message) : Exception(message);
