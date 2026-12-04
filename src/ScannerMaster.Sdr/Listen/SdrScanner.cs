using ScannerMaster.Sdr.Classify;

namespace ScannerMaster.Sdr.Listen;

/// <summary>A channel to scan: its frequency, how to demodulate it, and a name to show.</summary>
public sealed record ScanChannel(long Hz, ListenMode Mode, string Label)
{
    /// <summary>Half the width checked for activity: a 12.5 kHz channel, 8 kHz for AM, 180 kHz for broadcast FM.</summary>
    public double HalfWidthHz => Mode switch { ListenMode.WideFm => 90_000, ListenMode.Am => 4_000, _ => 6_000 };
}

/// <summary>One stretch of the band the radio is tuned to, and the channels it hears there.</summary>
public sealed record ScanWindow(long CenterHz, IReadOnlyList<ScanChannel> Channels);

/// <summary>Something the scanner stopped on: when, and how strong it got.</summary>
public sealed record ScanHit(ScanChannel Channel, DateTime Start, DateTime End, double PeakSnrDb)
{
    public TimeSpan Length => End - Start;
}

public enum ScanPhase { Starting, Scanning, Receiving }

/// <summary>
/// Scans a list of channels with one SDR, as a scanner does: it tunes to each stretch of the band in turn
/// (<see cref="Plan"/> fits as many channels as the SDR's bandwidth allows into each, away from its DC spike),
/// measures every channel there at once from a spectrum, and stops on the strongest one over the squelch
/// (a priority channel first). While it is stopped, the channel is demodulated and its audio handed to
/// <see cref="Audio"/>; once it has been quiet for <see cref="HangSeconds"/> (or on <see cref="Skip"/>) scanning
/// carries on from the next stretch. <see cref="Hold"/> stays on the channel. A priority channel is looked at after
/// every other stretch, and is watched while another channel in its stretch plays. Time is counted in samples, so a
/// recording runs the same however fast it is fed.
/// </summary>
public sealed class SdrScanner
{
    /// <summary>How long each stretch is listened to while scanning.</summary>
    public const double DwellSeconds = 0.1;

    /// <summary>A stop that never opens the squelch is given up after this long.</summary>
    public const double FalseStopSeconds = 0.4;

    /// <summary>Channels this close to the radio's centre frequency are put in another stretch (the DC spike).</summary>
    public const double DcGuardHz = 25_000;

    private readonly IReadOnlyList<ScanWindow> _windows;
    private readonly double _rate;
    private readonly Func<DateTime> _clock;
    private readonly HashSet<long> _lockedOut = [];
    private readonly object _lock = new();
    private volatile bool _skip;
    private long _priorityHz;

    public SdrScanner(IEnumerable<ScanChannel> channels, double sampleRate, Func<DateTime>? clock = null)
    {
        _rate = sampleRate;
        _clock = clock ?? (() => DateTime.Now);
        _windows = Plan(channels, sampleRate);
    }

    public IReadOnlyList<ScanWindow> Windows => _windows;

    /// <summary>The squelch, as for <see cref="Demodulator.SquelchDb"/>: signal over noise in dB.</summary>
    public double SquelchDb { get; set; } = 8;

    public double HangSeconds { get; set; } = 2;

    /// <summary>Stay on the channel being heard (or, while scanning, on the stretch being looked at).</summary>
    public bool Hold { get; set; }

    /// <summary>The priority channel, or null.</summary>
    public long? PriorityHz
    {
        get => Interlocked.Read(ref _priorityHz) is var p && p != 0 ? p : null;
        set => Interlocked.Exchange(ref _priorityHz, value ?? 0);
    }

    public ScanPhase Phase { get; private set; } = ScanPhase.Starting;

    /// <summary>The channel being heard, while <see cref="Phase"/> is <see cref="ScanPhase.Receiving"/>.</summary>
    public ScanChannel? Current { get; private set; }

    /// <summary>The latest signal over noise of the channel being heard.</summary>
    public double CurrentSnrDb { get; private set; }

    public bool IsOpen { get; private set; }

    /// <summary>How many times every stretch has been looked at.</summary>
    public int Passes { get; private set; }

    /// <summary>Audio of the channel being heard (silence while its squelch is closed), with whether it is open.</summary>
    public event Action<ScanChannel, float[], bool>? Audio;

    /// <summary>Raised when the scanner leaves a channel it heard something on.</summary>
    public event Action<ScanHit>? Heard;

    /// <summary>Leave the channel being heard now and carry on scanning.</summary>
    public void Skip() => _skip = true;

    public void LockOut(long hz)
    {
        lock (_lock) _lockedOut.Add(hz);
    }

    public void Unlock(long hz)
    {
        lock (_lock) _lockedOut.Remove(hz);
    }

    public bool IsLockedOut(long hz)
    {
        lock (_lock) return _lockedOut.Contains(hz);
    }

    /// <summary>
    /// Groups the channels into stretches the SDR can hear at once: ±40% of the sample rate around a centre, with no
    /// channel within <see cref="DcGuardHz"/> of the centre. Each stretch starts at the lowest channel not yet placed.
    /// </summary>
    public static IReadOnlyList<ScanWindow> Plan(IEnumerable<ScanChannel> channels, double sampleRate)
    {
        var half = 0.4 * sampleRate;
        var left = channels.GroupBy(c => c.Hz).Select(g => g.First()).OrderBy(c => c.Hz).ToList();
        var windows = new List<ScanWindow>();
        while (left.Count > 0)
        {
            var first = left[0];
            var center = (long)(first.Hz - first.HalfWidthHz + half);
            bool Fits(ScanChannel c, long middle) =>
                c.Hz - c.HalfWidthHz >= middle - half && c.Hz + c.HalfWidthHz <= middle + half && Math.Abs(c.Hz - middle) >= DcGuardHz + c.HalfWidthHz;
            if (!Fits(first, center))
                center = IqSources.CenterFor(first.Hz);   // too wide to share: on its own, as for listening
            var inside = left.Where(c => Fits(c, center)).ToList();
            if (inside.Count == 0) inside.Add(first);
            windows.Add(new ScanWindow(center, inside));
            left.RemoveAll(inside.Contains);
        }
        return windows;
    }

    /// <summary>Scans until <paramref name="ct"/> is cancelled or the source ends.</summary>
    public async Task RunAsync(IIqSource source, SweepSettings gains, CancellationToken ct)
    {
        if (_windows.Count == 0) return;
        var w = 0;
        var tuning = new IqTuning(_windows[0].CenterHz);
        var meter = new ChannelMeter(_rate);
        var visitsSincePriority = 0;
        Demodulator? demod = null;
        ScanChannel? heard = null;
        DateTime start = default;
        double peak = 0, closed = 0, received = 0;
        var everOpen = false;
        Phase = ScanPhase.Scanning;

        void NextWindow()
        {
            var priority = PriorityHz;
            var priorityWindow = priority is { } p ? IndexOfWindow(p) : -1;
            if (priorityWindow >= 0 && priorityWindow != w && visitsSincePriority >= 1)
            {
                // Look at the priority channel between every other stretch.
                visitsSincePriority = 0;
                w = priorityWindow;
            }
            else
            {
                visitsSincePriority++;
                w = (w + 1) % _windows.Count;
                if (w == 0) Passes++;
            }
            tuning.CenterHz = _windows[w].CenterHz;
            meter.Reset();
        }

        void Leave()
        {
            if (heard is not null && everOpen) Heard?.Invoke(new ScanHit(heard, start, _clock(), peak));
            heard = null;
            demod = null;
            Current = null;
            IsOpen = false;
            CurrentSnrDb = 0;
            Phase = ScanPhase.Scanning;
            _skip = false;
            meter.Reset();
        }

        void Stop(ScanChannel channel, long centerHz)
        {
            heard = channel;
            demod = new Demodulator(channel.Mode, _rate, channel.Hz - centerHz);
            start = _clock();
            peak = closed = received = 0;
            everOpen = false;
            Current = channel;
            Phase = ScanPhase.Receiving;
            meter.Reset();
        }

        try
        {
            await foreach (var block in source.StreamAsync(tuning, gains, ct).ConfigureAwait(false))
            {
                if (block.CenterHz != tuning.CenterHz) continue;
                var window = _windows[w];
                var seconds = block.Length / _rate;
                var squelch = SquelchDb;
                if (Phase == ScanPhase.Scanning)
                {
                    meter.Add(block, window);
                    if (meter.Seconds < DwellSeconds) continue;
                    var priority = PriorityHz;
                    var active = window.Channels
                        .Where(c => !IsLockedOut(c.Hz))
                        .Select(c => (Channel: c, Snr: meter.SnrDb(c)))
                        .Where(x => x.Snr >= Math.Max(squelch, 3))
                        .OrderByDescending(x => x.Channel.Hz == priority)
                        .ThenByDescending(x => x.Snr)
                        .FirstOrDefault();
                    if (active.Channel is not null) Stop(active.Channel, window.CenterHz);
                    else if (Hold) meter.Reset();
                    else NextWindow();
                    continue;
                }

                // Receiving.
                var channel = heard!;
                demod!.SquelchDb = squelch;
                var audio = demod.Process(block);
                received += seconds;
                CurrentSnrDb = demod.SnrDb;
                IsOpen = demod.IsOpen;
                if (demod.IsOpen)
                {
                    everOpen = true;
                    closed = 0;
                    peak = Math.Max(peak, demod.SnrDb);
                }
                else closed += seconds;
                Audio?.Invoke(channel, audio, demod.IsOpen);

                // A priority channel in the same stretch takes over as soon as it is active.
                if (PriorityHz is { } p && p != channel.Hz && window.Channels.FirstOrDefault(c => c.Hz == p) is { } pc && !IsLockedOut(p))
                {
                    meter.Add(block, window);
                    if (meter.Seconds >= DwellSeconds)
                    {
                        var prioritySnr = meter.SnrDb(pc);
                        meter.Reset();
                        if (prioritySnr >= Math.Max(squelch, 3))
                        {
                            Leave();
                            Stop(pc, window.CenterHz);
                            continue;
                        }
                    }
                }

                var done = _skip || IsLockedOut(channel.Hz) ||
                           (!Hold && (everOpen ? closed >= HangSeconds : received >= FalseStopSeconds));
                if (done)
                {
                    Leave();
                    NextWindow();
                }
            }
        }
        finally
        {
            Leave();
            Phase = ScanPhase.Starting;
        }
    }

    private int IndexOfWindow(long hz)
    {
        for (var k = 0; k < _windows.Count; k++)
            if (_windows[k].Channels.Any(c => c.Hz == hz)) return k;
        return -1;
    }
}

/// <summary>
/// Measures many channels at once: averages windowed spectra of the blocks it is given, and reports each channel's
/// power over the noise floor (the median bin), in dB, as signal plus noise over noise.
/// </summary>
internal sealed class ChannelMeter
{
    private const int Size = 4096;
    private const int PerBlock = 4;
    private readonly double _rate;
    private readonly Fft _fft = new(Size);
    private readonly float[] _window = new float[Size];
    private readonly double[] _sum = new double[Size];
    private double _noiseSum;
    private int _spectra;
    private long _centerHz;

    public ChannelMeter(double rate)
    {
        _rate = rate;
        for (var k = 0; k < Size; k++) _window[k] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * k / Size));
    }

    public double Seconds { get; private set; }

    public void Reset()
    {
        Array.Clear(_sum);
        _noiseSum = 0;
        _spectra = 0;
        Seconds = 0;
    }

    public void Add(IqCapture block, ScanWindow window)
    {
        _centerHz = window.CenterHz;
        Seconds += block.Length / _rate;
        if (block.Length < Size) return;
        var count = Math.Min(PerBlock, block.Length / Size);
        var step = count > 1 ? (block.Length - Size) / (count - 1) : 0;
        var re = new float[Size];
        var im = new float[Size];
        var p = new double[Size];
        for (var s = 0; s < count; s++)
        {
            var at = s * step;
            for (var k = 0; k < Size; k++)
            {
                re[k] = block.I[at + k] * _window[k];
                im[k] = block.Q[at + k] * _window[k];
            }
            _fft.Forward(re, im);
            for (var k = 0; k < Size; k++)
            {
                p[k] = re[k] * re[k] + im[k] * im[k];
                _sum[k] += p[k];
            }
            Array.Sort(p);
            // A noise bin's power is exponentially distributed: its median is ln 2 times its mean.
            _noiseSum += p[Size / 2] / Math.Log(2);
            _spectra++;
        }
    }

    /// <summary>The channel's power over the noise in the same width, in dB (about 0 with nothing there).</summary>
    public double SnrDb(ScanChannel channel)
    {
        if (_spectra == 0 || _noiseSum <= 0) return 0;
        var binHz = _rate / Size;
        var offset = channel.Hz - _centerHz;
        var from = (int)Math.Round((offset - channel.HalfWidthHz) / binHz);
        var to = (int)Math.Round((offset + channel.HalfWidthHz) / binHz);
        double power = 0;
        var bins = 0;
        for (var b = from; b <= to; b++)
        {
            var k = ((b % Size) + Size) % Size;
            power += _sum[k];
            bins++;
        }
        var noise = _noiseSum * bins;
        return Math.Max(0, 10 * Math.Log10(power / noise));
    }
}
