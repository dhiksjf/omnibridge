using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OmniBridge.Core.Security;

/// <summary>
/// Windows DPAPI (CurrentUser scope) wrapper. Secrets are encrypted at rest with the
/// logged-in user's credentials and cannot be read by other users or copied machines.
/// </summary>
public static class Dpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, ref DataBlob optionalEntropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, ref DataBlob optionalEntropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    private const int CryptProtectUiForbidden = 0x1;

    public static byte[] Protect(byte[] plain, string entropy)
    {
        var entropyBytes = Encoding.UTF8.GetBytes(entropy);
        return Transform(plain, entropyBytes, protect: true);
    }

    public static byte[] Unprotect(byte[] cipher, string entropy)
    {
        var entropyBytes = Encoding.UTF8.GetBytes(entropy);
        return Transform(cipher, entropyBytes, protect: false);
    }

    private static byte[] Transform(byte[] input, byte[] entropy, bool protect)
    {
        var inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var entropyHandle = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        DataBlob outBlob = default;
        try
        {
            var inBlob = new DataBlob { Size = input.Length, Data = inHandle.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = entropyHandle.AddrOfPinnedObject() };
            bool ok;
            if (protect)
            {
                ok = CryptProtectData(ref inBlob, "OmniBridge", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            }
            else
            {
                ok = CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            }
            if (!ok)
            {
                throw new CryptographicException($"DPAPI {(protect ? "protect" : "unprotect")} failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }
            var result = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
            return result;
        }
        finally
        {
            if (outBlob.Data != IntPtr.Zero) LocalFree(outBlob.Data);
            inHandle.Free();
            entropyHandle.Free();
        }
    }
}
