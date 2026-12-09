using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace HongChuangLink.Core;

public static class Dpapi
{
    private const int CryptProtectUiForbidden = 0x1;

    public static byte[] Protect(byte[] data) => Transform(data, protect: true);

    public static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows())
        {
            // Portable fallback so tooling on non-Windows hosts can still round-trip state files.
            // Return a copy: callers zero the result on their own schedule, and that must not wipe the input.
            return (byte[])data.Clone();
        }

        return TransformWindows(data, protect);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] TransformWindows(byte[] data, bool protect)
    {
        var input = new DataBlob { Size = data.Length, Pointer = Marshal.AllocHGlobal(data.Length) };
        try
        {
            Marshal.Copy(data, 0, input.Pointer, data.Length);
            DataBlob output;
            var success = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden,
                    out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, out output);
            if (!success)
            {
                // Report as a cryptographic failure: callers treat that as "this state file is unusable",
                // which is what a damaged or foreign blob means here.
                var failure = new Win32Exception(Marshal.GetLastWin32Error());
                throw new CryptographicException(failure.Message, failure);
            }

            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Pointer, result, 0, result.Length);
                return result;
            }
            finally
            {
                LocalFree(output.Pointer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.Pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Pointer;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [SupportedOSPlatform("windows")]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    [SupportedOSPlatform("windows")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
