namespace ScannerMaster.Sdr;

/// <summary>
/// The sweep range on a fixed grid: the latest level, a running average and a max-hold per bin, plus a
/// noise floor per 1 MHz slice (the median of the average, so busy channels barely raise it). Rows of any
/// bin width are mapped onto the grid. Not thread-safe; <see cref="SignalFinder"/> locks around it.
/// </summary>
public sealed class SpectrumGrid
{
    public const int MaxBins = 65536;
    private const long SliceHz = 1_000_000;
    private const float Empty = float.NaN;
    private const float Alpha = 0.2f;

    private readonly float[] _floor;
    private readonly bool[] _floorDirty;

    public SpectrumGrid(long startHz, long stopHz, double binHz)
    {
        if (stopHz <= startHz) throw new ArgumentException("The stop frequency must be above the start.");
        StartHz = startHz;
        StopHz = stopHz;
        var bins = (int)Math.Ceiling((stopHz - startHz) / binHz);
        if (bins > MaxBins) bins = MaxBins;
        BinHz = (stopHz - startHz) / (double)bins;
        Latest = Filled(bins);
        Average = Filled(bins);
        MaxHold = Filled(bins);
        var slices = (int)Math.Ceiling((stopHz - startHz) / (double)SliceHz);
        _floor = Filled(slices);
        _floorDirty = new bool[slices];
    }

    public long StartHz { get; }
    public long StopHz { get; }
    public double BinHz { get; }
    public float[] Latest { get; }
    public float[] Average { get; }
    public float[] MaxHold { get; }
    public int Length => Latest.Length;

    /// <summary>Counts every update, so a viewer can tell when to redraw.</summary>
    public long Version { get; private set; }

    private static float[] Filled(int n)
    {
        var a = new float[n];
        Array.Fill(a, Empty);
        return a;
    }

    public int IndexOf(double hz) => (int)Math.Floor((hz - StartHz) / BinHz);

    public void Update(SpectrumRow row)
    {
        var first = Math.Max(0, IndexOf(row.StartHz));
        var last = Math.Min(Length - 1, IndexOf(row.EndHz - 1));
        for (var g = first; g <= last; g++)
        {
            // The row's bins that overlap grid bin g: take the strongest.
            var lo = StartHz + g * BinHz;
            var hi = lo + BinHz;
            var a = (int)Math.Floor((lo - row.StartHz) / row.BinHz);
            var b = (int)Math.Ceiling((hi - row.StartHz) / row.BinHz) - 1;
            a = Math.Clamp(a, 0, row.Db.Length - 1);
            b = Math.Clamp(b, a, row.Db.Length - 1);
            var v = float.MinValue;
            for (var i = a; i <= b; i++) v = Math.Max(v, row.Db[i]);
            Latest[g] = v;
            Average[g] = float.IsNaN(Average[g]) ? v : Average[g] + Alpha * (v - Average[g]);
            MaxHold[g] = float.IsNaN(MaxHold[g]) ? v : Math.Max(MaxHold[g], v);
            _floorDirty[(int)((lo - StartHz) / SliceHz)] = true;
        }
        Version++;
    }

    /// <summary>Noise floor (dB) around <paramref name="hz"/>; NaN before anything was seen there.</summary>
    public float FloorAt(double hz)
    {
        var s = (int)Math.Clamp((hz - StartHz) / SliceHz, 0, _floor.Length - 1);
        if (_floorDirty[s])
        {
            _floor[s] = Median(s);
            _floorDirty[s] = false;
        }
        return _floor[s];
    }

    private float Median(int slice)
    {
        var a = Math.Max(0, IndexOf(StartHz + slice * SliceHz));
        var b = Math.Min(Length - 1, IndexOf(StartHz + (slice + 1) * SliceHz) - 1);
        var values = new List<float>(Math.Max(1, b - a + 1));
        for (var i = a; i <= b; i++) if (!float.IsNaN(Average[i])) values.Add(Average[i]);
        if (values.Count == 0) return Empty;
        values.Sort();
        return values[values.Count / 2];
    }

    public void ResetMaxHold() => Array.Copy(Latest, MaxHold, Length);
}
