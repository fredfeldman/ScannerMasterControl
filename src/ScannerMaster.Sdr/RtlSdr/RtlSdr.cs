using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using ScannerMaster.Sdr.Classify;

namespace ScannerMaster.Sdr.RtlSdr;

/// <summary>
/// The librtlsdr functions the app uses (GPL-2, loaded at run time from the user's rtl-sdr tools, PothosSDR or
/// radioconda install; rtlsdr.dll or librtlsdr.dll). An RTL-SDR can't transmit, and no function here changes the
/// dongle's EEPROM or turns its bias-tee on.
/// </summary>
internal static unsafe class RtlSdrNative
{
    private const string Lib = "rtlsdr";

    static RtlSdrNative() => SdrNative.EnsureResolver();

    [DllImport(Lib, EntryPoint = "rtlsdr_get_device_count", CallingConvention = CallingConvention.Cdecl)]
    public static extern uint GetDeviceCount();

    [DllImport(Lib, EntryPoint = "rtlsdr_get_device_usb_strings", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetDeviceUsbStrings(uint index, byte* manufacturer, byte* product, byte* serial);

    [DllImport(Lib, EntryPoint = "rtlsdr_get_index_by_serial", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetIndexBySerial([MarshalAs(UnmanagedType.LPStr)] string serial);

    [DllImport(Lib, EntryPoint = "rtlsdr_open", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Open(out nint device, uint index);

    [DllImport(Lib, EntryPoint = "rtlsdr_close", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Close(nint device);

    [DllImport(Lib, EntryPoint = "rtlsdr_set_center_freq", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetCenterFreq(nint device, uint hz);

    [DllImport(Lib, EntryPoint = "rtlsdr_set_freq_correction", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetFreqCorrection(nint device, int ppm);

    [DllImport(Lib, EntryPoint = "rtlsdr_get_tuner_gains", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetTunerGains(nint device, int* gains);

    [DllImport(Lib, EntryPoint = "rtlsdr_set_tuner_gain_mode", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetTunerGainMode(nint device, int manual);

    [DllImport(Lib, EntryPoint = "rtlsdr_set_tuner_gain", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetTunerGain(nint device, int tenthsDb);

    [DllImport(Lib, EntryPoint = "rtlsdr_set_sample_rate", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetSampleRate(nint device, uint rate);

    [DllImport(Lib, EntryPoint = "rtlsdr_set_direct_sampling", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetDirectSampling(nint device, int mode);

    [DllImport(Lib, EntryPoint = "rtlsdr_reset_buffer", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ResetBuffer(nint device);

    [DllImport(Lib, EntryPoint = "rtlsdr_read_sync", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ReadSync(nint device, byte* buffer, int length, out int read);

    [DllImport(Lib, EntryPoint = "rtlsdr_read_async", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ReadAsync(nint device, delegate* unmanaged[Cdecl]<byte*, uint, nint, void> callback, nint context, uint buffers, uint bufferLength);

    [DllImport(Lib, EntryPoint = "rtlsdr_cancel_async", CallingConvention = CallingConvention.Cdecl)]
    public static extern int CancelAsync(nint device);
}

public sealed record RtlSdrDeviceInfo(int Index, string Serial, string Product)
{
    public override string ToString() => $"{(Product.Length > 0 ? Product : "RTL-SDR")} {Serial}".Trim();
}

/// <summary>One open RTL-SDR dongle. Not thread-safe, except that <see cref="Tune"/> may be called while <see cref="Stream"/> runs.</summary>
public sealed unsafe class RtlSdrDevice : IDisposable
{
    /// <summary>Below this the dongle is switched to direct sampling (RTL-SDR Blog V3 and similar) to reach HF.</summary>
    public const long DirectSamplingBelowHz = 24_000_000;

    public const long MaxHz = 1_766_000_000;

    public static string MissingLibraryAdvice =>
        "librtlsdr (rtlsdr.dll or librtlsdr.dll) was not found. It comes with the rtl-sdr tools (osmocom or RTL-SDR Blog " +
        "release for Windows), PothosSDR or radioconda: install one, or set the SDR software folder to the folder that holds it. " +
        "The dongle needs the WinUSB driver (install it with Zadig).";

    private nint _device;
    private int _direct = -1;
    private long _centerHz = -1;

    private RtlSdrDevice(nint device) => _device = device;

    /// <summary>Folder the user chose for SDR software; read when the DLL is first loaded.</summary>
    public static string? Folder
    {
        get => SdrNative.Folder;
        set => SdrNative.Folder = value;
    }

    public static IReadOnlyList<RtlSdrDeviceInfo> ListDevices(string? folder = null)
    {
        Folder = folder;
        var result = new List<RtlSdrDeviceInfo>();
        Guard(() =>
        {
            var count = RtlSdrNative.GetDeviceCount();
            var manufacturer = stackalloc byte[256];
            var product = stackalloc byte[256];
            var serial = stackalloc byte[256];
            for (var i = 0u; i < count; i++)
            {
                manufacturer[0] = product[0] = serial[0] = 0;
                RtlSdrNative.GetDeviceUsbStrings(i, manufacturer, product, serial);
                result.Add(new RtlSdrDeviceInfo((int)i, Text(serial), Text(product)));
            }
        });
        return result;
    }

    private static string Text(byte* s) => Marshal.PtrToStringAnsi((nint)s)?.Trim() ?? "";

    /// <summary>Opens the dongle with <paramref name="serial"/>, or the first one.</summary>
    public static RtlSdrDevice Open(string? serial, string? folder = null)
    {
        Folder = folder;
        RtlSdrDevice? opened = null;
        Guard(() =>
        {
            if (RtlSdrNative.GetDeviceCount() == 0)
                throw new IOException("No RTL-SDR found. Plug it in and check it has the WinUSB driver (install it with Zadig).");
            var index = 0;
            if (!string.IsNullOrWhiteSpace(serial))
            {
                index = RtlSdrNative.GetIndexBySerial(serial);
                if (index < 0) throw new IOException($"The RTL-SDR with serial {serial} isn't plugged in.");
            }
            var r = RtlSdrNative.Open(out var device, (uint)index);
            if (r < 0 || device == 0)
                throw new IOException($"Couldn't open the RTL-SDR ({r}). Is another program using it, and does it have the WinUSB driver (Zadig)?");
            opened = new RtlSdrDevice(device);
        });
        return opened!;
    }

    /// <summary>Sets the sample rate, the gain in dB (0 for automatic) and the frequency correction in ppm.</summary>
    public void Configure(uint rate, int gainDb, int ppm)
    {
        Check(RtlSdrNative.SetSampleRate(_device, rate), $"Setting the sample rate to {rate / 1e6:0.###} MS/s");
        // -2 means the correction is already that value.
        if (ppm != 0 && RtlSdrNative.SetFreqCorrection(_device, ppm) is var c && c < 0 && c != -2)
            throw new IOException($"Setting the frequency correction to {ppm} ppm failed ({c}).");
        if (gainDb <= 0)
        {
            Check(RtlSdrNative.SetTunerGainMode(_device, 0), "Setting automatic gain");
            return;
        }
        Check(RtlSdrNative.SetTunerGainMode(_device, 1), "Setting manual gain");
        var n = RtlSdrNative.GetTunerGains(_device, null);
        var wanted = gainDb * 10;
        var best = wanted;
        if (n > 0)
        {
            var gains = new int[n];
            fixed (int* g = gains) RtlSdrNative.GetTunerGains(_device, g);
            best = gains.MinBy(g => Math.Abs(g - wanted));
        }
        Check(RtlSdrNative.SetTunerGain(_device, best), $"Setting the gain to {best / 10.0:0.#} dB");
    }

    /// <summary>Tunes to <paramref name="hz"/>, switching direct sampling on below 24 MHz.</summary>
    public void Tune(long hz)
    {
        if (hz <= 0 || hz > MaxHz) throw new IOException($"An RTL-SDR can't tune to {hz / 1e6:0.###} MHz.");
        var direct = hz < DirectSamplingBelowHz ? 2 : 0;   // 2: the Q branch, which RTL-SDR Blog dongles wire to the HF input
        if (direct != _direct)
        {
            RtlSdrNative.SetDirectSampling(_device, direct);   // dongles without it just ignore this
            _direct = direct;
        }
        if (hz == _centerHz) return;
        Check(RtlSdrNative.SetCenterFreq(_device, (uint)hz), $"Tuning to {hz / 1e6:0.#####} MHz");
        _centerHz = hz;
    }

    /// <summary>Reads <paramref name="pairs"/> samples (blocking), full scale ±1.</summary>
    public (float[] I, float[] Q) Read(int pairs, int discardPairs = 0)
    {
        Check(RtlSdrNative.ResetBuffer(_device), "Starting to receive");
        // Reads must be a multiple of 512 bytes.
        var total = (pairs + discardPairs) * 2;
        var length = (total + 511) / 512 * 512;
        var bytes = new byte[length];
        var filled = 0;
        fixed (byte* b = bytes)
        {
            while (filled < length)
            {
                var chunk = Math.Min(length - filled, 256 * 1024);
                Check(RtlSdrNative.ReadSync(_device, b + filled, chunk, out var got), "Reading samples");
                if (got <= 0) throw new IOException("The RTL-SDR stopped sending. Was it unplugged?");
                filled += got;
            }
        }
        var i = new float[pairs];
        var q = new float[pairs];
        Convert(bytes.AsSpan(discardPairs * 2, pairs * 2), i, q);
        return (i, q);
    }

    internal static void Convert(ReadOnlySpan<byte> bytes, float[] i, float[] q)
    {
        for (var k = 0; k < i.Length; k++)
        {
            i[k] = (bytes[2 * k] - 127.5f) / 127.5f;
            q[k] = (bytes[2 * k + 1] - 127.5f) / 127.5f;
        }
    }

    /// <summary>
    /// Receives until <paramref name="ct"/> is cancelled, calling <paramref name="onBlock"/> on librtlsdr's thread for
    /// each block. Blocks the calling thread.
    /// </summary>
    public void Stream(Action<byte[]> onBlock, CancellationToken ct)
    {
        Check(RtlSdrNative.ResetBuffer(_device), "Starting to receive");
        var state = new StreamState(onBlock, _device);
        var handle = GCHandle.Alloc(state);
        var device = _device;
        using var cancel = ct.Register(() => RtlSdrNative.CancelAsync(device));
        try
        {
            if (ct.IsCancellationRequested) return;
            // 8 buffers of 32 ms at 1 MS/s.
            var r = RtlSdrNative.ReadAsync(_device, &OnBlock, GCHandle.ToIntPtr(handle), 8, 65536);
            if (r < 0 && !ct.IsCancellationRequested) throw new IOException($"The RTL-SDR stopped receiving ({r}). Was it unplugged?");
            if (state.Error is { } ex) throw new IOException("Receiving failed: " + ex.Message, ex);
        }
        finally
        {
            handle.Free();
        }
    }

    private sealed class StreamState(Action<byte[]> onBlock, nint device)
    {
        public Action<byte[]> OnBlock { get; } = onBlock;
        public nint Device { get; } = device;
        public Exception? Error;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnBlock(byte* buffer, uint length, nint context)
    {
        if (GCHandle.FromIntPtr(context).Target is not StreamState state || state.Error is not null) return;
        try
        {
            state.OnBlock(new ReadOnlySpan<byte>(buffer, (int)length).ToArray());
        }
        catch (Exception ex)
        {
            state.Error = ex;
            // Stop receiving, so Stream returns and reports the error instead of streaming on into nothing.
            RtlSdrNative.CancelAsync(state.Device);
        }
    }

    private static void Check(int result, string what)
    {
        if (result < 0) throw new IOException($"{what} failed ({result}).");
    }

    /// <summary>Turns a missing librtlsdr into a message the user can act on.</summary>
    internal static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (DllNotFoundException ex)
        {
            throw new FileNotFoundException(MissingLibraryAdvice, "rtlsdr.dll", ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new IOException($"The installed librtlsdr is missing a function ({ex.Message}). Install a current rtl-sdr release.", ex);
        }
        catch (BadImageFormatException ex)
        {
            throw new IOException("The librtlsdr found is for a different kind of Windows (32-bit?). Install the 64-bit rtl-sdr tools.", ex);
        }
    }

    public void Dispose()
    {
        if (_device == 0) return;
        RtlSdrNative.Close(_device);
        _device = 0;
    }
}

/// <summary>An RTL-SDR through librtlsdr, at 1.024 MS/s. Retunes in a few milliseconds, without restarting anything.</summary>
public sealed class RtlSdrIqSource(string? serial = null, string? folder = null) : IIqSource
{
    private const uint Rate = 1_024_000;

    public string Name => "RTL-SDR";

    public double SampleRate => Rate;

    public Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct) =>
        Task.Factory.StartNew(() =>
        {
            using var radio = RtlSdrDevice.Open(serial, folder);
            radio.Configure(Rate, gains.LnaDb, gains.Ppm);
            var center = IqSources.CenterFor(targetHz);
            radio.Tune(center);
            ct.ThrowIfCancellationRequested();
            var (i, q) = radio.Read((int)(Rate * IqSources.Seconds), discardPairs: (int)(Rate / 10));
            return new IqCapture(i, q, Rate, center);
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public async IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, [EnumeratorCancellation] CancellationToken ct)
    {
        var queue = IqSources.Queue();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var radio = RtlSdrDevice.Open(serial, folder);
        long center = tuning.CenterHz;
        var skip = 0;
        try
        {
            radio.Configure(Rate, gains.LnaDb, gains.Ppm);
            radio.Tune(center);
        }
        catch
        {
            radio.Dispose();
            throw;
        }
        var receiver = Task.Factory.StartNew(() =>
        {
            try
            {
                radio.Stream(bytes =>
                {
                    if (Volatile.Read(ref skip) > 0)
                    {
                        Interlocked.Decrement(ref skip);
                        return;
                    }
                    var n = bytes.Length / 2;
                    var i = new float[n];
                    var q = new float[n];
                    RtlSdrDevice.Convert(bytes, i, q);
                    queue.Writer.TryWrite(new IqCapture(i, q, Rate, Interlocked.Read(ref center)));
                }, stop.Token);
                queue.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                queue.Writer.TryComplete(ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await foreach (var block in IqSources.Drain(queue.Reader, "The RTL-SDR stopped sending. Was it unplugged?", TimeSpan.FromSeconds(3), ct).ConfigureAwait(false))
            {
                if (tuning.CenterHz is var wanted && wanted != Interlocked.Read(ref center))
                {
                    // Retune while receiving; the next block or two still hold the old frequency and settling.
                    Volatile.Write(ref skip, 2);
                    radio.Tune(wanted);
                    Interlocked.Exchange(ref center, wanted);
                    continue;
                }
                if (block.CenterHz == tuning.CenterHz) yield return block;
            }
        }
        finally
        {
            stop.Cancel();
            try { await receiver.ConfigureAwait(false); } catch (Exception) { }
            radio.Dispose();
        }
    }
}

/// <summary>
/// Sweeps with an RTL-SDR through librtlsdr: it steps across the range, keeping the middle three quarters of each
/// step (the dongle's filter rolls off at the edges) and filling in the DC spike at the centre. Much faster than
/// rtl_power, and it can share the dongle with Listen.
/// </summary>
public sealed class RtlSdrSweepSource(string? serial = null, string? folder = null) : ISpectrumSource
{
    public string Name => "RTL-SDR (librtlsdr)";

    /// <summary>How much of each step is kept.</summary>
    public const double Keep = 0.75;

    /// <summary>The sample rate and FFT size for a bin width: the rate is a whole number of bins, near 2 MS/s.</summary>
    public static (uint Rate, int Size) Plan(double binHz)
    {
        if (binHz <= 0) throw new ArgumentOutOfRangeException(nameof(binHz));
        var size = (int)Math.Ceiling(1_800_000 / binHz);
        if (size < 8) size = 8;
        var rate = size * binHz;
        if (rate > 2_400_000) throw new IOException("An RTL-SDR can't make bins wider than 300 kHz. Choose a narrower bin.");
        if (size > 1 << 18) throw new IOException("That bin is too narrow for an RTL-SDR sweep. Choose 100 Hz or more.");
        return ((uint)Math.Round(rate), size);
    }

    public async IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, [EnumeratorCancellation] CancellationToken ct)
    {
        var rows = Channel.CreateBounded<SpectrumRow>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
        var worker = Task.Factory.StartNew(() =>
        {
            try
            {
                using var radio = RtlSdrDevice.Open(serial, folder);
                var (rate, size) = Plan(settings.BinHz);
                radio.Configure(rate, settings.LnaDb, settings.Ppm);
                var sweeper = new RtlSweepMath(settings, rate, size);
                while (!ct.IsCancellationRequested)
                {
                    foreach (var center in sweeper.Centers)
                    {
                        ct.ThrowIfCancellationRequested();
                        radio.Tune(center);
                        var (i, q) = radio.Read(size * sweeper.Averages, discardPairs: (int)(rate / 50));
                        if (sweeper.Row(center, i, q, DateTime.Now) is { } row)
                            rows.Writer.WriteAsync(row, ct).AsTask().GetAwaiter().GetResult();
                    }
                }
                rows.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                rows.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                rows.Writer.TryComplete(ex);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await foreach (var row in rows.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return row;
            await worker.ConfigureAwait(false);
        }
        finally
        {
            // Let the worker close the dongle before the next program opens it.
            try { await worker.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false); } catch (Exception) { }
        }
    }
}

/// <summary>The arithmetic of <see cref="RtlSdrSweepSource"/>, kept apart so it can be tested without a dongle.</summary>
public sealed class RtlSweepMath
{
    private readonly SweepSettings _s;
    private readonly int _size;
    private readonly int _keepFrom, _keepBins;
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly float[] _re, _im;
    private readonly double[] _power;

    public RtlSweepMath(SweepSettings settings, uint rate, int size)
    {
        _s = settings;
        _size = size;
        Rate = rate;
        _keepBins = Math.Max(1, (int)(size * RtlSdrSweepSource.Keep));
        _keepFrom = (size - _keepBins) / 2;
        _fft = new Fft(size);
        _window = new float[size];
        var sum = 0.0;
        for (var k = 0; k < size; k++)
        {
            _window[k] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * k / size));
            sum += _window[k];
        }
        _windowGain = sum;
        _re = new float[size];
        _im = new float[size];
        _power = new double[size];
        // Average about 20 ms per step.
        Averages = Math.Clamp((int)(rate * 0.02 / size), 1, 64);
        var step = _keepBins * settings.BinHz;
        var centers = new List<long>();
        // The first step's kept part starts at the sweep's start.
        for (var lo = (double)settings.StartHz; lo < settings.StopHz; lo += step)
            centers.Add((long)Math.Round(lo - (_keepFrom - size / 2.0) * settings.BinHz));
        Centers = centers;
    }

    private readonly double _windowGain;

    public uint Rate { get; }

    public int Averages { get; }

    /// <summary>The frequencies the dongle is tuned to, in order.</summary>
    public IReadOnlyList<long> Centers { get; }

    /// <summary>One row from one step's samples, cut to the sweep's range; null if nothing of it is inside.</summary>
    public SpectrumRow? Row(long center, float[] i, float[] q, DateTime time)
    {
        Array.Clear(_power);
        var blocks = Math.Max(1, Math.Min(Averages, i.Length / _size));
        for (var b = 0; b < blocks; b++)
        {
            for (var k = 0; k < _size; k++)
            {
                _re[k] = i[b * _size + k] * _window[k];
                _im[k] = q[b * _size + k] * _window[k];
            }
            _fft.Forward(_re, _im);
            for (var k = 0; k < _size; k++) _power[k] += _re[k] * (double)_re[k] + _im[k] * (double)_im[k];
        }
        var scale = 1.0 / (blocks * _windowGain * _windowGain);
        var bin = _s.BinHz;
        var firstHz = center + (_keepFrom - _size / 2.0) * bin;   // the low edge of the first kept bin
        var db = new List<float>(_keepBins);
        long? startHz = null;
        for (var j = 0; j < _keepBins; j++)
        {
            var shifted = _keepFrom + j;                       // 0 is the lowest frequency
            var lowHz = firstHz + j * bin;
            if (lowHz < _s.StartHz - bin / 2) continue;
            if (lowHz + bin > _s.StopHz + bin / 2) break;
            var k = (shifted + _size / 2) % _size;             // FFT order: 0 is DC
            var p = _power[k];
            // The DC spike, which the window spreads into the bins either side: use the bins two away.
            if (_size >= 8 && (k <= 1 || k == _size - 1)) p = (_power[2] + _power[_size - 2]) / 2;
            startHz ??= (long)Math.Round(lowHz);
            db.Add((float)(10 * Math.Log10(Math.Max(p * scale, 1e-15))));
        }
        return db.Count == 0 ? null : new SpectrumRow(time, startHz!.Value, bin, [.. db]);
    }
}
