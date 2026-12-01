using System.IO.Ports;
using System.Management;
using System.Runtime.Versioning;

namespace Uniden.Transport;

/// <param name="PortName">e.g. "COM6".</param>
/// <param name="Description">Device name from Windows, e.g. "Uniden Serial Port (COM6)".</param>
/// <param name="DeviceId">PnP device ID, e.g. "USB\VID_1965&amp;PID_001A\...".</param>
public sealed record SerialPortInfo(string PortName, string Description, string DeviceId)
{
    /// <summary>Uniden America's USB vendor ID (confirmed on an SDS200: VID_1965, PID_001A).</summary>
    public const string UnidenVendorId = "VID_1965";

    public bool IsUniden => DeviceId.Contains(UnidenVendorId, StringComparison.OrdinalIgnoreCase);

    public override string ToString() => string.IsNullOrEmpty(Description) ? PortName : Description;
}

public static class SerialPortDiscovery
{
    /// <summary>Lists COM ports with Windows device names; Uniden devices first.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<SerialPortInfo> List()
    {
        var described = new Dictionary<string, SerialPortInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'");
            foreach (var mo in searcher.Get().Cast<ManagementObject>())
            {
                var name = mo["Name"]?.ToString() ?? "";
                var id = mo["PNPDeviceID"]?.ToString() ?? "";
                var start = name.LastIndexOf("(COM", StringComparison.OrdinalIgnoreCase);
                if (start < 0) continue;
                var com = name[(start + 1)..].TrimEnd(')');
                described[com] = new SerialPortInfo(com, name, id);
            }
        }
        catch (ManagementException) { /* WMI unavailable: fall back to bare names */ }

        foreach (var n in SerialPort.GetPortNames())
            described.TryAdd(n, new SerialPortInfo(n, "", ""));

        return described.Values
            .OrderByDescending(p => p.IsUniden)
            .ThenBy(p => p.PortName.Length)
            .ThenBy(p => p.PortName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
