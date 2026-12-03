using System.Reflection;
using System.Runtime.InteropServices;

namespace ScannerMaster.Sdr.HackRf;

/// <summary>libhackrf's transfer record (hackrf.h, hackrf_transfer).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HackRfTransfer
{
    public nint Device;
    public byte* Buffer;
    public int BufferLength;
    public int ValidLength;
    public nint RxContext;
    public nint UnusedContext;   // the TX context; never used here
}

/// <summary>libhackrf's device list (hackrf.h, struct hackrf_device_list).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HackRfDeviceList
{
    public byte** SerialNumbers;
    public int* UsbBoardIds;
    public int* UsbDeviceIndex;
    public int DeviceCount;
    public nint UsbDevices;
    public int UsbDeviceCount;
}

/// <summary>
/// The libhackrf functions the signal finder uses (BSD-licensed, loaded at run time from the user's
/// HackRF, PothosSDR or radioconda install). <b>Receive only:</b> no transmit function is declared, and
/// a unit test fails if one is added.
/// </summary>
internal static unsafe class HackRfNative
{
    private const string Lib = "hackrf";

    public const int Success = 0;
    public const int True = 1;
    public const int ErrorNotFound = -5;
    public const int ErrorBusy = -6;
    public const int ErrorLibusb = -1000;
    public const int ErrorUsbApiVersion = -1005;
    public const int SweepInterleaved = 1;

    /// <summary>Folder the user chose for SDR software; read when the DLL is first loaded.</summary>
    public static string? Folder { get; set; }

    /// <summary>Where hackrf.dll was loaded from (null until loaded, or if the system found it).</summary>
    public static string? LoadedFrom { get; private set; }

    static HackRfNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(HackRfNative).Assembly, Resolve);
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return 0;
        foreach (var dir in SdrSoftware.Folders(Folder))
            foreach (var file in new[] { "hackrf.dll", "libhackrf.dll", "libhackrf.so.0", "libhackrf.dylib" })
            {
                var full = Path.Combine(dir, file);
                // An absolute path is loaded with the DLL's own folder searched first for its dependencies (libusb, pthreads).
                if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle))
                {
                    LoadedFrom = full;
                    return handle;
                }
            }
        return 0;   // fall back to the normal search
    }

    [DllImport(Lib, EntryPoint = "hackrf_init", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Init();

    [DllImport(Lib, EntryPoint = "hackrf_exit", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Exit();

    [DllImport(Lib, EntryPoint = "hackrf_device_list", CallingConvention = CallingConvention.Cdecl)]
    public static extern HackRfDeviceList* DeviceList();

    [DllImport(Lib, EntryPoint = "hackrf_device_list_free", CallingConvention = CallingConvention.Cdecl)]
    public static extern void DeviceListFree(HackRfDeviceList* list);

    [DllImport(Lib, EntryPoint = "hackrf_open_by_serial", CallingConvention = CallingConvention.Cdecl)]
    public static extern int OpenBySerial(byte* serial, out nint device);

    [DllImport(Lib, EntryPoint = "hackrf_close", CallingConvention = CallingConvention.Cdecl)]
    public static extern int Close(nint device);

    [DllImport(Lib, EntryPoint = "hackrf_usb_api_version_read", CallingConvention = CallingConvention.Cdecl)]
    public static extern int UsbApiVersionRead(nint device, out ushort version);

    [DllImport(Lib, EntryPoint = "hackrf_usb_board_id_name", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint UsbBoardIdName(int id);

    [DllImport(Lib, EntryPoint = "hackrf_set_sample_rate_manual", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetSampleRateManual(nint device, uint freqHz, uint divider);

    [DllImport(Lib, EntryPoint = "hackrf_set_baseband_filter_bandwidth", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetBasebandFilterBandwidth(nint device, uint bandwidthHz);

    [DllImport(Lib, EntryPoint = "hackrf_set_lna_gain", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetLnaGain(nint device, uint value);

    [DllImport(Lib, EntryPoint = "hackrf_set_vga_gain", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetVgaGain(nint device, uint value);

    [DllImport(Lib, EntryPoint = "hackrf_set_amp_enable", CallingConvention = CallingConvention.Cdecl)]
    public static extern int SetAmpEnable(nint device, byte value);

    [DllImport(Lib, EntryPoint = "hackrf_init_sweep", CallingConvention = CallingConvention.Cdecl)]
    public static extern int InitSweep(nint device, ushort* frequencyList, int numRanges, uint numBytes, uint stepWidth, uint offset, int style);

    [DllImport(Lib, EntryPoint = "hackrf_start_rx_sweep", CallingConvention = CallingConvention.Cdecl)]
    public static extern int StartRxSweep(nint device, delegate* unmanaged[Cdecl]<HackRfTransfer*, int> callback, nint rxContext);

    [DllImport(Lib, EntryPoint = "hackrf_stop_rx", CallingConvention = CallingConvention.Cdecl)]
    public static extern int StopRx(nint device);

    [DllImport(Lib, EntryPoint = "hackrf_is_streaming", CallingConvention = CallingConvention.Cdecl)]
    public static extern int IsStreaming(nint device);

    [DllImport(Lib, EntryPoint = "hackrf_error_name", CallingConvention = CallingConvention.Cdecl)]
    public static extern nint ErrorName(int code);

    public static string ErrorText(int code)
    {
        try
        {
            return Marshal.PtrToStringAnsi(ErrorName(code)) ?? code.ToString();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return code.ToString();
        }
    }
}
