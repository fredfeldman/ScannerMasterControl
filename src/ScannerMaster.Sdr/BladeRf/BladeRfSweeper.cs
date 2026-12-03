namespace ScannerMaster.Sdr.BladeRf;

/// <summary>How a timed read went.</summary>
public enum RadioRead
{
    Ok,
    /// <summary>The requested start was already gone from the stream (the host fell behind).</summary>
    Late,
    /// <summary>Samples were lost inside the block (USB couldn't keep up), so it can't be trusted.</summary>
    Overrun,
}

/// <summary>
/// The receive operations the bladeRF sweep needs, in sample-timestamp terms. The native bladeRF
/// implements them with libbladeRF's timed retunes and timestamped reads; tests use a fake radio.
/// </summary>
public interface ISteppingRadio
{
    /// <summary>Gets ready to tune to each frequency (the bladeRF works out and keeps quick-tune values).</summary>
    void PrepareTunings(IReadOnlyList<long> loHz);

    /// <summary>The receiver's current sample timestamp.</summary>
    ulong Timestamp();

    /// <summary>Retunes to prepared tuning <paramref name="tuning"/> at sample <paramref name="at"/>. False when the retune queue is full.</summary>
    bool ScheduleRetune(int tuning, ulong at);

    /// <summary>Reads <paramref name="count"/> samples starting at sample <paramref name="at"/> into re/im, full scale ±1.</summary>
    RadioRead Read(ulong at, float[] re, float[] im, int count);
}

/// <summary>
/// Sweeps by stepping a radio that has no sweep mode of its own (the bladeRF). It uses the HackRF's band
/// scheme (<see cref="QuarterBandTransform"/>), so both radios give the same rows. Retunes are scheduled in
/// batches at future sample times, each a settle time ahead of its capture, so no block mixes samples
/// from before and after a retune. The lead before a batch grows whenever the host falls behind.
/// </summary>
public sealed class SteppingSweeper
{
    public const int Batch = 8;
    public const int SettleSamples = 10_000;          // 0.5 ms at 20 MS/s for the synthesiser to lock
    public const int GuardSamples = 64;
    public const ulong MinLeadSamples = 200_000;      // 10 ms: room to schedule a batch over USB
    public const ulong MaxLeadSamples = 4_000_000;    // 200 ms

    private readonly ISteppingRadio _radio;
    private readonly QuarterBandTransform _transform;
    private readonly IReadOnlyList<long> _blocks;
    private ulong _lead = MinLeadSamples;
    private ulong _lastScheduledEnd;

    public SteppingSweeper(ISteppingRadio radio, SweepSettings settings)
    {
        _radio = radio;
        _transform = new QuarterBandTransform(settings.BinHz);
        _blocks = QuarterBandTransform.BlockFrequencies(settings.StartHz, settings.StopHz);
        LoHz = _blocks.Select(f => f + QuarterBandTransform.OffsetHz).ToList();
    }

    /// <summary>Every frequency the radio is tuned to, in sweep order.</summary>
    public IReadOnlyList<long> LoHz { get; }

    /// <summary>Samples from one retune to the next.</summary>
    public int PeriodSamples => SettleSamples + _transform.FftSize + GuardSamples;

    public long Blocks { get; private set; }
    public long Sweeps { get; private set; }

    /// <summary>Blocks thrown away because the host fell behind or samples were lost.</summary>
    public long Dropped { get; private set; }

    /// <summary>Rows until cancelled. Call <see cref="ISteppingRadio.PrepareTunings"/> through <see cref="Prepare"/> first.</summary>
    public IEnumerable<SpectrumRow> Run(Func<DateTime> clock, CancellationToken ct)
    {
        var next = 0;
        var fullQueueTries = 0;
        while (!ct.IsCancellationRequested)
        {
            // Never start a batch before retunes already queued have happened.
            var start = Math.Max(_radio.Timestamp() + _lead, _lastScheduledEnd);
            var batch = new List<(int Block, ulong At)>(Batch);
            for (var k = 0; k < Batch; k++)
            {
                var block = (next + k) % _blocks.Count;
                var at = start + (ulong)(k * PeriodSamples);
                if (!_radio.ScheduleRetune(block, at)) break;
                batch.Add((block, at));
                _lastScheduledEnd = at + (ulong)PeriodSamples;
            }
            if (batch.Count == 0)
            {
                // The retune queue is still full of earlier requests; try again a little later.
                if (++fullQueueTries > 50) throw new IOException("The bladeRF's retune queue stays full.");
                Thread.Sleep(5);
                continue;
            }
            fullQueueTries = 0;

            foreach (var (block, at) in batch)
            {
                if (ct.IsCancellationRequested) yield break;
                var result = _radio.Read(at + SettleSamples, _transform.Re, _transform.Im, _transform.FftSize);
                if (result != RadioRead.Ok)
                {
                    Dropped++;
                    if (result == RadioRead.Late) _lead = Math.Min(MaxLeadSamples, _lead * 2);
                    // Start again from this block; queued retunes still fire, and the next batch starts after them.
                    break;
                }
                var (low, high) = _transform.Transform(_blocks[block], clock());
                yield return low;
                yield return high;
                Blocks++;
                next = (block + 1) % _blocks.Count;
                if (next == 0) Sweeps++;
            }
        }
    }

    /// <summary>Tells the radio every frequency it will be tuned to.</summary>
    public void Prepare() => _radio.PrepareTunings(LoHz);
}
