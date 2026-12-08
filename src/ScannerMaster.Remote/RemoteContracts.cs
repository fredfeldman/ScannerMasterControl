namespace ScannerMaster.Remote;

/// <summary>One scanner as shown in the web UI. Strings are display-ready ("" when unknown).</summary>
public sealed record RemoteScanner(
    string Id,
    string Name,
    string State,
    string Identity,
    bool IsConnected,
    bool IsReceiving,
    string Mode,
    string System,
    string Department,
    string Channel,
    string Talkgroup,
    string Unit,
    string Service,
    string Frequency,
    string Site,
    string Rssi,
    int SignalBars,
    string P25Status,
    string Overlay,
    int Volume,
    int Squelch,
    bool SystemHold,
    bool DepartmentHold,
    bool ChannelHold,
    bool ChannelAvoided,
    bool Recording,
    string AudioStatus);

/// <summary>One logged call. <paramref name="Upload"/> is what happened at the upload services, <paramref name="Transcript"/> what was said.</summary>
public sealed record RemoteCall(
    long Id,
    string Scanner,
    DateTimeOffset Start,
    double? Seconds,
    string Channel,
    string Talkgroup,
    string Unit,
    string Department,
    string Service,
    int? Rssi,
    bool HasAudio,
    string Upload = "",
    string Transcript = "");

/// <summary>An alert raised in the app (a watched talkgroup or unit heard, new or gone signals), passed on to the web remote.</summary>
public sealed record RemoteAlert(DateTimeOffset Time, string Title, string Text);

public sealed record RemoteResult(bool Ok, string Message)
{
    public static RemoteResult Success(string message = "OK") => new(true, message);
    public static RemoteResult Fail(string message) => new(false, message);
}

/// <summary>
/// What the web server needs from the app. The app implements it on top of its view models,
/// marshalling to the UI thread as needed; every member must be safe to call from any thread.
/// </summary>
public interface IRemoteBackend
{
    Task<IReadOnlyList<RemoteScanner>> GetScannersAsync();

    /// <summary>Presses a key (codes from Uniden.Protocol.ScannerKeys, digits 0-9).</summary>
    Task<RemoteResult> PressKeyAsync(string scannerId, string key, bool longPress);

    /// <summary>Sets "volume" or "squelch".</summary>
    Task<RemoteResult> SetLevelAsync(string scannerId, string kind, int value);

    /// <summary>Holds the scanner on <paramref name="hz"/> (quick search hold); <paramref name="modulation"/> may be null.</summary>
    Task<RemoteResult> TuneAsync(string scannerId, long hz, string? modulation);

    /// <summary>
    /// Starts passing the scanner's audio, as 16-bit mono PCM blocks with their sample rate, to <paramref name="onAudio"/>
    /// (any thread) until the returned handle is disposed. Null when the scanner has no audio running.
    /// </summary>
    IDisposable? ListenToAudio(string scannerId, Action<ReadOnlyMemory<byte>, int> onAudio);

    /// <summary>Newest first. <paramref name="scanner"/> null = all scanners.</summary>
    IReadOnlyList<RemoteCall> GetCalls(string? scanner, string? filter, int limit);

    /// <summary>The WAV recorded for a call, or null.</summary>
    string? GetRecordingPath(long callId);

    /// <summary>Raised (any thread) when any scanner's state changes. May fire very often.</summary>
    event Action? ScannersChanged;

    /// <summary>Raised (any thread) after a call is written to the log.</summary>
    event Action<RemoteCall>? CallLogged;

    /// <summary>Raised (any thread) when a logged call's upload results or transcript change.</summary>
    event Action<RemoteCall>? CallUpdated;

    /// <summary>Raised (any thread) when the app shows an alert.</summary>
    event Action<RemoteAlert>? Alert;
}
