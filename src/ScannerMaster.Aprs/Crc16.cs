namespace ScannerMaster.Aprs;

/// <summary>The AX.25 frame check sequence: CRC-16-CCITT, reflected (0x8408), init 0xFFFF, inverted. Sent low byte first.</summary>
public static class Crc16
{
    private static readonly ushort[] Table = BuildTable();

    public static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xFFFF;
        foreach (var b in data) crc = (ushort)((crc >> 8) ^ Table[(crc ^ b) & 0xFF]);
        return (ushort)~crc;
    }

    /// <summary>True when the last two bytes of <paramref name="frame"/> are the FCS of the rest.</summary>
    public static bool Check(ReadOnlySpan<byte> frame) =>
        frame.Length >= 3 && Compute(frame[..^2]) == (ushort)(frame[^2] | (frame[^1] << 8));

    private static ushort[] BuildTable()
    {
        var t = new ushort[256];
        for (var i = 0; i < 256; i++)
        {
            var c = (ushort)i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? (ushort)((c >> 1) ^ 0x8408) : (ushort)(c >> 1);
            t[i] = c;
        }
        return t;
    }
}
