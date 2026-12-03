using Uniden.Protocol;

namespace Uniden.Session;

/// <summary>What <see cref="StickyCalls.Start"/> decided about a new transmission.</summary>
/// <param name="Continues">The transmission goes on the open line (it is the same conversation).</param>
/// <param name="Closed">A line that this transmission closed: log it now. Null when none was open.</param>
public readonly record struct StickyStart(bool Continues, CallRecord? Closed);

/// <summary>
/// The sticky call log: folds the transmissions of one conversation into one line. While the scanner's delay
/// (hang) time is still running after a transmission, the next transmission on the same system and the same
/// talkgroup or conventional channel continues that line (end time, duration, max RSSI and unit IDs are
/// updated) instead of starting a new one. A different talkgroup or channel always starts a new line.
/// <para>
/// An analog channel's CTCSS/DCS tone may be decoded a moment after the carrier, so one press of the
/// push-to-talk can first be seen with no tone (and, if the favorites have an untoned entry on that frequency,
/// under that entry's name). On a conventional frequency a transmission with no tone therefore matches a line
/// with a tone, and the other way round; two different tones never match.
/// </para>
/// Feed it from <see cref="CallTracker"/>'s events: <see cref="Start"/>, <see cref="Update"/>, <see cref="End"/>;
/// call <see cref="Expire"/> on every status snapshot and <see cref="Close"/> on disconnect.
/// When disabled every transmission is its own line, as before. Not thread-safe.
/// </summary>
public sealed class StickyCalls
{
    /// <summary>Used when the scanner does not report its delay time (no Uniden status does).</summary>
    public static readonly TimeSpan DefaultHangTime = TimeSpan.FromSeconds(2);

    private CallRecord? _line;     // the open line, without the transmission in progress
    private CallRecord? _current;  // the transmission in progress

    public StickyCalls(bool enabled = false, TimeSpan? hangTime = null)
    {
        Enabled = enabled;
        HangTime = hangTime ?? DefaultHangTime;
    }

    public bool Enabled { get; set; }

    /// <summary>How long after a transmission ends a new one can still continue the line.</summary>
    public TimeSpan HangTime { get; set; }

    /// <summary>The open line as it stands, including any transmission in progress. Null when none is open.</summary>
    public CallRecord? Line => _current is null ? _line : _line is null ? _current : Merge(_line, _current);

    /// <summary>A line is open and waiting for the hang time to run out (no transmission in progress).</summary>
    public bool IsHanging => _line is not null && _current is null;

    /// <summary>A transmission started. Says whether it continues the open line, and returns any line it closed.</summary>
    public StickyStart Start(CallRecord call)
    {
        CallRecord? closed = null;
        if (_current is not null) closed = Close(call.Start); // missed an end: shouldn't happen
        else if (_line is { End: { } end } line)
        {
            if (Enabled && call.Start - end <= HangTime && SameLine(line, call))
            {
                _current = call;
                return new StickyStart(true, null);
            }
            closed = Close(call.Start);
        }
        _current = call;
        return new StickyStart(false, closed);
    }

    /// <summary>The transmission in progress gained a unit ID, tone or RSSI reading. Returns the line.</summary>
    public CallRecord Update(CallRecord call)
    {
        _current = call;
        return Line!;
    }

    /// <summary>
    /// The transmission ended. Returns the line as it stands and whether to log it now (sticky off);
    /// otherwise it stays open until <see cref="Expire"/> or the next <see cref="Start"/> closes it.
    /// </summary>
    public (CallRecord Line, bool Log) End(CallRecord call)
    {
        _line = _line is null ? call : Merge(_line, call);
        _current = null;
        if (Enabled) return (_line, false);
        var line = _line;
        _line = null;
        return (line, true);
    }

    /// <summary>
    /// Closes the open line, and returns it to log, once the hang time has run out after its last transmission,
    /// or as soon as the scanner shows another system or channel (its delay is over).
    /// </summary>
    public CallRecord? Expire(DateTimeOffset now, ScannerInfo? showing = null)
    {
        if (!IsHanging) return null;
        var line = _line!;
        var movedOn = showing is { IsReceiving: false } s && (s.System?.Name is { } sys && sys != line.System
                      || s.ChannelName is { } ch && !SameLine(line, Probe(s, ch)));
        return now - line.End >= HangTime || movedOn ? Close(now) : null;
    }

    /// <summary>Closes the open line (disconnect, sticky switched off). Returns it to log, or null.</summary>
    public CallRecord? Close(DateTimeOffset? at = null)
    {
        if (_current is { } c)
        {
            var ended = c with { End = c.End ?? at ?? c.Start };
            _line = _line is null ? ended : Merge(_line, ended);
        }
        var line = _line;
        _line = _current = null;
        return line;
    }

    /// <summary>
    /// Whether <paramref name="next"/> is on the same system and the same talkgroup or conventional channel as
    /// <paramref name="line"/> (the timing is checked separately).
    /// </summary>
    public static bool SameLine(CallRecord line, CallRecord next)
    {
        if (!string.Equals(line.System, next.System, StringComparison.Ordinal)) return false;

        // Trunked: the talkgroup decides (a talkgroup moves between voice frequencies).
        if (line.TalkgroupId is not null || next.TalkgroupId is not null)
            return line.TalkgroupId is not null && next.TalkgroupId is not null
                ? string.Equals(line.TalkgroupId, next.TalkgroupId, StringComparison.Ordinal)
                : string.Equals(line.Channel, next.Channel, StringComparison.Ordinal); // a name seen before its number

        // Conventional.
        var bothFrequencies = line.FrequencyHz is not null && next.FrequencyHz is not null;
        if (bothFrequencies && Math.Abs(line.FrequencyHz!.Value - next.FrequencyHz!.Value) > 1_000) return false;
        var sameName = string.Equals(line.Channel, next.Channel, StringComparison.Ordinal);
        if (line.Tone is { } t1 && next.Tone is { } t2) return t1 == t2 && (sameName || bothFrequencies);
        if (sameName) return true;
        // Different names on one frequency: the same channel only when one side has no tone yet.
        return bothFrequencies && (line.Tone is null) != (next.Tone is null);
    }

    /// <summary>The line with <paramref name="next"/> folded in.</summary>
    public static CallRecord Merge(CallRecord line, CallRecord next)
    {
        // Prefer the names of the toned entry: the untoned one is only what the scanner matched before decoding the tone.
        var useNext = line.Tone is null && next.Tone is not null;
        return line with
        {
            End = next.End,
            Channel = useNext ? next.Channel ?? line.Channel : line.Channel ?? next.Channel,
            Department = useNext ? next.Department ?? line.Department : line.Department ?? next.Department,
            ServiceType = useNext ? next.ServiceType ?? line.ServiceType : line.ServiceType ?? next.ServiceType,
            TalkgroupId = line.TalkgroupId ?? next.TalkgroupId,
            UnitId = JoinUnits(line.UnitId, next.UnitId),
            FrequencyHz = line.FrequencyHz ?? next.FrequencyHz,
            MaxRssi = line.MaxRssi is null ? next.MaxRssi : next.MaxRssi is null ? line.MaxRssi : Math.Max(line.MaxRssi.Value, next.MaxRssi.Value),
            Tone = line.Tone ?? next.Tone,
        };
    }

    /// <summary>Every unit that talked, in order, once each: "7001, 7002".</summary>
    private static string? JoinUnits(string? units, string? unit)
    {
        if (string.IsNullOrEmpty(unit)) return units;
        if (string.IsNullOrEmpty(units)) return unit;
        return units.Split(", ").Contains(unit) ? units : $"{units}, {unit}";
    }

    private static CallRecord Probe(ScannerInfo s, string channel) =>
        new(s.Received, null, s.System?.Name, null, channel, s.TalkgroupId, null, null, s.FrequencyHz, null, s.DetectedSubAudio);
}
