using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
}

/// <summary>The radios that can record IQ for classifying, and what they share.</summary>
public static class IqSources
{
    /// <summary>How long each capture lasts: long enough for a dozen P25 frames or 50 DMR bursts.</summary>
    public const double Seconds = 1.5;

    /// <summary>How far below the signal the radio is tuned.</summary>
    public const long TuneBelowHz = 250_000;

    public static long CenterFor(long targetHz) => targetHz - TuneBelowHz;
}

/// <summary>A HackRF through libhackrf, at 2 MS/s.</summary>
public sealed class HackRfIqSource(string? serial = null, string? folder = null) : IIqSource
{
    private const uint Rate = 2_000_000;

    public string Name => "HackRF";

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
}

/// <summary>Runs hackrf_transfer (HackRF tools) or rtl_sdr (rtl-sdr tools) to record to a temporary file.</summary>
public sealed class ToolIqSource(SweepTool tool, string? folder = null) : IIqSource
{
    public string Name => tool == SweepTool.HackrfSweep ? "HackRF (hackrf_transfer)" : "RTL-SDR (rtl_sdr)";

    private uint Rate => tool == SweepTool.HackrfSweep ? 2_000_000u : 1_024_000u;

    public static string ExeName(SweepTool tool) => tool == SweepTool.HackrfSweep ? "hackrf_transfer.exe" : "rtl_sdr.exe";

    /// <summary>The program's arguments for a capture of <paramref name="samples"/> samples into <paramref name="file"/>.</summary>
    public static string Arguments(SweepTool tool, long centerHz, uint rate, int samples, SweepSettings g, string file) =>
        tool == SweepTool.HackrfSweep
            ? string.Create(CultureInfo.InvariantCulture, $"-r \"{file}\" -f {centerHz} -s {rate} -n {samples} -l {Math.Clamp(g.LnaDb / 8 * 8, 0, 40)} -g {Math.Clamp(g.VgaDb / 2 * 2, 0, 62)} -a {(g.Amp ? 1 : 0)}")
            : string.Create(CultureInfo.InvariantCulture, $"-f {centerHz} -s {rate} -n {samples} -g {Math.Clamp(g.LnaDb, 0, 50)} \"{file}\"");

    public async Task<IqCapture> CaptureAsync(long targetHz, SweepSettings gains, CancellationToken ct)
    {
        if (tool is not (SweepTool.HackrfSweep or SweepTool.RtlPower)) throw new IOException("Classifying needs a HackRF, bladeRF or RTL-SDR.");
        var exe = SdrSoftware.Folders(folder).Select(d => Path.Combine(d, ExeName(tool))).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException($"{ExeName(tool)} was not found. It comes with the {(tool == SweepTool.HackrfSweep ? "HackRF tools" : "rtl-sdr tools")}; install them or set the folder that holds it.");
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
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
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
