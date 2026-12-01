using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace ScannerMaster.Remote;

/// <summary>
/// Access-code login with cookie sessions. Codes are compared in constant time. An address is
/// locked out for a minute after <see cref="MaxFailures"/> wrong codes in five minutes.
/// Changing the code ends every session.
/// </summary>
public sealed class RemoteAuth
{
    public const string CookieName = "smc_session";
    public const int MaxFailures = 5;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan LockoutTime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);

    // No 0/O, 1/I/L: easy to read off a screen and type on a phone.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new();
    private readonly ConcurrentDictionary<IPAddress, Failures> _failures = new();
    private readonly Func<DateTimeOffset> _now;
    private byte[] _code;

    public RemoteAuth(string accessCode, Func<DateTimeOffset>? clock = null)
    {
        _now = clock ?? (() => DateTimeOffset.UtcNow);
        _code = Normalize(accessCode);
    }

    public static string NewAccessCode(int length = 8) =>
        new(Enumerable.Range(0, length).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray());

    /// <summary>Sets a new code and signs everyone out.</summary>
    public void SetAccessCode(string code)
    {
        Volatile.Write(ref _code, Normalize(code));
        _sessions.Clear();
    }

    public int ActiveSessions => _sessions.Count(kv => kv.Value > _now());

    public enum LoginOutcome { Ok, Wrong, LockedOut }

    /// <summary>On success returns a new session token for the cookie.</summary>
    public LoginOutcome TryLogin(IPAddress? remote, string? code, out string? token, out TimeSpan retryAfter)
    {
        token = null;
        retryAfter = TimeSpan.Zero;
        var key = remote ?? IPAddress.None;
        var now = _now();

        if (_failures.TryGetValue(key, out var f) && f.LockedUntil > now)
        {
            retryAfter = f.LockedUntil - now;
            return LoginOutcome.LockedOut;
        }

        var given = Normalize(code ?? "");
        var expected = Volatile.Read(ref _code);
        if (expected.Length > 0 && CryptographicOperations.FixedTimeEquals(given, expected))
        {
            _failures.TryRemove(key, out _);
            token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            _sessions[token] = now + SessionLifetime;
            return LoginOutcome.Ok;
        }

        var updated = _failures.AddOrUpdate(key,
            _ => new Failures(1, now, DateTimeOffset.MinValue),
            (_, old) => now - old.FirstAt > FailureWindow ? new Failures(1, now, DateTimeOffset.MinValue) : old with { Count = old.Count + 1 });
        if (updated.Count >= MaxFailures)
        {
            _failures[key] = new Failures(0, now, now + LockoutTime);
            retryAfter = LockoutTime;
            return LoginOutcome.LockedOut;
        }
        return LoginOutcome.Wrong;
    }

    public bool IsValid(string? token)
    {
        if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(token, out var expires)) return false;
        if (expires > _now()) return true;
        _sessions.TryRemove(token, out _);
        return false;
    }

    public void Logout(string? token)
    {
        if (token is not null) _sessions.TryRemove(token, out _);
    }

    /// <summary>Case-insensitive, ignores spaces and dashes people add when typing.</summary>
    private static byte[] Normalize(string code) =>
        Encoding.UTF8.GetBytes(new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant());

    private sealed record Failures(int Count, DateTimeOffset FirstAt, DateTimeOffset LockedUntil);
}
