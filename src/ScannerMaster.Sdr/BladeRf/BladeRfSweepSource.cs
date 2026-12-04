using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace ScannerMaster.Sdr.BladeRf;

/// <summary>A connected bladeRF, as listed by libbladeRF.</summary>
public sealed record BladeRfDeviceInfo(string Serial, string Product)
{
    public string ShortSerial => Serial.Length > 12 ? Serial[..12] : Serial;
    public override string ToString() => $"{Product} {ShortSerial}";
}

/// <summary>
/// Sweeps with a bladeRF (2.0 micro or the original) through libbladeRF: <see cref="SteppingSweeper"/>
/// steps the tuning with quick-tune retunes scheduled at sample timestamps, and each block becomes the
/// same rows the HackRF gives. Receive only. If the bladeRF is unplugged or stops sending, the read ends
/// with an error.
/// </summary>
public sealed class BladeRfSweepSource(string? serial = null, string? folder = null) : ISpectrumSource
{
    public string Name => "bladeRF (libbladeRF)";

    public static string MissingLibraryAdvice =>
        "libbladeRF (bladeRF.dll) was not found. Install the bladeRF software from Nuand, PothosSDR or radioconda, or set the folder that holds bladeRF.dll.";

    /// <summary>Blocks, sweeps and dropped blocks of the running sweep (for the status line).</summary>
    public SteppingSweeper? Sweeper { get; private set; }

    /// <summary>The bladeRFs plugged in now. Throws <see cref="FileNotFoundException"/> if libbladeRF isn't installed.</summary>
    public static unsafe IReadOnlyList<BladeRfDeviceInfo> ListDevices(string? folder = null)
    {
        SdrNative.Folder = folder;
        var result = new List<BladeRfDeviceInfo>();
        Guard(() =>
        {
            var count = BladeRfNative.GetDeviceList(out var list);
            if (count == BladeRfNative.ErrNoDevice || count == 0) return;
            if (count < 0) throw new IOException($"Listing bladeRFs failed: {BladeRfNative.ErrorText(count)} ({count}).");
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var info = list + i;
                    var product = Marshal.PtrToStringAnsi((nint)info->Product) ?? "";
                    result.Add(new BladeRfDeviceInfo(Marshal.PtrToStringAnsi((nint)info->Serial) ?? "", product.Length > 0 ? product : "bladeRF"));
                }
            }
            finally
            {
                BladeRfNative.FreeDeviceList(list);
            }
        });
        return result;
    }

    public async IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, [EnumeratorCancellation] CancellationToken ct)
    {
        SdrNative.Folder = folder;
        var rows = Channel.CreateBounded<SpectrumRow>(new BoundedChannelOptions(8192) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var worker = Task.Factory.StartNew(() =>
        {
            try
            {
                Guard(() =>
                {
                    using var radio = NativeBladeRf.Open(serial);
                    radio.Configure(settings);
                    var sweeper = new SteppingSweeper(radio, settings);
                    radio.CheckRange(sweeper.LoHz);
                    sweeper.Prepare();
                    Sweeper = sweeper;
                    foreach (var row in sweeper.Run(() => DateTime.Now, stop.Token)) rows.Writer.TryWrite(row);
                });
                rows.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                rows.Writer.TryComplete(stop.IsCancellationRequested ? null : ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await foreach (var row in rows.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return row;
        }
        finally
        {
            stop.Cancel();
            await worker.ConfigureAwait(false);   // the radio is closed on the worker thread
        }
    }

    /// <summary>Turns a missing or outdated libbladeRF into a message the user can act on.</summary>
    internal static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (DllNotFoundException ex)
        {
            throw new FileNotFoundException(MissingLibraryAdvice, "bladeRF.dll", ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new IOException($"The installed libbladeRF is too old ({ex.Message}). Install a current bladeRF release.", ex);
        }
        catch (BadImageFormatException ex)
        {
            throw new IOException($"bladeRF.dll{(BladeRfNative.LoadedFrom is { } p ? $" ({p})" : "")} is not a 64-bit Windows DLL. Install the 64-bit bladeRF software.", ex);
        }
    }
}

/// <summary>A bladeRF opened through libbladeRF, receiving on RX1 with timestamped samples.</summary>
internal sealed unsafe class NativeBladeRf : ISteppingRadio, IDisposable
{
    private const uint Bandwidth = 18_000_000;
    private const uint ReadTimeoutMs = 2_000;

    private readonly nint _device;
    private BladeRfQuickTune[] _tunings = [];
    private long[] _lo = [];
    private short[] _buffer = [];

    private NativeBladeRf(nint device, string board)
    {
        _device = device;
        Board = board;
    }

    public string Board { get; }

    public static NativeBladeRf Open(string? serial)
    {
        var id = Encoding.ASCII.GetBytes((string.IsNullOrWhiteSpace(serial) ? "" : $"*:serial={serial.Trim()}") + "\0");
        int result;
        nint device;
        fixed (byte* p = id) result = BladeRfNative.Open(out device, string.IsNullOrWhiteSpace(serial) ? null : p);
        if (result == BladeRfNative.ErrNoDevice)
            throw new IOException(string.IsNullOrWhiteSpace(serial)
                ? "No bladeRF found. Plug it in and check its USB driver is installed (it comes with the bladeRF software)."
                : $"The bladeRF with serial number {serial} was not found. Is it plugged in?");
        if (result == BladeRfNative.ErrPermission)
            throw new IOException("Windows didn't allow access to the bladeRF. Is another program using it?");
        Check(result, "Opening the bladeRF");
        var board = Marshal.PtrToStringAnsi(BladeRfNative.GetBoardName(device)) ?? "bladeRF";
        var radio = new NativeBladeRf(device, board == "bladerf2" ? "bladeRF 2.0 micro" : board == "bladerf1" ? "bladeRF" : board);
        if (BladeRfNative.IsFpgaConfigured(device) != 1)
        {
            radio.Dispose();
            throw new IOException("The bladeRF's FPGA isn't loaded. Install the FPGA image with the bladeRF software (it loads automatically from there), or load it with bladeRF-cli -l.");
        }
        return radio;
    }

    public void Configure(SweepSettings s)
    {
        Check(BladeRfNative.SetSampleRate(_device, BladeRfNative.Rx0, QuarterBandTransform.SampleRate, out _), "Setting the sample rate");
        Check(BladeRfNative.SetBandwidth(_device, BladeRfNative.Rx0, Bandwidth, out _), "Setting the bandwidth");
        Check(BladeRfNative.SetGainMode(_device, BladeRfNative.Rx0, BladeRfNative.GainModeManual), "Setting manual gain");
        Check(BladeRfNative.SetGain(_device, BladeRfNative.Rx0, Math.Clamp(s.LnaDb, -15, 60)), "Setting the gain");
        var result = BladeRfNative.SyncConfig(_device, BladeRfNative.LayoutRxX1, BladeRfNative.FormatSc16Q11Meta, 16, 8192, 8, 3_500);
        if (result is BladeRfNative.ErrUpdateFpga or BladeRfNative.ErrUpdateFirmware or BladeRfNative.ErrNotInit)
            throw new IOException($"The bladeRF needs a firmware or FPGA update for timed sweeps ({BladeRfNative.ErrorText(result)}). Update it with the bladeRF software.");
        Check(result, "Setting up receiving");
        Check(BladeRfNative.EnableModule(_device, BladeRfNative.Rx0, true), "Starting the receiver");
    }

    /// <summary>Checks the bladeRF can tune to every frequency the sweep needs.</summary>
    public void CheckRange(IReadOnlyList<long> loHz)
    {
        if (BladeRfNative.GetFrequencyRange(_device, BladeRfNative.Rx0, out var range) != 0 || range is null) return;
        var scale = range->Scale > 0 ? range->Scale : 1;
        var min = (long)(range->Min * scale);
        var max = (long)(range->Max * scale);
        if (loHz.Min() < min || loHz.Max() > max)
            throw new IOException($"This {Board} tunes {min / 1e6:0}-{max / 1e6:0} MHz, so it can sweep about {(min - QuarterBandTransform.OffsetHz) / 1e6:0}-{(max + QuarterBandTransform.OffsetHz) / 1e6:0} MHz.");
    }

    public void PrepareTunings(IReadOnlyList<long> loHz)
    {
        _lo = [.. loHz];
        _tunings = new BladeRfQuickTune[_lo.Length];
        for (var i = 0; i < _lo.Length; i++)
        {
            Check(BladeRfNative.SetFrequency(_device, BladeRfNative.Rx0, (ulong)_lo[i]), $"Tuning to {_lo[i] / 1e6:0.###} MHz");
            fixed (BladeRfQuickTune* q = &_tunings[i]) Check(BladeRfNative.GetQuickTune(_device, BladeRfNative.Rx0, q), "Reading the quick-tune values");
        }
    }

    public ulong Timestamp()
    {
        Check(BladeRfNative.GetTimestamp(_device, BladeRfNative.DirectionRx, out var t), "Reading the timestamp");
        return t;
    }

    public bool ScheduleRetune(int tuning, ulong at)
    {
        int result;
        fixed (BladeRfQuickTune* q = &_tunings[tuning])
            result = BladeRfNative.ScheduleRetune(_device, BladeRfNative.Rx0, at, (ulong)_lo[tuning], q);
        if (result == BladeRfNative.ErrQueueFull) return false;
        Check(result, "Scheduling a retune");
        return true;
    }

    public RadioRead Read(ulong at, float[] re, float[] im, int count)
    {
        if (_buffer.Length < 2 * count) _buffer = new short[2 * count];
        var meta = new BladeRfMetadata { Timestamp = at, Flags = 0 };
        int result;
        fixed (short* p = _buffer) result = BladeRfNative.SyncRx(_device, p, (uint)count, &meta, ReadTimeoutMs);
        if (result == BladeRfNative.ErrTimePast) return RadioRead.Late;
        if (result == BladeRfNative.ErrTimeout)
            throw new IOException("No data from the bladeRF for 2 seconds. Was it unplugged?");
        if (result != 0)
            throw new IOException($"The bladeRF stopped sending ({BladeRfNative.ErrorText(result)}). Was it unplugged?");
        if ((meta.Status & BladeRfNative.StatusOverrun) != 0 || meta.ActualCount < count) return RadioRead.Overrun;
        for (var i = 0; i < count; i++)
        {
            re[i] = _buffer[2 * i] / 2048f;
            im[i] = _buffer[2 * i + 1] / 2048f;
        }
        return RadioRead.Ok;
    }

    /// <summary>
    /// Receives <paramref name="count"/> samples at <paramref name="rate"/> tuned to <paramref name="centerHz"/>, after
    /// throwing away the first tenth of a second while the tuning and gain settle. For one-off captures, not sweeps.
    /// </summary>
    public (float[] I, float[] Q) Capture(long centerHz, uint rate, int count, int gainDb, CancellationToken ct)
    {
        var i = new float[count];
        var q = new float[count];
        var done = -(int)(rate / 10);
        Receive(centerHz, rate, gainDb, (bi, bq, _) =>
        {
            for (var k = 0; k < bi.Length && done < count; k++, done++)
            {
                if (done < 0) continue;
                i[done] = bi[k];
                q[done] = bq[k];
            }
            return done < count;
        }, ct);
        return (i, q);
    }

    /// <summary>
    /// Receives continuously at <paramref name="rate"/> tuned to <paramref name="centerHz"/>, handing each block of
    /// 8192 samples and the frequency it was received at to <paramref name="onBlock"/> until it returns false or
    /// <paramref name="ct"/> is cancelled. When <paramref name="retune"/> gives a new frequency the radio is retuned
    /// between blocks, and the next few blocks (while it settles) are dropped.
    /// </summary>
    public void Receive(long centerHz, uint rate, int gainDb, Func<float[], float[], long, bool> onBlock, CancellationToken ct, Func<long>? retune = null)
    {
        if (BladeRfNative.GetFrequencyRange(_device, BladeRfNative.Rx0, out var range) == 0 && range is not null)
        {
            var scale = range->Scale > 0 ? range->Scale : 1;
            if (centerHz < range->Min * scale || centerHz > range->Max * scale)
                throw new IOException($"This {Board} tunes {range->Min * scale / 1e6:0}-{range->Max * scale / 1e6:0} MHz.");
        }
        Check(BladeRfNative.SetSampleRate(_device, BladeRfNative.Rx0, rate, out _), "Setting the sample rate");
        Check(BladeRfNative.SetBandwidth(_device, BladeRfNative.Rx0, 1_500_000, out _), "Setting the bandwidth");
        Check(BladeRfNative.SetGainMode(_device, BladeRfNative.Rx0, BladeRfNative.GainModeManual), "Setting manual gain");
        Check(BladeRfNative.SetGain(_device, BladeRfNative.Rx0, Math.Clamp(gainDb, -15, 60)), "Setting the gain");
        Check(BladeRfNative.SetFrequency(_device, BladeRfNative.Rx0, (ulong)centerHz), $"Tuning to {centerHz / 1e6:0.###} MHz");
        Check(BladeRfNative.SyncConfig(_device, BladeRfNative.LayoutRxX1, BladeRfNative.FormatSc16Q11, 16, 8192, 8, 3_500), "Setting up receiving");
        Check(BladeRfNative.EnableModule(_device, BladeRfNative.Rx0, true), "Starting the receiver");
        const int Block = 8192;
        var buffer = new short[2 * Block];
        var skip = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (retune?.Invoke() is { } wanted && wanted != centerHz)
            {
                CheckRange([wanted]);
                Check(BladeRfNative.SetFrequency(_device, BladeRfNative.Rx0, (ulong)wanted), $"Tuning to {wanted / 1e6:0.###} MHz");
                centerHz = wanted;
                skip = 3;
            }
            int result;
            fixed (short* p = buffer) result = BladeRfNative.SyncRx(_device, p, Block, null, ReadTimeoutMs);
            if (result == BladeRfNative.ErrTimeout) throw new IOException("No data from the bladeRF for 2 seconds. Was it unplugged?");
            if (result != 0) throw new IOException($"The bladeRF stopped sending ({BladeRfNative.ErrorText(result)}). Was it unplugged?");
            if (skip > 0)
            {
                skip--;
                continue;
            }
            var i = new float[Block];
            var q = new float[Block];
            for (var k = 0; k < Block; k++)
            {
                i[k] = buffer[2 * k] / 2048f;
                q[k] = buffer[2 * k + 1] / 2048f;
            }
            if (!onBlock(i, q, centerHz)) return;
        }
    }

    public void Dispose()
    {
        BladeRfNative.EnableModule(_device, BladeRfNative.Rx0, false);
        BladeRfNative.Close(_device);
    }

    private static void Check(int result, string what)
    {
        if (result != 0) throw new IOException($"{what} failed: {BladeRfNative.ErrorText(result)} ({result}).");
    }
}
