using System;
using System.Runtime.InteropServices;
using System.Text;

namespace VpkToConfigs.Core;

/// <summary>Encrypts sensitive tokens for the current Windows user using DPAPI (crypt32.dll).</summary>
internal static class SecretStore
{
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string? Protect(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
        {
            return null;
        }

        var raw = Encoding.UTF8.GetBytes(plainText.Trim());
        var inBlob = new DataBlob { Size = raw.Length, Data = Marshal.AllocHGlobal(raw.Length) };
        var outBlob = default(DataBlob);

        try
        {
            Marshal.Copy(raw, 0, inBlob.Data, raw.Length);
            if (!CryptProtectData(ref inBlob, "VpkToConfigs", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                return null;
            }

            var encrypted = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, encrypted, 0, outBlob.Size);
            return Convert.ToBase64String(encrypted);
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.Data);
            if (outBlob.Data != IntPtr.Zero)
            {
                LocalFree(outBlob.Data);
            }
        }
    }

    public static string? Unprotect(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        byte[] encrypted;
        try
        {
            encrypted = Convert.FromBase64String(base64);
        }
        catch
        {
            return null;
        }

        var inBlob = new DataBlob { Size = encrypted.Length, Data = Marshal.AllocHGlobal(encrypted.Length) };
        var outBlob = default(DataBlob);

        try
        {
            Marshal.Copy(encrypted, 0, inBlob.Data, encrypted.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                return null;
            }

            var decrypted = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, decrypted, 0, outBlob.Size);
            return Encoding.UTF8.GetString(decrypted);
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.Data);
            if (outBlob.Data != IntPtr.Zero)
            {
                LocalFree(outBlob.Data);
            }
        }
    }
}
