using Uniden.Protocol;

namespace Uniden.Session;

/// <summary>One transmission, as seen through status snapshots.</summary>
/// <param name="Tone">The CTCSS tone, DCS code or NAC the scanner decoded, if it reported one. Not stored in calls.db;
/// the sticky call log uses it to tell channels on one frequency apart.</param>
public sealed record CallRecord(
    DateTimeOffset Start,
    DateTimeOffset? End,
    string? System,
    string? Department,
    string? Channel,
    string? TalkgroupId,
    string? UnitId,
    string? ServiceType,
    long? FrequencyHz,
    int? MaxRssi,
    SubAudio? Tone = null)
{
    public TimeSpan? Duration => End - Start;
}

/// <summary>
/// Turns a stream of <see cref="ScannerInfo"/> snapshots into calls. A call starts when audio opens
/// (Mute="Unmute") and ends when it closes, the channel changes, or a different unit ID keys up.
/// Not thread-safe: feed it from one thread (the session raises StatusReceived serially).
/// </summary>
public sealed class CallTracker
{
    private CallRecord? _current;

    public CallRecord? Current => _current;

    public event Action<CallRecord>? CallStarted;

    /// <summary>The current call gained a unit ID or a stronger RSSI reading.</summary>
    public event Action<CallRecord>? CallUpdated;

    public event Action<CallRecord>? CallEnded;

    public void Observe(ScannerInfo info)
    {
        if (!info.IsReceiving)
        {
            Flush(info.Received);
            return;
        }

        if (_current is { } c && IsSameCall(c, info))
        {
            var updated = c with
            {
                UnitId = c.UnitId ?? info.UnitIdValue,
                // Some scanners (Whistler) show a talkgroup's name before its number.
                TalkgroupId = string.IsNullOrEmpty(c.TalkgroupId) ? info.TalkgroupId : c.TalkgroupId,
                MaxRssi = Max(c.MaxRssi, info.Rssi),
                // An analog channel's tone is often decoded a moment after the carrier.
                Tone = c.Tone ?? info.DetectedSubAudio,
            };
            if (updated != c)
            {
                _current = updated;
                CallUpdated?.Invoke(updated);
            }
            return;
        }

        Flush(info.Received);
        _current = new CallRecord(
            info.Received, null,
            info.System?.Name, info.Department?.Name, info.ChannelName,
            info.TalkgroupId, info.UnitIdValue, info.ServiceType, info.FrequencyHz, info.Rssi, info.DetectedSubAudio);
        CallStarted?.Invoke(_current);
    }

    /// <summary>Ends the current call, if any (e.g. on disconnect). Returns the ended call.</summary>
    public CallRecord? Flush(DateTimeOffset at)
    {
        if (_current is null) return null;
        var ended = _current with { End = at };
        _current = null;
        CallEnded?.Invoke(ended);
        return ended;
    }

    private static bool IsSameCall(CallRecord c, ScannerInfo info) =>
        c.Channel == info.ChannelName &&
        c.System == info.System?.Name &&
        !(c.UnitId is not null && info.UnitIdValue is not null && c.UnitId != info.UnitIdValue);

    private static int? Max(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);
}
