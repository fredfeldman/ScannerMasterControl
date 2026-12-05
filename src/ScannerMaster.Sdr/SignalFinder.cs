namespace ScannerMaster.Sdr;

/// <summary>Whether a found signal is already in the user's lists.</summary>
public enum CandidateStatus { New, Known, Ignored }

/// <summary>A found signal as shown to the user (a snapshot; the finder keeps updating its own copy).</summary>
public sealed record CandidateInfo(
    long ChannelHz,
    long MeasuredHz,
    double BandwidthHz,
    float PeakDb,
    float SnrDb,
    DateTime FirstSeen,
    DateTime LastSeen,
    int Hits,
    int OnVisits,
    int Visits,
    TimeSpan OnTime,
    bool IsOn,
    string Band,
    string Service,
    string Modulation,
    string SuggestedName,
    string Hint,
    CandidateStatus Status)
{
    public double Duty => Visits == 0 ? 0 : OnVisits / (double)Visits;
    public double OffsetHz => MeasuredHz - ChannelHz;

    /// <summary>When it was on the air, oldest first.</summary>
    public IReadOnlyList<OnPeriod> Periods { get; init; } = [];

    /// <summary>About how often the sweep came back to it (its time between visits), so a single sighting can be drawn as one pass.</summary>
    public TimeSpan Revisit { get; init; }

    /// <summary>How much its level varied while on (standard deviation of the peaks seen, dB); -1 when not known.</summary>
    public float LevelSpreadDb { get; init; } = -1;
}

/// <summary>Detection settings.</summary>
/// <param name="ThresholdDb">How far above the noise floor a bin must be to count as a signal.</param>
/// <param name="MinOnVisits">Times a signal must be seen before it's listed (drops one-off spikes).</param>
public sealed record FinderSettings(float ThresholdDb = 10, int MinOnVisits = 2);

/// <summary>
/// Turns sweep rows into a list of signals in use. For each row: bins more than the threshold above the
/// local noise floor are grouped into signals (centre from the power-weighted middle of the -6 dB
/// width, bandwidth from that width), snapped to the band plan's channel raster, and matched to an
/// existing candidate or added. Every candidate inside a row's range counts a visit, on or off, so duty
/// cycle and activity are measured. Thread-safe: rows can arrive on one thread while the UI reads.
/// </summary>
public sealed class SignalFinder
{
    private readonly object _lock = new();
    private readonly List<Candidate> _candidates = [];   // sorted by ChannelHz
    private readonly BandPlan _plan;

    public SignalFinder(SweepSettings sweep, FinderSettings? settings = null, BandPlan? plan = null)
    {
        Sweep = sweep;
        Settings = settings ?? new FinderSettings();
        _plan = plan ?? BandPlan.UnitedStates;
        Grid = new SpectrumGrid(sweep.StartHz, sweep.StopHz, sweep.BinHz);
    }

    public SweepSettings Sweep { get; }
    public FinderSettings Settings { get; set; }
    public SpectrumGrid Grid { get; }

    /// <summary>Lock this while reading <see cref="Grid"/> from another thread.</summary>
    public object SyncRoot => _lock;

    public long RowsProcessed { get; private set; }

    /// <summary>Time of the first and the latest row: the time the sweep was watching.</summary>
    public DateTime? FirstRowTime { get; private set; }
    public DateTime? LastRowTime { get; private set; }

    private readonly OverloadMonitor _overload = new();

    /// <summary>Set while recent rows look like an overloaded receiver; null otherwise.</summary>
    public OverloadWarning? Overload
    {
        get { lock (_lock) return _overload.Warning; }
    }

    /// <summary>Total spectrum covered by the rows processed so far, for the sweep rate.</summary>
    public double HzProcessed { get; private set; }

    /// <summary>A frequency the user already has (frequency lists, scanner favorites).</summary>
    public Func<long, bool>? IsKnown { get; set; }

    /// <summary>A frequency the user chose to ignore (birdies, broadcast, their own noise).</summary>
    public Func<long, bool>? IsIgnored { get; set; }

    public void Process(SpectrumRow row)
    {
        lock (_lock)
        {
            Grid.Update(row);
            var detections = Detect(row);
            _overload.Observe(row, detections, Grid.FloorAt);
            var seen = new HashSet<Candidate>();
            foreach (var d in detections)
            {
                var c = Match(d) ?? Add(d);
                c.Observe(d, row.Time, Grid.FloorAt(d.CenterHz));
                seen.Add(c);
            }
            // Every candidate inside this row's range was visited: on if seen, off if not.
            var from = LowerBound(row.StartHz);
            for (var i = from; i < _candidates.Count && _candidates[i].ChannelHz < row.EndHz; i++)
            {
                _candidates[i].Visit(seen.Contains(_candidates[i]), row.Time);
                seen.Remove(_candidates[i]);
            }
            // A wide signal can be seen from a row whose range just misses its channel centre.
            foreach (var c in seen) c.Visit(true, row.Time);
            RowsProcessed++;
            HzProcessed += row.EndHz - row.StartHz;
            FirstRowTime ??= row.Time;
            if (LastRowTime is not { } last || row.Time > last) LastRowTime = row.Time;
        }
    }

    /// <summary>A signal found in one row.</summary>
    public readonly record struct Detection(double CenterHz, double BandwidthHz, float PeakDb);

    private List<Detection> Detect(SpectrumRow row)
    {
        var result = new List<Detection>();
        var db = row.Db;
        var on = new bool[db.Length];
        for (var i = 0; i < db.Length; i++)
        {
            var floor = Grid.FloorAt(row.CenterOf(i));
            on[i] = !float.IsNaN(floor) && db[i] > floor + Settings.ThresholdDb;
        }
        var start = -1;
        for (var i = 0; i <= db.Length; i++)
        {
            // Bins that are on, allowing a one-bin gap, form one signal.
            var isOn = i < db.Length && (on[i] || (start >= 0 && i + 1 < db.Length && on[i + 1]));
            if (isOn && start < 0) start = i;
            else if (!isOn && start >= 0)
            {
                result.Add(Measure(row, start, i - 1));
                start = -1;
            }
        }
        return result;
    }

    private static Detection Measure(SpectrumRow row, int a, int b)
    {
        var db = row.Db;
        var peak = a;
        for (var i = a; i <= b; i++) if (db[i] > db[peak]) peak = i;
        // -6 dB width around the peak.
        var lo = peak;
        while (lo > a && db[lo - 1] >= db[peak] - 6) lo--;
        var hi = peak;
        while (hi < b && db[hi + 1] >= db[peak] - 6) hi++;
        double sum = 0, weighted = 0;
        for (var i = lo; i <= hi; i++)
        {
            var p = Math.Pow(10, db[i] / 10.0);
            sum += p;
            weighted += p * row.CenterOf(i);
        }
        return new Detection(weighted / sum, (hi - lo + 1) * row.BinHz, db[peak]);
    }

    private int LowerBound(double hz)
    {
        int lo = 0, hi = _candidates.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (_candidates[mid].ChannelHz < hz) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>An existing candidate close enough to be the same signal.</summary>
    private Candidate? Match(Detection d)
    {
        var raster = _plan.SegmentFor((long)d.CenterHz)?.RasterHz ?? 5_000;
        var tolerance = Math.Max(Math.Max(Grid.BinHz, raster) * 0.75, Math.Min(d.BandwidthHz / 2, 100_000));
        var i = LowerBound(d.CenterHz - tolerance);
        Candidate? best = null;
        for (; i < _candidates.Count && _candidates[i].ChannelHz <= d.CenterHz + tolerance; i++)
            if (best is null || Math.Abs(_candidates[i].ChannelHz - d.CenterHz) < Math.Abs(best.ChannelHz - d.CenterHz)) best = _candidates[i];
        return best;
    }

    private Candidate Add(Detection d)
    {
        var hz = (long)Math.Round(d.CenterHz);
        var channel = d.BandwidthHz >= 150_000 ? (long)Math.Round(hz / 100_000.0) * 100_000 : _plan.Snap(hz);
        var seg = _plan.SegmentFor(channel);
        var c = new Candidate(channel, seg?.Name ?? "", seg?.Service ?? "", seg?.Modulation ?? "AUTO", _plan.SuggestName(channel));
        _candidates.Insert(LowerBound(channel), c);
        return c;
    }

    /// <summary>The listed candidates (seen at least <see cref="FinderSettings.MinOnVisits"/> times), by frequency.</summary>
    public IReadOnlyList<CandidateInfo> Snapshot()
    {
        lock (_lock)
        {
            return _candidates.Where(c => c.OnVisits >= Settings.MinOnVisits)
                .Select(c => c.Info(IsIgnored?.Invoke(c.ChannelHz) == true ? CandidateStatus.Ignored
                    : IsKnown?.Invoke(c.ChannelHz) == true ? CandidateStatus.Known : CandidateStatus.New, Sweep.BinHz))
                .ToList();
        }
    }

    /// <summary>The lowest and highest threshold offered.</summary>
    public const float MinThresholdDb = 3, MaxThresholdDb = 40;

    /// <summary>
    /// A threshold that suits the noise seen so far: how far the latest sweep's bins wander from the noise floor
    /// (a robust spread, so signals don't count), times four, but at least 6 dB. Null until enough has been swept.
    /// Smoothed sources (rtl_power, long averages) get a low threshold; raw, jumpy ones a higher one.
    /// </summary>
    public float? SuggestThreshold()
    {
        lock (_lock)
        {
            var g = Grid;
            var d = new List<float>(g.Length);
            for (var i = 0; i < g.Length; i++)
            {
                var v = g.Latest[i];
                if (float.IsNaN(v)) continue;
                var floor = g.FloorAt(g.StartHz + (i + 0.5) * g.BinHz);
                if (!float.IsNaN(floor)) d.Add(v - floor);
            }
            if (d.Count < 50) return null;
            d.Sort();
            var median = d[d.Count / 2];
            var dev = d.Select(x => MathF.Abs(x - median)).Order().ElementAt(d.Count / 2);
            var sigma = 1.4826f * dev;
            return Math.Clamp(MathF.Round(Math.Max(6, 4 * sigma)), MinThresholdDb, MaxThresholdDb);
        }
    }

    /// <summary>Forgets every candidate (the spectrum display carries on).</summary>
    public void ClearCandidates()
    {
        lock (_lock) _candidates.Clear();
    }

    private sealed class Candidate(long channelHz, string band, string service, string modulation, string name)
    {
        public long ChannelHz { get; } = channelHz;
        private double _measured;
        private double _bandwidth;
        private float _peak = float.MinValue, _floor = float.NaN;
        private int _levels;
        private double _levelMean, _levelM2;   // Welford's running mean and spread of the peaks seen
        private DateTime _first, _last, _onSince;
        private bool _isOn;
        private TimeSpan _onTime;
        public int OnVisits { get; private set; }
        private int _visits, _hits;
        private DateTime _firstVisit, _lastVisit;
        private readonly ActivityRecorder _activity = new();

        public void Observe(Detection d, DateTime time, float floor)
        {
            if (_first == default) _first = time;
            var n = Math.Min(OnVisits, 20);
            _measured = n == 0 ? d.CenterHz : (_measured * n + d.CenterHz) / (n + 1);
            _bandwidth = n == 0 ? d.BandwidthHz : (_bandwidth * n + d.BandwidthHz) / (n + 1);
            _peak = Math.Max(_peak, d.PeakDb);
            _levels++;
            var delta = d.PeakDb - _levelMean;
            _levelMean += delta / _levels;
            _levelM2 += delta * (d.PeakDb - _levelMean);
            if (!float.IsNaN(floor)) _floor = floor;
            _last = time;
        }

        public void Visit(bool on, DateTime time)
        {
            _visits++;
            if (_firstVisit == default) _firstVisit = time;
            _lastVisit = time;
            _activity.Visit(on, time);
            if (on)
            {
                OnVisits++;
                if (!_isOn)
                {
                    _hits++;
                    _onSince = time;
                }
                else _onTime += time - _onSince;
                _onSince = time;
            }
            _isOn = on;
        }

        public CandidateInfo Info(CandidateStatus status, double binHz)
        {
            var duty = _visits == 0 ? 0 : OnVisits / (double)_visits;
            var mod = _bandwidth >= 150_000 ? "WFM" : modulation;
            var info = new CandidateInfo(ChannelHz, (long)Math.Round(_measured), _bandwidth, _peak, float.IsNaN(_floor) ? 0 : _peak - _floor,
                _first, _last, _hits, OnVisits, _visits, _onTime, _isOn, band, service, mod, name, "", status)
            {
                Periods = _activity.ToArray(),
                Revisit = _visits > 1 ? (_lastVisit - _firstVisit) / (_visits - 1) : TimeSpan.Zero,
                LevelSpreadDb = _levels >= 2 ? (float)Math.Sqrt(_levelM2 / (_levels - 1)) : -1,
            };
            var hint = _bandwidth >= 150_000 ? "Wideband: broadcast FM or TV?"
                : ContinuousSignals.Hint(ContinuousSignals.Classify(info, binHz))
                ?? (_hits >= 3 && duty < 0.5 ? "Comes and goes: voice traffic?" : "");
            return info with { Hint = hint };
        }
    }
}
