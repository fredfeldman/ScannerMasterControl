using System.Runtime.InteropServices;
using System.Text;

namespace ScannerMaster.App;

/// <summary>
/// Encrypts small secrets (the RadioReference password and API key) for the current Windows user with DPAPI
/// (CryptProtectData), so settings.json never holds them in plain text. Only the same user on the same PC can read them back.
/// </summary>
public static class Secret
{
    private static readonly byte[] Entropy = "ScannerMasterControl.RadioReference"u8.ToArray();

    /// <summary>Base64 of the encrypted text, or "" for an empty secret.</summary>
    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var data = Crypt(Encoding.UTF8.GetBytes(plain), protect: true) ?? throw new InvalidOperationException("Windows couldn't encrypt the secret.");
        return Convert.ToBase64String(data);
    }

    /// <summary>The secret, or "" when there is none or it can't be read here (another user or PC).</summary>
    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            return Crypt(Convert.FromBase64String(stored), protect: false) is { } plain ? Encoding.UTF8.GetString(plain) : "";
        }
        catch (FormatException)
        {
            return "";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, ref DataBlob entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private const int UiForbidden = 0x1;

    private static byte[]? Crypt(byte[] data, bool protect)
    {
        var input = Pin(data, out var inHandle);
        var entropy = Pin(Entropy, out var entHandle);
        try
        {
            var ok = protect
                ? CryptProtectData(ref input, null, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, ref entropy, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) return null;
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            inHandle.Free();
            entHandle.Free();
        }
    }

    private static DataBlob Pin(byte[] bytes, out GCHandle handle)
    {
        handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        return new DataBlob { Size = bytes.Length, Data = handle.AddrOfPinnedObject() };
    }
}
