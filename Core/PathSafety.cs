using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace VpkToConfigs.Core;

/// <summary>
/// Central path, filename, URL, and atomic file-write safety guards.
/// </summary>
internal static class PathSafety
{
    private static readonly HashSet<char> InvalidNameChars =
        new(Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']));

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Sanitizes an untrusted single path segment (e.g., from a third-party VPK archive)
    /// so it cannot traverse directories or collide with Windows reserved device names.
    /// </summary>
    public static string SanitizeSingleSegment(string? raw, string fallback = "unnamed")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var trimmed = raw.Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (var ch in trimmed)
        {
            if (ch < 32 || InvalidNameChars.Contains(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString();
        while (cleaned.Contains("..", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);
        }

        cleaned = cleaned.Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        var stem = cleaned.Split('.')[0];
        if (WindowsReservedNames.Contains(stem))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    /// <summary>
    /// Validates a map name used for config filenames and JSON keys.
    /// Rejects path separators, directory traversal, quotes, control chars, and invalid filename chars.
    /// </summary>
    public static bool TryValidateMapName(string? map, out string safeMap)
    {
        safeMap = string.Empty;
        if (string.IsNullOrWhiteSpace(map))
        {
            return false;
        }

        var trimmed = map.Trim();
        if (trimmed is "." or ".." || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.EndsWith('.') || trimmed.EndsWith(' '))
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (ch < 32 || InvalidNameChars.Contains(ch))
            {
                return false;
            }
        }

        var stem = trimmed.Split('.')[0];
        if (WindowsReservedNames.Contains(stem))
        {
            return false;
        }

        safeMap = trimmed;
        return true;
    }

    public static string ValidateMapName(string? map)
    {
        if (TryValidateMapName(map, out var safe))
        {
            return safe;
        }

        throw new InvalidOperationException($"非法地图名称“{map}”：不能包含路径符号（/ \\ ..）、引号、控制字符或系统保留文件名。");
    }

    /// <summary>
    /// Ensures <paramref name="candidatePath"/> resolves strictly inside <paramref name="rootDir"/>.
    /// </summary>
    public static string EnsureInsideRoot(string rootDir, string candidatePath, string? label = null)
    {
        var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidatePath);

        if (!fullCandidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"安全校验失败：路径越出允许目录（{label ?? candidatePath}）。");
        }

        return fullCandidate;
    }

    /// <summary>
    /// Validates that <paramref name="url"/> is an absolute HTTPS URL without embedded credentials,
    /// optionally constrained to an allowlist of hosts (exact match or subdomain match).
    /// </summary>
    public static bool IsSafeHttpsUrl(string? url, params string[] allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        if (allowedHosts.Length == 0)
        {
            return !string.IsNullOrWhiteSpace(uri.Host);
        }

        foreach (var host in allowedHosts)
        {
            if (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true if the URL uses HTTPS or targets a local loopback address over HTTP (e.g., local Ollama/LM Studio).
    /// </summary>
    public static bool IsHttpsOrLocalLoopback(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
    }

    /// <summary>
    /// Atomically writes UTF-8 text via a temporary sibling file followed by overwrite rename,
    /// preventing partial/corrupted files if the app crashes or loses power mid-write.
    /// </summary>
    public static void WriteAllTextAtomic(string path, string content, Encoding? encoding = null)
    {
        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = $"{fullPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, encoding ?? new UTF8Encoding(false));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // best effort cleanup
            }

            throw;
        }
    }
}
