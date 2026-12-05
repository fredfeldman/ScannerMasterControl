using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using ScannerMaster.Sdr.BladeRf;
using ScannerMaster.Sdr.HackRf;
using Uniden.Protocol;
using Uniden.Simulator;

namespace ScannerMaster.Sdr.Classify;

/// <summary>
/// Records a second or two of IQ samples around one frequency, for <see cref="SignalClassifier"/>. The radio is
/// tuned <see cref="TuneBelowHz"/> below the signal so its own DC spike stays out of the way. Receive only.
/// </summary>
public interface IIqSource
{
    string Name { get; }

    /// <summary>Records <see cref="IqSources.Seconds"/> of samples around <paramref name="targetHz"/>, with the sweep's gains.</summary>
    Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct);

    /// <summary>The sample rate of <see cref="StreamAsync"/>.</summary>
    double SampleRate { get; }

    /// <summary>
    /// Receives until <paramref name="ct"/> is cancelled (or the enumeration is abandoned), in blocks of a few tens of
    /// milliseconds, tuned to <see cref="IqTuning.CenterHz"/>. Changing that while the stream runs retunes the radio:
    /// each block carries the centre it was received at, and blocks received while the radio settled are dropped.
    /// </summary>
    IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, CancellationToken ct);
}

/// <summary>Where a stream is tuned; the listener may change it while the stream runs.</summary>
public sealed class IqTuning(long centerHz)
{
    private long _centerHz = centerHz;

    public long CenterHz
    {
        get => Interlocked.Read(ref _centerHz);
        set => Interlocked.Exchange(ref _centerHz, value);
    }
}

/// <summary>The radios that can record IQ for classifying, and what they share.</summary>
public static class IqSources
{
    /// <summary>How long each capture lasts: long enough for a dozen P25 frames or 50 DMR bursts.</summary>
    public const double Seconds = 1.5;

    /// <summary>How far below the signal the radio is tuned.</summary>
    public const long TuneBelowHz = 250_000;

    public static long CenterFor(long targetHz) => targetHz - TuneBelowHz;

    /// <summary>Receives around one signal, tuned as for a capture (<see cref="TuneBelowHz"/> below it).</summary>
    public static IAsyncEnumerable<IqCapture> StreamAsync(this IIqSource source, long targetHz, SweepSettings gains, CancellationToken ct) =>
        source.StreamAsync(new IqTuning(CenterFor(targetHz)), gains, ct);

    /// <summary>A bounded queue of blocks between a radio's own thread and the listener; the oldest go if the listener falls behind.</summary>
    internal static Channel<IqCapture> Queue() =>
        Channel.CreateBounded<IqCapture>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    /// <summary>Reads <paramref name="queue"/> until it completes, failing if nothing comes for <paramref name="stall"/>.</summary>
    internal static async IAsyncEnumerable<IqCapture> Drain(ChannelReader<IqCapture> queue, string stallMessage, TimeSpan stall,
        [EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            bool more;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(stall);
                try
                {
                    more = await queue.WaitToReadAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException(stallMessage);
                }
            }
            if (!more) yield break;
            while (queue.TryRead(out var block)) yield return block;
        }
    }
}

/// <summary>A HackRF through libhackrf, at 2 MS/s.</summary>
public sealed class HackRfIqSource(string? serial = null, string? folder = null) : IIqSource
{
    private const uint Rate = 2_000_000;

    public string Name => "HackRF";

    public double SampleRate => Rate;

    public Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct) =>
        Task.Factory.StartNew(() => Capture(targetHz, gains, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private unsafe IqCapture Capture(long targetHz, SweepSettings gains, CancellationToken ct)
    {
        HackRfNative.Folder = folder;
        var count = (int)(Rate * IqSources.Seconds);
        var state = new CaptureState(2 * (count + (int)(Rate / 10)));
        var handle = GCHandle.Alloc(state);
        nint device = 0;
        var initialised = false;
        try
        {
            HackRfSweepSource.Guard(() =>
            {
                HackRfSweepSource.Check(HackRfNative.Init(), "Starting libhackrf");
                initialised = true;
                device = HackRfSweepSource.Open(serial);
                HackRfSweepSource.Check(HackRfNative.SetSampleRateManual(device, Rate, 1), "Setting the sample rate");
                HackRfSweepSource.Check(HackRfNative.SetBasebandFilterBandwidth(device, 1_750_000), "Setting the filter");
                HackRfSweepSource.Check(HackRfNative.SetVgaGain(device, (uint)(Math.Clamp(gains.VgaDb, 0, 62) / 2 * 2)), "Setting the VGA gain");
                HackRfSweepSource.Check(HackRfNative.SetLnaGain(device, (uint)(Math.Clamp(gains.LnaDb, 0, 40) / 8 * 8)), "Setting the LNA gain");
                HackRfSweepSource.Check(HackRfNative.SetAmpEnable(device, gains.Amp ? (byte)1 : (byte)0), "Setting the RF amplifier");
                HackRfSweepSource.Check(HackRfNative.SetFreq(device, (ulong)IqSources.CenterFor(targetHz)), $"Tuning to {targetHz / 1e6:0.#####} MHz");
                HackRfSweepSource.Check(HackRfNative.StartRx(device, &OnTransfer, GCHandle.ToIntPtr(handle)), "Starting to receive");
            });
            var deadline = Stopwatch.StartNew();
            while (!state.Full)
            {
                ct.ThrowIfCancellationRequested();
                if (deadline.Elapsed > TimeSpan.FromSeconds(IqSources.Seconds + 4))
                    throw new IOException("The HackRF stopped sending. Was it unplugged?");
                Thread.Sleep(20);
            }
        }
        finally
        {
            state.Stopping = true;
            if (device != 0)
            {
                HackRfNative.StopRx(device);
                HackRfNative.Close(device);
            }
            if (initialised) HackRfNative.Exit();
            handle.Free();
        }
        // Signed 8-bit I/Q pairs; the first tenth of a second (settling) is skipped.
        var skip = state.Bytes.Length - 2 * count;
        var i = new float[count];
        var q = new float[count];
        for (var k = 0; k < count; k++)
        {
            i[k] = (sbyte)state.Bytes[skip + 2 * k] / 128f;
            q[k] = (sbyte)state.Bytes[skip + 2 * k + 1] / 128f;
        }
        return new IqCapture(i, q, Rate, IqSources.CenterFor(targetHz));
    }

    public async IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, [EnumeratorCancellation] CancellationToken ct)
    {
        var queue = IqSources.Queue();
        var center = tuning.CenterHz;
        var state = new StreamState(queue.Writer, center);
        var handle = GCHandle.Alloc(state);
        nint device = 0;
        var initialised = false;
        try
        {
            unsafe
            {
                HackRfNative.Folder = folder;
                HackRfSweepSource.Guard(() =>
                {
                    HackRfSweepSource.Check(HackRfNative.Init(), "Starting libhackrf");
                    initialised = true;
                    device = HackRfSweepSource.Open(serial);
                    HackRfSweepSource.Check(HackRfNative.SetSampleRateManual(device, Rate, 1), "Setting the sample rate");
                    HackRfSweepSource.Check(HackRfNative.SetBasebandFilterBandwidth(device, 1_750_000), "Setting the filter");
                    HackRfSweepSource.Check(HackRfNative.SetVgaGain(device, (uint)(Math.Clamp(gains.VgaDb, 0, 62) / 2 * 2)), "Setting the VGA gain");
                    HackRfSweepSource.Check(HackRfNative.SetLnaGain(device, (uint)(Math.Clamp(gains.LnaDb, 0, 40) / 8 * 8)), "Setting the LNA gain");
                    HackRfSweepSource.Check(HackRfNative.SetAmpEnable(device, gains.Amp ? (byte)1 : (byte)0), "Setting the RF amplifier");
                    HackRfSweepSource.Check(HackRfNative.SetFreq(device, (ulong)center), $"Tuning to {center / 1e6:0.#####} MHz");
                    HackRfSweepSource.Check(HackRfNative.StartRx(device, &OnStreamTransfer, GCHandle.ToIntPtr(handle)), "Starting to receive");
                });
            }
            await foreach (var block in IqSources.Drain(queue.Reader, "The HackRF stopped sending. Was it unplugged?", TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            {
                if (tuning.CenterHz is var wanted && wanted != center)
                {
                    // Retune while receiving; the transfers already under way are dropped.
                    center = wanted;
                    state.Skip = 2;
                    state.CenterHz = center;
                    HackRfSweepSource.Check(HackRfNative.SetFreq(device, (ulong)center), $"Tuning to {center / 1e6:0.#####} MHz");
                    continue;
                }
                if (block.CenterHz == center) yield return block;
            }
        }
        finally
        {
            state.Stopping = true;
            if (device != 0)
            {
                HackRfNative.StopRx(device);
                HackRfNative.Close(device);
            }
            if (initialised) HackRfNative.Exit();
            handle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnStreamTransfer(HackRfTransfer* transfer)
    {
        try
        {
            if (GCHandle.FromIntPtr(transfer->RxContext).Target is not StreamState state || state.Stopping) return -1;
            if (state.Skip > 0)
            {
                state.Skip--;
                return 0;
            }
            var bytes = new ReadOnlySpan<byte>(transfer->Buffer, transfer->ValidLength);
            var n = bytes.Length / 2;
            var i = new float[n];
            var q = new float[n];
            for (var k = 0; k < n; k++)
            {
                i[k] = (sbyte)bytes[2 * k] / 128f;
                q[k] = (sbyte)bytes[2 * k + 1] / 128f;
            }
            state.Writer.TryWrite(new IqCapture(i, q, Rate, state.CenterHz));
            return 0;
        }
        catch
        {
            return -1;
        }
    }

    private sealed class StreamState(ChannelWriter<IqCapture> writer, long centerHz)
    {
        private long _centerHz = centerHz;
        public ChannelWriter<IqCapture> Writer { get; } = writer;
        public long CenterHz { get => Interlocked.Read(ref _centerHz); set => Interlocked.Exchange(ref _centerHz, value); }
        public volatile int Skip;
        public volatile bool Stopping;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnTransfer(HackRfTransfer* transfer)
    {
        try
        {
            if (GCHandle.FromIntPtr(transfer->RxContext).Target is not CaptureState state || state.Stopping) return -1;
            var take = Math.Min(transfer->ValidLength, state.Bytes.Length - state.Filled);
            new ReadOnlySpan<byte>(transfer->Buffer, take).CopyTo(state.Bytes.AsSpan(state.Filled));
            state.Filled += take;
            return state.Full ? -1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    private sealed class CaptureState(int bytes)
    {
        public byte[] Bytes { get; } = new byte[bytes];
        public int Filled;
        public volatile bool Stopping;
        public bool Full => Volatile.Read(ref Filled) >= Bytes.Length;
    }
}

/// <summary>A bladeRF through libbladeRF, at 1 MS/s.</summary>
public sealed class BladeRfIqSource(string? serial = null, string? folder = null) : IIqSource
{
    private const uint Rate = 1_000_000;

    public string Name => "bladeRF";

    public double SampleRate => Rate;

    public Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct) =>
        Task.Factory.StartNew(() =>
        {
            SdrNative.Folder = folder;
            IqCapture? capture = null;
            BladeRfSweepSource.Guard(() =>
            {
                using var radio = NativeBladeRf.Open(serial);
                var center = IqSources.CenterFor(targetHz);
                var (i, q) = radio.Capture(center, Rate, (int)(Rate * IqSources.Seconds), gains.LnaDb, ct);
                capture = new IqCapture(i, q, Rate, center);
            });
            return capture!;
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public async IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, [EnumeratorCancellation] CancellationToken ct)
    {
        var queue = IqSources.Queue();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var receiver = Task.Factory.StartNew(() =>
        {
            try
            {
                SdrNative.Folder = folder;
                BladeRfSweepSource.Guard(() =>
                {
                    using var radio = NativeBladeRf.Open(serial);
                    radio.Receive(tuning.CenterHz, Rate, gains.LnaDb, (i, q, center) => queue.Writer.TryWrite(new IqCapture(i, q, Rate, center)) | true, stop.Token,
                        () => tuning.CenterHz);
                });
                queue.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                queue.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                queue.Writer.TryComplete(ex);
            }
        }, stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await foreach (var block in IqSources.Drain(queue.Reader, "The bladeRF stopped sending. Was it unplugged?", TimeSpan.FromSeconds(4), ct).ConfigureAwait(false))
                if (block.CenterHz == tuning.CenterHz) yield return block;
        }
        finally
        {
            stop.Cancel();
            try { await receiver.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
}

/// <summary>Runs hackrf_transfer (HackRF tools) or rtl_sdr (rtl-sdr tools) to record to a temporary file.</summary>
public sealed class ToolIqSource(SweepTool tool, string? folder = null) : IIqSource
{
    public string Name => tool == SweepTool.HackrfSweep ? "HackRF (hackrf_transfer)" : "RTL-SDR (rtl_sdr)";

    private uint Rate => tool == SweepTool.HackrfSweep ? 2_000_000u : 1_024_000u;

    public double SampleRate => Rate;

    public static string ExeName(SweepTool tool) => tool == SweepTool.HackrfSweep ? "hackrf_transfer.exe" : "rtl_sdr.exe";

    /// <summary>
    /// The program's arguments for a capture of <paramref name="samples"/> samples into <paramref name="file"/>;
    /// with no count and "-" as the file, it receives to its standard output until stopped.
    /// </summary>
    public static string Arguments(SweepTool tool, long centerHz, uint rate, int? samples, SweepSettings g, string file)
    {
        var target = file == "-" ? "-" : $"\"{file}\"";
        var count = samples is { } n ? string.Create(CultureInfo.InvariantCulture, $" -n {n}") : "";
        return tool == SweepTool.HackrfSweep
            ? string.Create(CultureInfo.InvariantCulture, $"-r {target} -f {centerHz} -s {rate}{count} -l {Math.Clamp(g.LnaDb / 8 * 8, 0, 40)} -g {Math.Clamp(g.VgaDb / 2 * 2, 0, 62)} -a {(g.Amp ? 1 : 0)}")
            : string.Create(CultureInfo.InvariantCulture, $"-f {centerHz} -s {rate}{count} -g {Math.Clamp(g.LnaDb, 0, 50)}{(g.Ppm != 0 ? $" -p {g.Ppm}" : "")} {target}");
    }

    private string FindExe() =>
        SdrSoftware.Folders(folder).Select(d => Path.Combine(d, ExeName(tool))).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"{ExeName(tool)} was not found. It comes with the {(tool == SweepTool.HackrfSweep ? "HackRF tools" : "rtl-sdr tools")}; install them or set the folder that holds it.");

    public async Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct)
    {
        if (tool is not (SweepTool.HackrfSweep or SweepTool.RtlPower)) throw new IOException("Classifying needs a HackRF, bladeRF or RTL-SDR.");
        var exe = FindExe();
        var rate = Rate;
        var count = (int)(rate * IqSources.Seconds);
        var skip = (int)(rate / 10);
        var center = IqSources.CenterFor(targetHz);
        var file = Path.Combine(Path.GetTempPath(), $"smc-iq-{Environment.ProcessId}-{Guid.NewGuid():N}.bin");
        try
        {
            var psi = new ProcessStartInfo(exe, Arguments(tool, center, rate, count + skip, gains, file))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi) ?? throw new IOException($"{ExeName(tool)} didn't start.");
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            _ = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(IqSources.Seconds + 10));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await ToolProcess.StopAsync(process).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                throw new IOException($"{ExeName(tool)} didn't finish. Is the SDR plugged in and free?");
            }
            var bytes = File.Exists(file) ? await File.ReadAllBytesAsync(file, CancellationToken.None).ConfigureAwait(false) : [];
            if (bytes.Length < 2 * (skip + 4096))
            {
                var last = (await errors.ConfigureAwait(false)).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
                throw new IOException($"{ExeName(tool)} recorded nothing (exit code {process.ExitCode}){(last is null ? "" : $": {last}")}. Is the SDR plugged in and free?");
            }
            var n = Math.Min(count, bytes.Length / 2 - skip);
            var i = new float[n];
            var q = new float[n];
            for (var k = 0; k < n; k++)
            {
                var a = bytes[2 * (skip + k)];
                var b = bytes[2 * (skip + k) + 1];
                if (tool == SweepTool.HackrfSweep)
                {
                    i[k] = (sbyte)a / 128f;
                    q[k] = (sbyte)b / 128f;
                }
                else
                {
                    i[k] = (a - 127.5f) / 127.5f;
                    q[k] = (b - 127.5f) / 127.5f;
                }
            }
            return new IqCapture(i, q, rate, center);
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The tools can't retune while running, so a new frequency restarts the program.</summary>
    public async IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, [EnumeratorCancellation] CancellationToken ct)
    {
        if (tool is not (SweepTool.HackrfSweep or SweepTool.RtlPower)) throw new IOException("Listening needs a HackRF, bladeRF or RTL-SDR.");
        var exe = FindExe();
        var rate = Rate;
        var buffer = new byte[65536];
        while (true)
        {
            var center = tuning.CenterHz;
            var psi = new ProcessStartInfo(exe, Arguments(tool, center, rate, null, gains, "-"))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(psi) ?? throw new IOException($"{ExeName(tool)} didn't start.");
            var errors = new System.Text.StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) lock (errors) errors.AppendLine(line); };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.BaseStream;
            var skip = (long)(rate / 10) * 2;
            int? carry = null;
            try
            {
                while (tuning.CenterHz == center)
                {
                    var read = output.ReadAsync(buffer, ct).AsTask();
                    var first = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3), ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (first != read) throw new IOException($"{ExeName(tool)} stopped sending. Is the SDR plugged in and free?");
                    var got = await read.ConfigureAwait(false);
                    if (got == 0)
                    {
                        string last;
                        lock (errors) last = errors.ToString().Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
                        throw new IOException($"{ExeName(tool)} stopped{(last.Length == 0 ? "" : $": {last}")}. Is the SDR plugged in and free?");
                    }
                    var start = 0;
                    if (skip > 0)
                    {
                        var drop = (int)Math.Min(skip, got);
                        skip -= drop;
                        start = drop;
                    }
                    if (start >= got) continue;
                    // Samples are byte pairs, and a read can end halfway through one: the odd byte waits for the next.
                    var bytes = new List<byte>(got - start + 1);
                    if (carry is { } c) bytes.Add((byte)c);
                    for (var k = start; k < got; k++) bytes.Add(buffer[k]);
                    carry = bytes.Count % 2 == 1 ? bytes[^1] : null;
                    var pairs = bytes.Count / 2;
                    if (pairs == 0) continue;
                    var i = new float[pairs];
                    var q = new float[pairs];
                    for (var k = 0; k < pairs; k++)
                    {
                        var a = bytes[2 * k];
                        var b = bytes[2 * k + 1];
                        if (tool == SweepTool.HackrfSweep)
                        {
                            i[k] = (sbyte)a / 128f;
                            q[k] = (sbyte)b / 128f;
                        }
                        else
                        {
                            i[k] = (a - 127.5f) / 127.5f;
                            q[k] = (b - 127.5f) / 127.5f;
                        }
                    }
                    yield return new IqCapture(i, q, rate, center);
                }
            }
            finally
            {
                // Wait for it to let go of the SDR: on a retune the same program opens it again straight away.
                await ToolProcess.StopAsync(process).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// Made-up captures that match <see cref="SimulatedSpectrumSource"/>: the trunked systems' control channels are P25
/// with a NAC made from the system's name, the call on the air is P25 voice, AM or FM (with the channel's tone) as
/// the simulator says, the broadcast stations are wide FM, the birdie is a bare carrier, and anything else is noise.
/// </summary>
public sealed class SimulatedIqSource(SimulatedScanner scanner, SweepSettings? sweep = null) : IIqSource
{
    private const double Rate = 1_000_000;
    private int _seed;

    public string Name => "Simulated SDR";

    /// <summary>The NAC the simulated system's control channel carries.</summary>
    public static int NacFor(SimSystem system) => system.Name.Aggregate(0x100, (h, c) => (h * 31 + c) & 0xFFF) | 0x100;

    public Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct)
    {
        var signal = SignalAt(targetHz);
        var seed = Interlocked.Increment(ref _seed);
        return Task.Run(() => SyntheticIq.Make(signal, targetHz, Rate, IqSources.Seconds, IqSources.CenterFor(targetHz), seed), ct);
    }

    public double SampleRate => Rate;

    /// <summary>
    /// Made-up IQ in real time: a quarter second at a time, with every simulated signal within the tuned stretch
    /// (looked up again each time, so calls come and go), handed out in 50 ms blocks at the pace a radio would send them.
    /// </summary>
    public async IAsyncEnumerable<IqCapture> StreamAsync(IqTuning tuning, SweepSettings gains, [EnumeratorCancellation] CancellationToken ct)
    {
        const double Chunk = 0.25;
        const int Blocks = 5;
        var clock = Stopwatch.StartNew();
        var sent = 0.0;
        while (true)
        {
            var center = tuning.CenterHz;
            var signals = SignalsNear(center, 0.45 * Rate);
            var seed = Interlocked.Increment(ref _seed);
            var chunk = await Task.Run(() => SyntheticIq.MakeMany(signals, center, Rate, Chunk, seed), ct).ConfigureAwait(false);
            var per = chunk.Length / Blocks;
            for (var b = 0; b < Blocks && tuning.CenterHz == center; b++)
            {
                var wait = TimeSpan.FromSeconds(sent) - clock.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                yield return new IqCapture(chunk.I.AsSpan(b * per, per).ToArray(), chunk.Q.AsSpan(b * per, per).ToArray(), chunk.SampleRate, chunk.CenterHz);
                sent += per / Rate;
            }
        }
    }

    /// <summary>The simulated signals within <paramref name="halfSpanHz"/> of <paramref name="centerHz"/>, now.</summary>
    public IReadOnlyList<(long Hz, SyntheticSignal Signal)> SignalsNear(long centerHz, double halfSpanHz)
    {
        var places = new List<long>();
        places.AddRange(scanner.Lists.Where(l => l.Monitor).SelectMany(l => l.Systems).Where(x => x.IsTrunked).Select(x => x.SiteFrequencyHz));
        if (SimulatedSpectrumSource.ActiveSignal(scanner.OnAir()) is { } active) places.Add(active.Hz);
        places.AddRange(SimulatedSpectrumSource.BroadcastHz);
        if (sweep is not null) places.Add(SimulatedSpectrumSource.BirdieHz(sweep));
        return places.Distinct()
            .Where(hz => Math.Abs(hz - centerHz) <= halfSpanHz)
            .Select(hz => (hz, SignalAt(hz)))
            .Where(x => x.Item2.Kind != SyntheticKind.Noise)
            .ToList();
    }

    /// <summary>What the simulator has on <paramref name="hz"/> now.</summary>
    public SyntheticSignal SignalAt(long hz)
    {
        static bool Near(long a, long b, long within = 5_000) => Math.Abs(a - b) <= within;
        var systems = scanner.Lists.Where(l => l.Monitor).SelectMany(l => l.Systems).Where(x => x.IsTrunked).ToList();
        if (systems.FirstOrDefault(x => Near(x.SiteFrequencyHz, hz)) is { } control)
            return new SyntheticSignal(SyntheticKind.P25, OffsetHz: 600, SnrDb: 32, Nac: NacFor(control), Duid: 7);
        var now = scanner.OnAir();
        if (SimulatedSpectrumSource.ActiveSignal(now) is { } active && Near(active.Hz, hz, (long)Math.Max(5_000, active.WidthHz / 2)))
        {
            var channel = now.Channel;
            if (channel.Modulation == "WFM") return new SyntheticSignal(SyntheticKind.WideFm, SnrDb: 40);
            if (channel.Modulation == "AM") return new SyntheticSignal(SyntheticKind.Am, SnrDb: 26);
            if (channel.IsTalkgroup || channel.Digital) return new SyntheticSignal(SyntheticKind.P25, OffsetHz: 600, SnrDb: 26, Nac: NacFor(now.System), Duid: 5);
            var tone = SubAudio.Parse(channel.Tone) is { Kind: SubAudioKind.Ctcss } t ? t.Hz : 0;
            return new SyntheticSignal(SyntheticKind.FmVoice, OffsetHz: 600, SnrDb: 26, CtcssHz: tone);
        }
        if (SimulatedSpectrumSource.BroadcastHz.Any(b => Near(b, hz, 90_000))) return new SyntheticSignal(SyntheticKind.WideFm, SnrDb: 45);
        if (sweep is not null && Near(SimulatedSpectrumSource.BirdieHz(sweep), hz, 2_000)) return new SyntheticSignal(SyntheticKind.Carrier, SnrDb: 22);
        return new SyntheticSignal(SyntheticKind.Noise);
    }
}
