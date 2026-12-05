using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ScannerMaster.Sdr;

/// <summary>
/// Finds the SDR makers' native libraries (libhackrf, libbladeRF) at run time in the user's tools folder,
/// PATH or the usual install folders (see <see cref="SdrSoftware.Folders"/>). .NET allows one resolver per
/// assembly, so every native binding here goes through this one. Each DLL is loaded by full path, so its
/// own folder supplies its dependencies (libusb, pthreads).
/// </summary>
public static class SdrNative
{
    private static readonly Dictionary<string, string[]> Files = new()
    {
        // hackrf-0.dll is libhackrf's name in conda-forge builds (radioconda and similar installs).
        ["hackrf"] = ["hackrf.dll", "libhackrf.dll", "hackrf-0.dll", "libhackrf.so.0", "libhackrf.dylib"],
        ["bladeRF"] = ["bladeRF.dll", "libbladeRF.dll", "libbladeRF.so.2", "libbladeRF.dylib"],
        // rtlsdr.dll: osmocom and PothosSDR; librtlsdr.dll: RTL-SDR Blog releases and conda-forge.
        ["rtlsdr"] = ["rtlsdr.dll", "librtlsdr.dll", "librtlsdr.so.0", "librtlsdr.dylib"],
    };

    private static readonly ConcurrentDictionary<string, string> Loaded = new();
    private static int _registered;

    /// <summary>Folder the user chose for SDR software; read when a library is first loaded.</summary>
    public static string? Folder { get; set; }

    /// <summary>Where a library was loaded from (null until loaded, or if the system found it).</summary>
    public static string? LoadedFrom(string library) => Loaded.TryGetValue(library, out var p) ? p : null;

    public static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
            NativeLibrary.SetDllImportResolver(typeof(SdrNative).Assembly, Resolve);
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (!Files.TryGetValue(name, out var files)) return 0;
        foreach (var dir in SdrSoftware.Folders(Folder))
            foreach (var file in files)
            {
                var full = Path.Combine(dir, file);
                if (File.Exists(full) && NativeLibrary.TryLoad(full, out var handle))
                {
                    Loaded[name] = full;
                    return handle;
                }
            }
        return 0;   // fall back to the normal search
    }
}
