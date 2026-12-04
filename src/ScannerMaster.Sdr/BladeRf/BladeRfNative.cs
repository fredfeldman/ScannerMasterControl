using System.Runtime.InteropServices;

namespace ScannerMaster.Sdr.BladeRf;

/// <summary>libbladeRF's struct bladerf_devinfo.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct BladeRfDevInfo
{
    public int Backend;
    public fixed byte Serial[33];
    public byte UsbBus;
    public byte UsbAddr;
    public uint Instance;
    public fixed byte Manufacturer[33];
    public fixed byte Product[33];
}

/// <summary>libbladeRF's struct bladerf_range.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BladeRfRange
{
    public long Min;
    public long Max;
    public long Step;
    public float Scale;
}

/// <summary>libbladeRF's struct bladerf_quick_tune (a 12-byte union; held opaque, with room to spare).</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct BladeRfQuickTune
{
    private readonly long _a;
    private readonly long _b;
}

/// <summary>libbladeRF's struct bladerf_metadata.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct BladeRfMetadata
{
    public ulong Timestamp;
    public uint Flags;
    public uint Status;
    public uint ActualCount;
    public fixed byte Reserved[32];
}

/// <summary>
/// The libbladeRF functions the signal finder uses (LGPL-2.1, loaded at run time from the user's bladeRF,
/// PothosSDR or radioconda install). <b>Receive only:</b> only the RX channel is ever passed, no transmit
/// function is declared, and a unit test fails if one is added.
/// </summary>
internal static unsafe class BladeRfNative
{
    private const string Lib = "bladeRF";

    public const int Rx0 = 0;                 // BLADERF_CHANNEL_RX(0)
    public const int DirectionRx = 0;         // BLADERF_RX
    public const int LayoutRxX1 = 0;          // BLADERF_RX_X1
    public const int FormatSc16Q11 = 0;       // BLADERF_FORMAT_SC16_Q11
    public const int FormatSc16Q11Meta = 2;   // BLADERF_FORMAT_SC16_Q11_META
    public const int GainModeManual = 1;      // BLADERF_GAIN_MGC
    public const uint StatusOverrun = 1;      // BLADERF_META_STATUS_OVERRUN

    public const int ErrTimeout = -6;
    public const int ErrNoDevice = -7;
    public const int ErrUpdateFpga = -12;
    public const int ErrUpdateFirmware = -13;
    public const int ErrTimePast = -14;
    public const int ErrQueueFull = -15;
    public const int ErrPermission = -17;
    public const int ErrNotInit = -19;

    static BladeRfNative() => SdrNative.EnsureResolver();

    public static string? LoadedFrom => SdrNative.LoadedFrom(Lib);

    [DllImport(Lib, EntryPoint = "bladerf_get_device_list", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetDeviceList(out BladeRfDevInfo* devices);

    [DllImport(Lib, EntryPoint = "bladerf_free_device_list", CallingConvention = CallingConvention.Cdecl)]
    public static extern void FreeDeviceList(BladeRfDevInfo* devices);

    [DllImport(Lib, EntryPoint = "bladerf_open", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Open(out nint device, byte* identifier);

    [DllImport(Lib, EntryPoint = "bladerf_close", CallingConvention = CallingConvention.Cdecl)]
    public static extern void Close(nint device);

    [DllImport(Lib, EntryPoint = "bladerf_get_board_name", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint GetBoardName(nint device);

    [DllImport(Lib, EntryPoint = "bladerf_is_fpga_configured", CallingConvention = CallingConvention.Cdecl)]
    public static extern int IsFpgaConfigured(nint device);

    [DllImport(Lib, EntryPoint = "bladerf_get_frequency_range", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetFrequencyRange(nint device, int channel, out BladeRfRange* range);

    [DllImport(Lib, EntryPoint = "bladerf_set_sample_rate", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetSampleRate(nint device, int channel, uint rate, out uint actual);

    [DllImport(Lib, EntryPoint = "bladerf_set_bandwidth", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetBandwidth(nint device, int channel, uint bandwidth, out uint actual);

    [DllImport(Lib, EntryPoint = "bladerf_set_gain_mode", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetGainMode(nint device, int channel, int mode);

    [DllImport(Lib, EntryPoint = "bladerf_set_gain", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetGain(nint device, int channel, int gain);

    [DllImport(Lib, EntryPoint = "bladerf_set_frequency", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetFrequency(nint device, int channel, ulong frequency);

    [DllImport(Lib, EntryPoint = "bladerf_get_quick_tune", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetQuickTune(nint device, int channel, BladeRfQuickTune* quickTune);

    [DllImport(Lib, EntryPoint = "bladerf_schedule_retune", CallingConvention = CallingConvention.Cdecl)]
    public static extern int ScheduleRetune(nint device, int channel, ulong timestamp, ulong frequency, BladeRfQuickTune* quickTune);

    [DllImport(Lib, EntryPoint = "bladerf_sync_config", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SyncConfig(nint device, int layout, int format, uint numBuffers, uint bufferSize, uint numTransfers, uint streamTimeoutMs);

    [DllImport(Lib, EntryPoint = "bladerf_enable_module", CallingConvention = CallingConvention.Cdecl)]
    public static extern int EnableModule(nint device, int channel, [MarshalAs(UnmanagedType.U1)] bool enable);

    [DllImport(Lib, EntryPoint = "bladerf_sync_rx", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SyncRx(nint device, short* samples, uint numSamples, BladeRfMetadata* metadata, uint timeoutMs);

    [DllImport(Lib, EntryPoint = "bladerf_get_timestamp", CallingConvention = CallingConvention.Cdecl)]
    public static extern int GetTimestamp(nint device, int direction, out ulong timestamp);

    [DllImport(Lib, EntryPoint = "bladerf_strerror", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint StrError(int error);

    public static string ErrorText(int code)
    {
        try
        {
            return Marshal.PtrToStringAnsi(StrError(code)) ?? code.ToString();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return code.ToString();
        }
    }
}
