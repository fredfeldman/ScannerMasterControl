namespace ScannerMaster.Drivers;

/// <summary>
/// One scanner family's own protocol. A driver owns its byte connection and is only called by one
/// thread at a time (the bridge serialises calls). Throw <see cref="IOException"/> or
/// <see cref="TimeoutException"/> when the scanner stops answering; the bridge then drops the connection
/// and the session reconnects.
/// </summary>
public interface IReceiverDriver : IAsyncDisposable
{
    /// <summary>Where it is connected, e.g. "COM5 @ 19200 (Icom CI-V)".</summary>
    string Description { get; }

    /// <summary>Shortest sensible time between polls.</summary>
    TimeSpan MinPollInterval { get; }

    Task OpenAsync(CancellationToken ct);

    /// <summary>Model name and firmware version (or a placeholder when the scanner can't say).</summary>
    Task<(string Model, string Version)> IdentifyAsync(CancellationToken ct);

    Task<ReceiverStatus> PollAsync(CancellationToken ct);

    /// <summary>Volume on the app's 0-29 scale, or null if the scanner can't report it.</summary>
    Task<int?> GetVolumeAsync(CancellationToken ct);

    /// <summary>Returns false if the scanner can't set it.</summary>
    Task<bool> SetVolumeAsync(int appLevel, CancellationToken ct);

    /// <summary>Squelch on the app's 0-19 scale.</summary>
    Task<int?> GetSquelchAsync(CancellationToken ct);

    Task<bool> SetSquelchAsync(int appLevel, CancellationToken ct);

    /// <summary>
    /// A key press with an SDS key code (see Uniden.Protocol.ScannerKeys: "H" hold, "S" scan, digits,
    /// "&lt;" "&gt;" knob…) and mode "P" press or "L" long press. Returns false for a key it doesn't have.
    /// </summary>
    Task<bool> KeyAsync(string key, string mode, CancellationToken ct);

    /// <summary>
    /// Stops scanning and stays on <paramref name="hz"/> (the signal finder's "Listen on scanner"), in
    /// <paramref name="modulation"/> (AM, NFM, FM, WFM) when given and the scanner can set it. Returns false if
    /// the scanner can't be tuned from the PC.
    /// </summary>
    Task<bool> TuneAsync(long hz, string? modulation, CancellationToken ct) => Task.FromResult(false);
}
