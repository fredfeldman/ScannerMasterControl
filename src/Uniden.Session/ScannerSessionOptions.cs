namespace Uniden.Session;

public sealed class ScannerSessionOptions
{
    /// <summary>Per-attempt reply timeout.</summary>
    public TimeSpan QueryTimeout { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>Extra attempts after a timeout (mainly for UDP packet loss). ERR/NG are never retried.</summary>
    public int QueryRetries { get; init; } = 1;

    /// <summary>
    /// With PSI pushes on, the link counts as stalled after this long without any frame.
    /// The session then sends a probe (MDL), and reconnects if that also gets no answer.
    /// </summary>
    public TimeSpan PushStallTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>With pushes off, how long the link may be idle before the session sends a keep-alive MDL.</summary>
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Delay before each reconnect attempt; the last value repeats.</summary>
    public IReadOnlyList<TimeSpan> ReconnectDelays { get; init; } =
    [
        TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10),
    ];

    /// <summary>How often the supervisor checks link health.</summary>
    public TimeSpan HealthCheckPeriod { get; init; } = TimeSpan.FromMilliseconds(250);
}
