using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

namespace ScannerMaster.Sdr.HackRf;

/// <summary>A connected HackRF, as listed by libhackrf.</summary>
public sealed record HackRfDeviceInfo(string Serial, string Board)
{
    /// <summary>The serial number's significant digits (libhackrf pads it with zeros to 32).</summary>
    public string ShortSerial => Serial.TrimStart('0') is { Length: > 0 } s ? s : Serial;

    public override string ToString() => $"{Board} {ShortSerial}";
}

/// <summary>
/// Sweeps with a HackRF through libhackrf's sweep mode (no hackrf_sweep.exe needed): the firmware
/// retunes in 20 MHz steps and sends sample blocks, which <see cref="HackRfSweepDecoder"/> turns into
/// rows exactly as hackrf_sweep would. Needs firmware with USB API 1.04 or later. Receive only; the RF
/// amplifier is off unless asked for. If the HackRF is unplugged or stops sending, the read ends with
/// an error instead of hanging.
/// </summary>
public sealed class HackRfSweepSource(string? serial = null, string? folder = null) : ISpectrumSource
{
    private const ushort MinUsbApi = 0x0104;
    private const uint FilterBandwidth = 15_000_000;

    public string Name => "HackRF (libhackrf)";

    /// <summary>How long without data before the HackRF counts as gone.</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public static string MissingLibraryAdvice =>
        "libhackrf (hackrf.dll) was not found. Install the HackRF tools, PothosSDR or radioconda, or set the folder that holds hackrf.dll.";

    /// <summary>The HackRFs plugged in now. Throws <see cref="FileNotFoundException"/> if libhackrf isn't installed.</summary>
    public static unsafe IReadOnlyList<HackRfDeviceInfo> ListDevices(string? folder = null)
    {
        HackRfNative.Folder = folder;
        var result = new List<HackRfDeviceInfo>();
        Guard(() =>
        {
            Check(HackRfNative.Init(), "Starting libhackrf");
            try
            {
                var list = HackRfNative.DeviceList();
                if (list is null) return;
                try
                {
                    for (var i = 0; i < list->DeviceCount; i++)
                    {
                        var serialText = list->SerialNumbers[i] is null ? "" : Marshal.PtrToStringAnsi((nint)list->SerialNumbers[i]) ?? "";
                        var board = Marshal.PtrToStringAnsi(HackRfNative.UsbBoardIdName(list->UsbBoardIds[i])) ?? "HackRF";
                        result.Add(new HackRfDeviceInfo(serialText, board));
                    }
                }
                finally
                {
                    HackRfNative.DeviceListFree(list);
                }
            }
            finally
            {
                HackRfNative.Exit();
            }
        });
        return result;
    }

    public async IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, [EnumeratorCancellation] CancellationToken ct)
    {
        HackRfNative.Folder = folder;
        var range = HackRfSweepDecoder.PlanRange(settings.StartHz, settings.StopHz);
        var state = new SweepState(new HackRfSweepDecoder(settings.BinHz, range[0]),
            Channel.CreateBounded<SpectrumRow>(new BoundedChannelOptions(8192) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true }));
        var handle = GCHandle.Alloc(state);
        nint device = 0;
        var initialised = false;
        try
        {
            Guard(() =>
            {
                Check(HackRfNative.Init(), "Starting libhackrf");
                initialised = true;
                device = Open(serial);
                Configure(device, settings, range, GCHandle.ToIntPtr(handle));
            });
            using var watchdog = new CancellationTokenSource();
            var watching = WatchAsync(device, state, watchdog.Token);
            try
            {
                await foreach (var row in state.Rows.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return row;
            }
            finally
            {
                watchdog.Cancel();
                await watching.ConfigureAwait(false);
            }
        }
        finally
        {
            state.Stopping = true;
            if (device != 0)
            {
                HackRfNative.StopRx(device);
                HackRfNative.Close(device);   // joins libhackrf's transfer thread, so no callback runs after this
            }
            if (initialised) HackRfNative.Exit();
            handle.Free();
        }
    }

    internal static unsafe nint Open(string? serial)
    {
        int result;
        nint device;
        if (string.IsNullOrWhiteSpace(serial))
        {
            result = HackRfNative.OpenBySerial(null, out device);
        }
        else
        {
            var bytes = Encoding.ASCII.GetBytes(serial.Trim() + "\0");
            fixed (byte* p = bytes) result = HackRfNative.OpenBySerial(p, out device);
        }
        if (result == HackRfNative.ErrorNotFound)
            throw new IOException(string.IsNullOrWhiteSpace(serial)
                ? "No HackRF found. Plug it in and check its USB driver is installed (WinUSB, for example with Zadig)."
                : $"The HackRF with serial number {serial} was not found. Is it plugged in?");
        if (result == HackRfNative.ErrorBusy || result == HackRfNative.ErrorLibusb)
            throw new IOException($"Could not open the HackRF ({HackRfNative.ErrorText(result)}). Is another program using it, and is its USB driver installed?");
        Check(result, "Opening the HackRF");
        if (HackRfNative.UsbApiVersionRead(device, out var api) == HackRfNative.Success && api < MinUsbApi)
        {
            HackRfNative.Close(device);
            throw new IOException($"The HackRF's firmware is too old for sweeping (USB API {api >> 8}.{api & 0xFF:00}; 1.04 or later is needed). Update it with hackrf_spiflash.");
        }
        return device;
    }

    private static unsafe void Configure(nint device, SweepSettings s, ushort[] range, nint context)
    {
        Check(HackRfNative.SetSampleRateManual(device, HackRfSweepDecoder.SampleRate, 1), "Setting the sample rate");
        Check(HackRfNative.SetBasebandFilterBandwidth(device, FilterBandwidth), "Setting the filter");
        Check(HackRfNative.SetVgaGain(device, (uint)(Math.Clamp(s.VgaDb, 0, 62) / 2 * 2)), "Setting the VGA gain");
        Check(HackRfNative.SetLnaGain(device, (uint)(Math.Clamp(s.LnaDb, 0, 40) / 8 * 8)), "Setting the LNA gain");
        fixed (ushort* r = range)
            Check(HackRfNative.InitSweep(device, r, 1, HackRfSweepDecoder.BytesPerBlock, HackRfSweepDecoder.TuneStepMHz * 1_000_000u,
                HackRfSweepDecoder.OffsetHz, HackRfNative.SweepInterleaved), "Setting up the sweep");
        Check(HackRfNative.StartRxSweep(device, &OnTransfer, context), "Starting the sweep");
        // Set either way, so an amp left on by another program is turned off.
        Check(HackRfNative.SetAmpEnable(device, s.Amp ? (byte)1 : (byte)0), "Setting the RF amplifier");
    }

    /// <summary>Ends the read with an error when the HackRF stops streaming (unplugged) or sends nothing for a while.</summary>
    private static async Task WatchAsync(nint device, SweepState state, CancellationToken ct)
    {
        var lastBytes = 0L;
        var lastChange = DateTime.UtcNow;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                if (state.Failure is { } failure)
                {
                    state.Rows.Writer.TryComplete(new IOException($"Decoding the HackRF's data failed: {failure.Message}", failure));
                    return;
                }
                var streaming = HackRfNative.IsStreaming(device);
                if (streaming != HackRfNative.True)
                {
                    state.Rows.Writer.TryComplete(new IOException($"The HackRF stopped sending ({HackRfNative.ErrorText(streaming)}). Was it unplugged?"));
                    return;
                }
                var bytes = Interlocked.Read(ref state.Bytes);
                if (bytes != lastBytes)
                {
                    lastBytes = bytes;
                    lastChange = DateTime.UtcNow;
                }
                else if (DateTime.UtcNow - lastChange > StallTimeout)
                {
                    state.Rows.Writer.TryComplete(new IOException($"No data from the HackRF for {StallTimeout.TotalSeconds:0} seconds. Was it unplugged?"));
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int OnTransfer(HackRfTransfer* transfer)
    {
        try
        {
            if (GCHandle.FromIntPtr(transfer->RxContext).Target is not SweepState state || state.Stopping) return 0;
            Interlocked.Add(ref state.Bytes, transfer->ValidLength);
            var rows = state.Decoder.Decode(new ReadOnlySpan<byte>(transfer->Buffer, transfer->ValidLength), DateTime.Now);
            foreach (var row in rows) state.Rows.Writer.TryWrite(row);
            return 0;
        }
        catch (Exception ex)
        {
            // Never let an exception cross into native code; the watchdog reports it.
            if (GCHandle.FromIntPtr(transfer->RxContext).Target is SweepState state) state.Failure ??= ex;
            return -1;
        }
    }

    private sealed class SweepState(HackRfSweepDecoder decoder, Channel<SpectrumRow> rows)
    {
        public HackRfSweepDecoder Decoder { get; } = decoder;
        public Channel<SpectrumRow> Rows { get; } = rows;
        public long Bytes;
        public volatile bool Stopping;
        public Exception? Failure;
    }

    internal static void Check(int result, string what)
    {
        if (result != HackRfNative.Success) throw new IOException($"{what} failed: {HackRfNative.ErrorText(result)} ({result}).");
    }

    /// <summary>Turns a missing or outdated libhackrf into a message the user can act on.</summary>
    internal static void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (DllNotFoundException ex)
        {
            throw new FileNotFoundException(MissingLibraryAdvice, "hackrf.dll", ex);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new IOException($"The installed libhackrf is too old ({ex.Message}). Install a current HackRF release.", ex);
        }
        catch (BadImageFormatException ex)
        {
            throw new IOException($"hackrf.dll{(HackRfNative.LoadedFrom is { } p ? $" ({p})" : "")} is not a 64-bit Windows DLL. Install the 64-bit HackRF tools.", ex);
        }
    }
}
