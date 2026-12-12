using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Vesper.Security;

// Shared source, no new package or runtime service. Owns and clears input.
internal static class CurrentUserDataProtection
{
    private static readonly byte[] ZeroBuffer = new byte[4096];
    internal static byte[] Transform(byte[] input, bool protect, string purpose, int maximumBytes)
    {
        if (!OperatingSystem.IsWindows())
        {
            CryptographicOperations.ZeroMemory(input);
            throw new PlatformNotSupportedException("Current-user DPAPI requires Windows.");
        }
        if (input.Length > maximumBytes)
        {
            CryptographicOperations.ZeroMemory(input);
            throw new CryptographicException("Data exceeds the protected-storage limit.");
        }
        byte[] entropy = Encoding.UTF8.GetBytes(purpose);
        GCHandle inputPin = default, entropyPin = default;
        Blob output = default;
        try
        {
            inputPin = GCHandle.Alloc(input, GCHandleType.Pinned);
            entropyPin = GCHandle.Alloc(entropy, GCHandleType.Pinned);
            var source = new Blob { Length = input.Length, Data = inputPin.AddrOfPinnedObject() };
            var salt = new Blob { Length = entropy.Length, Data = entropyPin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref source, "VESPER source state", ref salt, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref source, IntPtr.Zero, ref salt, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new CryptographicException("Windows could not protect/unprotect data for the current account.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
            if (output.Length < 0 || output.Length > maximumBytes || (output.Length > 0 && output.Data == IntPtr.Zero))
                throw new CryptographicException("Invalid protected data length.");
            var result = new byte[output.Length];
            if (result.Length > 0) Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            try
            {
                if (output.Data != IntPtr.Zero && !protect && output.Length > 0 && output.Length <= maximumBytes)
                {
                    // DPAPI allocates its plaintext output in unmanaged memory.
                    // Clear it before LocalFree, including unwrapped AES keys.
                    for (int offset = 0; offset < output.Length; offset += ZeroBuffer.Length)
                        Marshal.Copy(ZeroBuffer, 0, IntPtr.Add(output.Data, offset),
                            Math.Min(ZeroBuffer.Length, output.Length - offset));
                }
            }
            finally
            {
                if (output.Data != IntPtr.Zero) LocalFree(output.Data);
                if (inputPin.IsAllocated) inputPin.Free();
                if (entropyPin.IsAllocated) entropyPin.Free();
                CryptographicOperations.ZeroMemory(input);
                CryptographicOperations.ZeroMemory(entropy);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal int Length; internal IntPtr Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob data, string description, ref Blob entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob result);

    [DllImport("crypt32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob data, IntPtr description, ref Blob entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out Blob result);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}