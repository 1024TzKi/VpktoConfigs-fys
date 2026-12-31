using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace VpkToConfigs.Core;

/// <summary>
/// Encrypts sensitive credentials for the current Windows user using DPAPI (crypt32.dll),
/// clears sensitive buffers after use, and provides log/crash text redaction helpers.
/// </summary>
internal static class SecretStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private const string V2Prefix = "v2:";
    private static readonly byte[] AppEntropy = Encoding.UTF8.GetBytes("VpkToConfigs.DPAPI.Entropy.v2");

    private static readonly Regex GitHubTokenRegex = new(
        @"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9_]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b",
        RegexOptions.Compiled);

    private static readonly Regex OpenAiKeyRegex = new(
        @"\bsk-[A-Za-z0-9_\-]{16,}\b",
        RegexOptions.Compiled);

    private static readonly Regex AuthHeaderRegex = new(
        @"(?i)(authorization\s*[:=]\s*(?:bearer|basic)\s+)[^\s\r\n""']+",
        RegexOptions.Compiled);

    private static readonly Regex UrlCredentialsRegex = new(
        @"(?i)((?:https?|socks5h?)://)([^:/@\s]+):([^/@\s]+)@",
        RegexOptions.Compiled);

    private static readonly Regex BaiduQuerySecretRegex = new(
        @"(?i)([?&](?:appid|sign)=)[^&\s\r\n""']+",
        RegexOptions.Compiled);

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
        var entropyDataPtr = Marshal.AllocHGlobal(AppEntropy.Length);
        var entropyStructPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
        var outBlob = default(DataBlob);

        try
        {
            Marshal.Copy(raw, 0, inBlob.Data, raw.Length);
            Marshal.Copy(AppEntropy, 0, entropyDataPtr, AppEntropy.Length);
            Marshal.StructureToPtr(new DataBlob { Size = AppEntropy.Length, Data = entropyDataPtr }, entropyStructPtr, fDeleteOld: false);

            if (!CryptProtectData(ref inBlob, "VpkToConfigs", entropyStructPtr, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                return null;
            }

            var encrypted = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, encrypted, 0, outBlob.Size);
            return V2Prefix + Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            ZeroNativeMemory(inBlob.Data, inBlob.Size);
            Marshal.FreeHGlobal(inBlob.Data);
            ZeroNativeMemory(entropyDataPtr, AppEntropy.Length);
            Marshal.FreeHGlobal(entropyDataPtr);
            Marshal.FreeHGlobal(entropyStructPtr);
            if (outBlob.Data != IntPtr.Zero)
            {
                LocalFree(outBlob.Data);
            }
        }
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        var trimmed = stored.Trim();
        if (trimmed.StartsWith(V2Prefix, StringComparison.Ordinal))
        {
            return UnprotectCore(trimmed[V2Prefix.Length..], useEntropy: true);
        }

        // Backward compatibility: support v1 DPAPI payloads encrypted without optionalEntropy
        return UnprotectCore(trimmed, useEntropy: false);
    }

    public static bool IsLegacyFormat(string? stored)
        => !string.IsNullOrWhiteSpace(stored) && !stored.Trim().StartsWith(V2Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Redacts credentials, tokens, authorization headers, query signatures, and user profile paths
    /// before persisting diagnostic logs (e.g., crash.log).
    /// </summary>
    public static string SanitizeDiagnosticText(string? text, params string?[] extraSecrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var cleaned = text;
        foreach (var secret in extraSecrets)
        {
            if (string.IsNullOrWhiteSpace(secret))
            {
                continue;
            }

            var trimmed = secret.Trim();
            cleaned = cleaned.Replace(trimmed, "***", StringComparison.Ordinal);
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{trimmed}"));
            cleaned = cleaned.Replace(basic, "***", StringComparison.Ordinal);
        }

        cleaned = GitHubTokenRegex.Replace(cleaned, "***");
        cleaned = OpenAiKeyRegex.Replace(cleaned, "sk-***");
        cleaned = AuthHeaderRegex.Replace(cleaned, "$1***");
        cleaned = UrlCredentialsRegex.Replace(cleaned, "$1***:***@");
        cleaned = BaiduQuerySecretRegex.Replace(cleaned, "$1***");

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            cleaned = cleaned.Replace(userProfile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }

        return cleaned;
    }

    private static string? UnprotectCore(string base64, bool useEntropy)
    {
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
        var entropyDataPtr = IntPtr.Zero;
        var entropyStructPtr = IntPtr.Zero;
        var outBlob = default(DataBlob);
        byte[]? decrypted = null;

        try
        {
            Marshal.Copy(encrypted, 0, inBlob.Data, encrypted.Length);

            if (useEntropy)
            {
                entropyDataPtr = Marshal.AllocHGlobal(AppEntropy.Length);
                entropyStructPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.Copy(AppEntropy, 0, entropyDataPtr, AppEntropy.Length);
                Marshal.StructureToPtr(new DataBlob { Size = AppEntropy.Length, Data = entropyDataPtr }, entropyStructPtr, fDeleteOld: false);
            }

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, entropyStructPtr, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
            {
                return null;
            }

            decrypted = new byte[outBlob.Size];
            Marshal.Copy(outBlob.Data, decrypted, 0, outBlob.Size);
            return Encoding.UTF8.GetString(decrypted);
        }
        finally
        {
            if (decrypted is not null)
            {
                CryptographicOperations.ZeroMemory(decrypted);
            }

            Marshal.FreeHGlobal(inBlob.Data);

            if (entropyDataPtr != IntPtr.Zero)
            {
                ZeroNativeMemory(entropyDataPtr, AppEntropy.Length);
                Marshal.FreeHGlobal(entropyDataPtr);
            }

            if (entropyStructPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(entropyStructPtr);
            }

            if (outBlob.Data != IntPtr.Zero)
            {
                ZeroNativeMemory(outBlob.Data, outBlob.Size);
                LocalFree(outBlob.Data);
            }
        }
    }

    private static void ZeroNativeMemory(IntPtr ptr, int length)
    {
        if (ptr == IntPtr.Zero || length <= 0)
        {
            return;
        }

        var zeros = new byte[Math.Min(length, 4096)];
        var offset = 0;
        while (offset < length)
        {
            var chunk = Math.Min(zeros.Length, length - offset);
            Marshal.Copy(zeros, 0, ptr + offset, chunk);
            offset += chunk;
        }
    }
}
