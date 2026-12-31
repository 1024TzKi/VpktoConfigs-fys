using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VpkToConfigs.Core;

internal sealed class GitRepoInfo
{
    public required string GitRoot { get; init; }
    public required string CurrentBranch { get; init; }
    public string? OriginUrl { get; init; }
    public string? OriginOwner { get; init; }
    public string? OriginRepo { get; init; }
    public string? UpstreamUrl { get; init; }
    public string? UpstreamOwner { get; init; }
    public string? UpstreamRepo { get; init; }
    public bool HasUpstream => !string.IsNullOrWhiteSpace(UpstreamOwner) && !string.IsNullOrWhiteSpace(UpstreamRepo);
}

internal sealed class GitInstallStatus
{
    public bool Installed { get; init; }
    public string? ExecutablePath { get; init; }
    public string? VersionText { get; init; }
}

internal sealed class GitSyncResult
{
    public bool Success { get; init; }
    public bool Updated { get; init; }
    public int CommitsPulled { get; init; }
    public string Message { get; init; } = string.Empty;
}

internal static class GitService
{
    private static readonly Regex GitHubUrlRegex = new(
        @"(?:https?://(?:[^@]+@)?github\.com/|git@github\.com:)([^/\s]+)/([^/\s]+?)(?:\.git)?/?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string? cachedGitExe;

    public static void InvalidateGitPathCache() => cachedGitExe = null;

    public static string ResolveGitExecutable()
    {
        if (!string.IsNullOrWhiteSpace(cachedGitExe) && File.Exists(cachedGitExe))
        {
            return cachedGitExe;
        }

        // 1. Check current + refreshed Machine/User PATH (picks up freshly installed Git without restarting app)
        var pathParts = new List<string>();
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var raw = Environment.GetEnvironmentVariable("PATH", target);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                pathParts.AddRange(raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
            }
        }

        foreach (var dir in pathParts.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), "git.exe");
                if (File.Exists(candidate))
                {
                    cachedGitExe = candidate;
                    return candidate;
                }
            }
            catch
            {
                // ignore malformed PATH entries
            }
        }

        // 2. Check common Git for Windows install directories
        var commonCandidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Git", "cmd", "git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", "git.exe"),
            @"D:\Program Files\Git\cmd\git.exe",
        };

        foreach (var candidate in commonCandidates)
        {
            if (File.Exists(candidate))
            {
                cachedGitExe = candidate;
                return candidate;
            }
        }

        return "git";
    }

    public static async Task<GitInstallStatus> DetectGitAsync(CancellationToken ct = default)
    {
        InvalidateGitPathCache();
        var exe = ResolveGitExecutable();
        var (code, stdout, _) = await RunGitAsync(null, ["--version"], ct);

        if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
        {
            return new GitInstallStatus
            {
                Installed = true,
                ExecutablePath = File.Exists(exe) ? exe : "git (PATH)",
                VersionText = stdout.Trim(),
            };
        }

        return new GitInstallStatus { Installed = false };
    }

    public static async Task<bool> WingetSupportsProxyFlagAsync(CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("install");
            psi.ArgumentList.Add("--help");
            using var p = Process.Start(psi);
            if (p is null)
            {
                return false;
            }

            var output = await p.StandardOutput.ReadToEndAsync(ct);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await p.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(p);
                return false;
            }
            return output.Contains("--proxy", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(bool Success, string Output)> InstallViaWingetAsync(
        bool forceReinstall = false,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var proxy = NetworkHelper.CurrentProxy;
        var supportsProxyFlag = await WingetSupportsProxyFlagAsync(ct);

        var psi = new ProcessStartInfo
        {
            FileName = "winget",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        psi.ArgumentList.Add("install");
        psi.ArgumentList.Add("--id");
        psi.ArgumentList.Add("Git.Git");
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add("--source");
        psi.ArgumentList.Add("winget");
        psi.ArgumentList.Add("--accept-package-agreements");
        psi.ArgumentList.Add("--accept-source-agreements");

        if (forceReinstall)
        {
            psi.ArgumentList.Add("--force");
        }

        if (string.Equals(proxy.Mode, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            var url = proxy.BuildUrl();
            var cliUrl = url.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase)
                ? "socks5h://" + url["socks5://".Length..]
                : url;
            psi.Environment["HTTP_PROXY"] = cliUrl;
            psi.Environment["HTTPS_PROXY"] = cliUrl;
            psi.Environment["ALL_PROXY"] = cliUrl;

            if (supportsProxyFlag && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                      || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                psi.ArgumentList.Add("--proxy");
                psi.ArgumentList.Add(url);
                log?.Invoke($"[winget] 使用自定义代理 (--proxy): {url}");
            }
            else
            {
                log?.Invoke($"[winget] 通过环境变量注入自定义代理: {url}");
            }
        }
        else if (string.Equals(proxy.Mode, "None", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment.Remove("HTTP_PROXY");
            psi.Environment.Remove("HTTPS_PROXY");
            psi.Environment.Remove("ALL_PROXY");
            if (supportsProxyFlag)
            {
                psi.ArgumentList.Add("--no-proxy");
                log?.Invoke("[winget] 直连模式 (--no-proxy)");
            }
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return (false, $"未检测到 winget（Windows 应用安装程序）：{ex.Message}");
        }

        var sb = new StringBuilder();
        var outTask = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.All(c => c is '-' or '\\' or '|' or '/' or '█' or '▒' or ' '))
                {
                    sb.AppendLine(trimmed);
                    log?.Invoke("[winget] " + trimmed);
                }
            }
        }, ct);

        var errTask = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await Task.WhenAll(outTask, process.WaitForExitAsync(ct));
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
        var err = (await errTask).Trim();
        if (err.Length > 0)
        {
            sb.AppendLine(err);
        }

        InvalidateGitPathCache();
        return (process.ExitCode == 0, sb.ToString().Trim());
    }

    public static async Task<string> DownloadLatestGitInstallerAsync(Action<int>? onProgress = null, CancellationToken ct = default)
    {
        using var req = new System.Net.Http.HttpRequestMessage(
            System.Net.Http.HttpMethod.Get,
            "https://api.github.com/repos/git-for-windows/git/releases/latest");

        using var resp = await NetworkHelper.GitHubHttp.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"获取 Git 最新版本信息失败 (HTTP {(int)resp.StatusCode})");
        }

        string? downloadUrl = null;
        string? assetName = null;
        string? expectedSha256 = null;
        using (var doc = System.Text.Json.JsonDocument.Parse(json))
        {
            var releaseBody = doc.RootElement.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? bodyEl.GetString() ?? string.Empty
                : string.Empty;

            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                if (name.StartsWith("Git-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith("-64-bit.exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();

                    if (asset.TryGetProperty("digest", out var digestEl) && digestEl.ValueKind == JsonValueKind.String)
                    {
                        var digest = digestEl.GetString()?.Trim() ?? string.Empty;
                        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            var hex = digest["sha256:".Length..].Trim();
                            if (hex.Length == 64 && hex.All(Uri.IsHexDigit))
                            {
                                expectedSha256 = hex.ToLowerInvariant();
                            }
                        }
                    }

                    if (expectedSha256 is null && !string.IsNullOrWhiteSpace(releaseBody))
                    {
                        expectedSha256 = ExtractSha256FromReleaseBody(releaseBody, name);
                    }

                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(assetName))
        {
            throw new InvalidOperationException("未在 GitHub Releases 中找到 Git 64 位安装包。");
        }

        var safeAssetName = Path.GetFileName(assetName);
        if (!string.Equals(safeAssetName, assetName, StringComparison.Ordinal)
            || !PathSafety.TryValidateMapName(safeAssetName, out _))
        {
            throw new InvalidOperationException($"安装包文件名校验失败：{assetName}");
        }

        if (!PathSafety.IsSafeHttpsUrl(downloadUrl, "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"))
        {
            throw new InvalidOperationException($"拒绝从非 GitHub 官方 HTTPS 域名下载安装包：{downloadUrl}");
        }

        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            throw new InvalidOperationException("无法从 GitHub Release 获取安装包官方 SHA256 校验值，已取消自动下载以确保安全。");
        }

        var tempDir = Path.GetTempPath();
        var targetPath = PathSafety.EnsureInsideRoot(tempDir, Path.Combine(tempDir, safeAssetName), safeAssetName);
        var partPath = PathSafety.EnsureInsideRoot(tempDir, targetPath + $".{Environment.ProcessId}.part", safeAssetName + ".part");

        using var dlClient = new System.Net.Http.HttpClient(NetworkHelper.CreateHandler(NetworkHelper.CurrentProxy), disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        dlClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("VpkToConfigs", NetworkHelper.AppVersion));

        using var dlResp = await dlClient.GetAsync(downloadUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
        dlResp.EnsureSuccessStatusCode();

        if (dlResp.RequestMessage?.RequestUri is { } finalUri
            && !PathSafety.IsSafeHttpsUrl(finalUri.ToString(), "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"))
        {
            throw new InvalidOperationException($"安装包下载重定向到了非官方域名：{finalUri.Host}");
        }

        var totalBytes = dlResp.Content.Headers.ContentLength ?? -1;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            await using (var src = await dlResp.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(partPath))
            {
                var buffer = new byte[65536];
                long readTotal = 0;
                var lastPct = -1;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;
                    if (totalBytes > 0)
                    {
                        var pct = (int)Math.Clamp(readTotal * 100 / totalBytes, 0, 100);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            onProgress?.Invoke(pct);
                        }
                    }
                }
            }

            var actualSha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualSha256),
                    Encoding.ASCII.GetBytes(expectedSha256)))
            {
                throw new InvalidOperationException($"Git 安装包 SHA256 校验不匹配（预期 {expectedSha256[..12]}...，实际 {actualSha256[..12]}...），已删除文件。");
            }

            File.Move(partPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            try
            {
                if (File.Exists(partPath))
                {
                    File.Delete(partPath);
                }
            }
            catch
            {
                // best effort
            }

            throw;
        }
    }

    internal static string? ExtractSha256FromReleaseBody(string releaseBody, string assetName)
    {
        if (string.IsNullOrWhiteSpace(releaseBody) || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        var escaped = Regex.Escape(assetName);
        var pattern = new Regex(escaped + @"[^\r\n]*?([0-9a-fA-F]{64})", RegexOptions.IgnoreCase);
        foreach (var line in releaseBody.Replace("\r\n", "\n").Split('\n'))
        {
            var m = pattern.Match(line);
            if (m.Success)
            {
                return m.Groups[1].Value.ToLowerInvariant();
            }
        }

        return null;
    }

    public static (string? Owner, string? Repo) ParseGitHubRemote(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return (null, null);
        }

        var match = GitHubUrlRegex.Match(url.Trim());
        return match.Success
            ? (match.Groups[1].Value, match.Groups[2].Value)
            : (null, null);
    }

    public static async Task<bool> IsGitAvailableAsync(CancellationToken ct = default)
    {
        var (code, _, _) = await RunGitAsync(null, ["--version"], ct);
        return code == 0;
    }

    public static async Task<GitRepoInfo?> InspectRepoAsync(string repoSubPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoSubPath) || !Directory.Exists(repoSubPath))
        {
            return null;
        }

        var (code, stdout, _) = await RunGitAsync(repoSubPath, ["rev-parse", "--show-toplevel"], ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var gitRoot = Path.GetFullPath(stdout.Trim());
        var (_, branchOut, _) = await RunGitAsync(gitRoot, ["branch", "--show-current"], ct);
        var currentBranch = branchOut.Trim();
        if (string.IsNullOrWhiteSpace(currentBranch))
        {
            currentBranch = "HEAD";
        }

        var (_, originOut, _) = await RunGitAsync(gitRoot, ["remote", "get-url", "origin"], ct);
        var (_, upstreamOut, _) = await RunGitAsync(gitRoot, ["remote", "get-url", "upstream"], ct);

        var originUrl = string.IsNullOrWhiteSpace(originOut) ? null : originOut.Trim();
        var upstreamUrl = string.IsNullOrWhiteSpace(upstreamOut) ? null : upstreamOut.Trim();
        var (originOwner, originRepo) = ParseGitHubRemote(originUrl);
        var (upOwner, upRepo) = ParseGitHubRemote(upstreamUrl);

        return new GitRepoInfo
        {
            GitRoot = gitRoot,
            CurrentBranch = currentBranch,
            OriginUrl = originUrl,
            OriginOwner = originOwner,
            OriginRepo = originRepo,
            UpstreamUrl = upstreamUrl,
            UpstreamOwner = upOwner,
            UpstreamRepo = upRepo,
        };
    }

    public static async Task<List<GitChangedFile>> GetChangedFilesAsync(string gitRoot, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(gitRoot, ["-c", "core.quotepath=false", "status", "--porcelain", "-uall"], ct);
        if (code != 0)
        {
            throw new InvalidOperationException($"git status 失败: {stderr.Trim()}");
        }

        var list = new List<GitChangedFile>();
        foreach (var rawLine in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.Length < 4)
            {
                continue;
            }

            var status = rawLine[..2];
            var pathPart = rawLine[3..].Trim();

            // Handle rename "old -> new"
            var arrowIdx = pathPart.IndexOf(" -> ", StringComparison.Ordinal);
            if (arrowIdx >= 0)
            {
                pathPart = pathPart[(arrowIdx + 4)..];
            }

            pathPart = pathPart.Trim('"');
            if (string.IsNullOrWhiteSpace(pathPart))
            {
                continue;
            }

            var label = status.Trim() switch
            {
                "??" => "新增",
                "A" => "新增",
                "M" => "修改",
                "D" => "删除",
                "R" => "重命名",
                "AM" => "新增/修改",
                "MM" => "修改",
                _ => status.Trim(),
            };

            list.Add(new GitChangedFile
            {
                RelativePath = pathPart,
                StatusCode = status.Trim(),
                StatusLabel = label,
                IsSelected = true,
            });
        }

        return list;
    }

    public static async Task<string> GetFileDiffAsync(string gitRoot, GitChangedFile file, CancellationToken ct = default)
    {
        if (file.StatusCode == "??")
        {
            var full = PathSafety.EnsureInsideRoot(
                gitRoot,
                Path.Combine(gitRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)),
                file.RelativePath);
            if (!File.Exists(full))
            {
                return "(文件不存在)";
            }

            var content = await File.ReadAllTextAsync(full, ct);
            if (content.Length > 20000)
            {
                content = content[..20000] + "\n... (内容较长，已截断预览)";
            }

            return $"[新增文件] {file.RelativePath}\n----------------------------------------\n{content}";
        }

        var (_, stdout, stderr) = await RunGitAsync(gitRoot, ["-c", "core.quotepath=false", "diff", "HEAD", "--", file.RelativePath], ct);
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            return stdout.Length > 30000 ? stdout[..30000] + "\n... (Diff 较长，已截断预览)" : stdout;
        }

        var (_, stagedOut, _) = await RunGitAsync(gitRoot, ["-c", "core.quotepath=false", "diff", "--cached", "--", file.RelativePath], ct);
        if (!string.IsNullOrWhiteSpace(stagedOut))
        {
            return stagedOut;
        }

        return string.IsNullOrWhiteSpace(stderr) ? "(无文本差异)" : stderr;
    }

    public static async Task CloneWithUpstreamAsync(
        string forkCloneUrl,
        string upstreamUrl,
        string destinationDir,
        string? token,
        Action<string>? onProgressLine = null,
        CancellationToken ct = default)
    {
        var parentDir = Path.GetDirectoryName(Path.GetFullPath(destinationDir));
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var psi = new ProcessStartInfo
        {
            FileName = ResolveGitExecutable(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        ApplyAuthEnv(psi, token);

        var args = new List<string>();
        AppendProxyArgs(args);
        if (!string.IsNullOrWhiteSpace(token))
        {
            args.Add("-c");
            args.Add("credential.helper=");
        }

        args.Add("clone");
        args.Add("--progress");
        args.Add("--");
        args.Add(forkCloneUrl);
        args.Add(destinationDir);

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"无法启动 git：{ex.Message}");
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromMinutes(10));
        var runToken = linkedCts.Token;

        var errSb = new StringBuilder();
        var errTask = Task.Run(async () =>
        {
            var buf = new char[512];
            var lineBuf = new StringBuilder();
            int n;
            while ((n = await process.StandardError.ReadAsync(buf.AsMemory(), runToken)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var ch = buf[i];
                    if (ch is '\r' or '\n')
                    {
                        var line = lineBuf.ToString().Trim();
                        lineBuf.Clear();
                        if (line.Length > 0)
                        {
                            errSb.AppendLine(line);
                            onProgressLine?.Invoke(Sanitize(line, token));
                        }
                    }
                    else
                    {
                        lineBuf.Append(ch);
                    }
                }
            }

            if (lineBuf.Length > 0)
            {
                var line = lineBuf.ToString().Trim();
                errSb.AppendLine(line);
                onProgressLine?.Invoke(Sanitize(line, token));
            }
        }, runToken);

        var outTask = process.StandardOutput.ReadToEndAsync(runToken);
        try
        {
            await Task.WhenAll(errTask, outTask, process.WaitForExitAsync(runToken));
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            throw new InvalidOperationException("git clone 执行超时（超过 10 分钟），请检查网络连接或代理配置。");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git clone 失败: {Sanitize(errSb.ToString(), token)}");
        }

        // Configure upstream remote pointing to the source repository (e.g., fyscs/cs2)
        if (!string.IsNullOrWhiteSpace(upstreamUrl)
            && !string.Equals(forkCloneUrl.TrimEnd('/'), upstreamUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            var (rmCode, _, _) = await RunGitAsync(destinationDir, ["remote", "get-url", "upstream"], ct);
            var upArgs = rmCode == 0
                ? new[] { "remote", "set-url", "upstream", upstreamUrl }
                : new[] { "remote", "add", "upstream", upstreamUrl };

            var (upCode, _, upErr) = await RunGitAsync(destinationDir, upArgs, ct);
            if (upCode == 0)
            {
                onProgressLine?.Invoke($"√ 已添加上游源仓库 upstream: {upstreamUrl}");
            }
            else
            {
                onProgressLine?.Invoke($"! 设置 upstream 失败: {upErr.Trim()}");
            }
        }
    }

    public static async Task<string> FetchRemoteAsync(string gitRoot, string remote, string? token, CancellationToken ct = default)
    {
        var args = new List<string>();
        AppendProxyArgs(args);
        args.Add("fetch");
        args.Add(remote);

        var (code, stdout, stderr) = await RunGitAsync(gitRoot, args, ct, authToken: token, timeout: TimeSpan.FromSeconds(120));
        if (code != 0)
        {
            throw new InvalidOperationException($"git fetch {remote} 失败: {Sanitize(stderr, token)}");
        }

        return string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
    }

    public static async Task<GitSyncResult> SyncLocalRepoToLatestAsync(
        string gitRoot,
        string baseBranch,
        string? token,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var target = string.IsNullOrWhiteSpace(baseBranch) ? "master" : baseBranch.Trim();

        // Pick upstream first (for forked repos), otherwise origin
        var (hasUp, _, _) = await RunGitAsync(gitRoot, ["remote", "get-url", "upstream"], ct);
        var (hasOrig, _, _) = await RunGitAsync(gitRoot, ["remote", "get-url", "origin"], ct);
        var remote = hasUp == 0 ? "upstream" : hasOrig == 0 ? "origin" : null;
        if (remote is null)
        {
            return new GitSyncResult { Success = true, Updated = false, Message = "未配置远端仓库，跳过自动同步。" };
        }

        var remoteRef = $"{remote}/{target}";
        var fetchArgs = new List<string>();
        AppendProxyArgs(fetchArgs);
        fetchArgs.AddRange(["fetch", remote, target]);
        var (fetchCode, _, fetchErr) = await RunGitAsync(gitRoot, fetchArgs, ct, authToken: token, timeout: TimeSpan.FromSeconds(120));
        if (fetchCode != 0)
        {
            var errText = Sanitize(fetchErr, token);
            return new GitSyncResult
            {
                Success = false,
                Updated = false,
                Message = $"拉取 {remoteRef} 失败: {errText}",
            };
        }

        var (refOk, _, _) = await RunGitAsync(gitRoot, ["rev-parse", "--verify", "--quiet", $"refs/remotes/{remoteRef}"], ct);
        if (refOk != 0)
        {
            return new GitSyncResult
            {
                Success = true,
                Updated = false,
                Message = $"已拉取 {remote}，但未找到远端分支 {remoteRef}。",
            };
        }

        if (!await LocalBranchExistsAsync(gitRoot, target, ct))
        {
            return new GitSyncResult
            {
                Success = true,
                Updated = false,
                Message = $"已拉取最新 {remoteRef}（本地无同名分支 {target}）。",
            };
        }

        var (cntCode, cntOut, _) = await RunGitAsync(gitRoot, ["rev-list", "--left-right", "--count", $"{target}...{remoteRef}"], ct);
        var ahead = 0;
        var behind = 0;
        if (cntCode == 0)
        {
            var parts = cntOut.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                int.TryParse(parts[0], out ahead);
                int.TryParse(parts[1], out behind);
            }
        }

        if (behind == 0)
        {
            return new GitSyncResult
            {
                Success = true,
                Updated = false,
                Message = $"本地仓库已是最新（{target} 与 {remoteRef} 同步）。",
            };
        }

        if (ahead > 0)
        {
            return new GitSyncResult
            {
                Success = true,
                Updated = false,
                Message = $"已拉取 {remoteRef}（新增 {behind} 个提交），但本地 {target} 有 {ahead} 个未合并提交，已跳过自动快进。",
            };
        }

        var (_, curBranchOut, _) = await RunGitAsync(gitRoot, ["branch", "--show-current"], ct);
        var currentBranch = curBranchOut.Trim();

        if (string.Equals(currentBranch, target, StringComparison.OrdinalIgnoreCase))
        {
            // Fast-forward current checked-out base branch safely (never overwrites conflicting dirty files)
            var (ffCode, _, ffErr) = await RunGitAsync(gitRoot, ["merge", "--ff-only", remoteRef], ct);
            if (ffCode == 0)
            {
                log?.Invoke($"√ 已自动更新本地 {target} 分支（快进 +{behind} 个来自 {remoteRef} 的提交）");
                return new GitSyncResult
                {
                    Success = true,
                    Updated = true,
                    CommitsPulled = behind,
                    Message = $"已更新本地 {target} 分支（+{behind} 个新提交，来源 {remoteRef}）",
                };
            }

            return new GitSyncResult
            {
                Success = true,
                Updated = false,
                Message = $"已拉取 {remoteRef}（+{behind} 个提交），但工作区存在冲突的未提交修改，已跳过自动合并: {ffErr.Trim()}",
            };
        }

        // Current branch is NOT baseBranch (e.g., an old PR branch); safely fast-forward the non-checked-out baseBranch ref
        var (bfCode, _, bfErr) = await RunGitAsync(gitRoot, ["branch", "-f", target, remoteRef], ct);
        if (bfCode == 0)
        {
            log?.Invoke($"√ 已后台更新本地 {target} 分支（+{behind} 个提交，当前仍在 {currentBranch}）");
            return new GitSyncResult
            {
                Success = true,
                Updated = true,
                CommitsPulled = behind,
                Message = $"已更新本地 {target}（+{behind} 个提交）；当前位于 {currentBranch}，可点击「切回 {target}」。",
            };
        }

        return new GitSyncResult
        {
            Success = true,
            Updated = false,
            Message = $"已拉取 {remoteRef}，但更新本地 {target} 失败: {bfErr.Trim()}",
        };
    }

    private static async Task TryFastForwardCurrentBranchAsync(string gitRoot, string targetRef, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetRef) || targetRef == "HEAD")
        {
            return;
        }

        var (cntCode, cntOut, _) = await RunGitAsync(gitRoot, ["rev-list", "--left-right", "--count", $"HEAD...{targetRef}"], ct);
        if (cntCode != 0)
        {
            return;
        }

        var parts = cntOut.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[0], out var ahead) && int.TryParse(parts[1], out var behind) && ahead == 0 && behind > 0)
        {
            var (ffCode, _, _) = await RunGitAsync(gitRoot, ["merge", "--ff-only", targetRef], ct);
            if (ffCode == 0)
            {
                log?.Invoke($"√ 已顺便将本地主分支快进到最新 {targetRef}（+{behind} 个提交）");
            }
        }
    }

    public static async Task SwitchBranchAsync(string gitRoot, string branchName, CancellationToken ct = default)
    {
        var (code, _, stderr) = await RunGitAsync(gitRoot, ["checkout", branchName], ct);
        if (code != 0)
        {
            throw new InvalidOperationException($"切换到分支 {branchName} 失败: {stderr.Trim()}");
        }
    }

    public static async Task DiscardChangesAsync(
        string gitRoot,
        IReadOnlyList<GitChangedFile> files,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        if (files.Count == 0)
        {
            return;
        }

        var fullRoot = Path.GetFullPath(gitRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;

        var untrackedToDelete = new List<string>();
        var stagedAddedToRemove = new List<string>();
        var trackedToRestore = new List<string>();

        foreach (var f in files)
        {
            var code = f.StatusCode.Trim();
            if (code == "??")
            {
                untrackedToDelete.Add(f.RelativePath);
            }
            else if (code is "A" or "AM" or "AD")
            {
                stagedAddedToRemove.Add(f.RelativePath);
            }
            else
            {
                trackedToRestore.Add(f.RelativePath);
            }
        }

        // 1. Unstage & restore tracked files back to HEAD
        if (trackedToRestore.Count > 0)
        {
            var resetArgs = new List<string> { "reset", "-q", "HEAD", "--" };
            resetArgs.AddRange(trackedToRestore);
            await RunGitAsync(gitRoot, resetArgs, ct);

            var coArgs = new List<string> { "checkout", "HEAD", "--" };
            coArgs.AddRange(trackedToRestore);
            var (coCode, _, coErr) = await RunGitAsync(gitRoot, coArgs, ct);
            if (coCode != 0)
            {
                throw new InvalidOperationException($"还原已修改文件失败: {coErr.Trim()}");
            }

            foreach (var rel in trackedToRestore)
            {
                log?.Invoke($"  ↺ 已还原 {rel}");
            }
        }

        // 2. Unstage & delete newly added staged files
        if (stagedAddedToRemove.Count > 0)
        {
            var resetArgs = new List<string> { "reset", "-q", "HEAD", "--" };
            resetArgs.AddRange(stagedAddedToRemove);
            await RunGitAsync(gitRoot, resetArgs, ct);

            foreach (var rel in stagedAddedToRemove)
            {
                DeleteSafeInsideRoot(fullRoot, gitRoot, rel, log);
            }
        }

        // 3. Delete untracked files directly on disk
        foreach (var rel in untrackedToDelete)
        {
            DeleteSafeInsideRoot(fullRoot, gitRoot, rel, log);
        }
    }

    private static void DeleteSafeInsideRoot(string fullRootWithSep, string gitRoot, string relativePath, Action<string>? log)
    {
        var fullPath = Path.GetFullPath(Path.Combine(gitRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"拒绝删除仓库外路径: {relativePath}");
        }

        if (File.Exists(fullPath))
        {
            File.Delete(fullPath);
            log?.Invoke($"  × 已删除新增文件 {relativePath}");
        }
        else if (Directory.Exists(fullPath))
        {
            Directory.Delete(fullPath, recursive: true);
            log?.Invoke($"  × 已删除新增目录 {relativePath}");
        }
    }

    public static async Task<bool> LocalBranchExistsAsync(string gitRoot, string branchName, CancellationToken ct = default)
    {
        var (code, _, _) = await RunGitAsync(gitRoot, ["rev-parse", "--verify", "--quiet", $"refs/heads/{branchName}"], ct);
        return code == 0;
    }

    public static async Task<int> CountUncommittedChangesAsync(string gitRoot, CancellationToken ct = default)
    {
        var (code, stdout, _) = await RunGitAsync(gitRoot, ["-c", "core.quotepath=false", "status", "--porcelain", "-uall"], ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return 0;
        }

        return stdout.Replace("\r\n", "\n")
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     .Count(l => l.Length >= 4);
    }

    public static async Task StashWorkingTreeAsync(string gitRoot, string message, Action<string>? log = null, CancellationToken ct = default)
    {
        var (code, stdout, stderr) = await RunGitAsync(gitRoot, ["stash", "push", "-u", "-m", message], ct);
        if (code != 0)
        {
            throw new InvalidOperationException($"暂存本地未提交改动失败: {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}");
        }

        log?.Invoke($"√ 已通过 git stash 暂存未提交改动: {message}");
    }

    public static async Task<string> CheckoutPrBranchAsync(
        string gitRoot,
        string headOwner,
        string headRepo,
        string headBranch,
        string? token,
        Action<string>? log = null,
        CancellationToken ct = default,
        string? remoteUrlOverride = null)
    {
        if (string.IsNullOrWhiteSpace(remoteUrlOverride)
            && (string.IsNullOrWhiteSpace(headOwner) || string.IsNullOrWhiteSpace(headRepo)))
        {
            throw new InvalidOperationException("PR 源分支仓库信息不完整，无法检出。");
        }

        if (string.IsNullOrWhiteSpace(headBranch))
        {
            throw new InvalidOperationException("PR 源分支名称为空，无法检出。");
        }

        var fetchUrl = !string.IsNullOrWhiteSpace(remoteUrlOverride)
            ? remoteUrlOverride
            : $"https://github.com/{headOwner}/{headRepo}.git";
        log?.Invoke($"正在拉取 PR 分支 {headOwner}/{headRepo}:{headBranch} ...");

        var fetchArgs = new List<string>();
        AppendProxyArgs(fetchArgs);
        fetchArgs.AddRange(["fetch", fetchUrl, $"refs/heads/{headBranch}"]);
        var authToken = string.IsNullOrWhiteSpace(remoteUrlOverride) ? token : null;
        var (fCode, _, fErr) = await RunGitAsync(gitRoot, fetchArgs, ct, authToken: authToken, timeout: TimeSpan.FromSeconds(120));
        if (fCode != 0)
        {
            throw new InvalidOperationException($"拉取 PR 分支 {headBranch} 失败: {Sanitize(fErr, token)}");
        }

        var (_, curBranchOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--abbrev-ref", "HEAD"], ct);
        var currentBranch = curBranchOut.Trim();
        var alreadyOnBranch = string.Equals(currentBranch, headBranch, StringComparison.Ordinal);
        var localExists = await LocalBranchExistsAsync(gitRoot, headBranch, ct);

        if (!localExists)
        {
            log?.Invoke($"创建并切换到本地 PR 分支: {headBranch} ...");
            var (coCode, _, coErr) = await RunGitAsync(gitRoot, ["checkout", "-b", headBranch, "FETCH_HEAD"], ct);
            if (coCode != 0)
            {
                throw new InvalidOperationException($"检出 PR 分支 {headBranch} 失败: {coErr.Trim()}");
            }
        }
        else
        {
            var (cntCode, cntOut, _) = await RunGitAsync(gitRoot, ["rev-list", "--left-right", "--count", $"refs/heads/{headBranch}...FETCH_HEAD"], ct);
            var ahead = 0;
            var behind = 0;
            if (cntCode == 0)
            {
                var parts = cntOut.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    int.TryParse(parts[0], out ahead);
                    int.TryParse(parts[1], out behind);
                }
            }

            if (ahead > 0 && behind > 0)
            {
                throw new InvalidOperationException(
                    $"本地分支 {headBranch} 与远端 PR 分支已发生分叉（本地领先 {ahead} 个提交、落后 {behind} 个提交），请先手动处理冲突后再检出。");
            }

            if (alreadyOnBranch)
            {
                if (ahead == 0 && behind > 0)
                {
                    var (ffCode, _, ffErr) = await RunGitAsync(gitRoot, ["merge", "--ff-only", "FETCH_HEAD"], ct);
                    if (ffCode != 0)
                    {
                        throw new InvalidOperationException($"快进更新 PR 分支 {headBranch} 失败: {ffErr.Trim()}");
                    }

                    log?.Invoke($"√ 已快进同步远端 PR 分支最新提交（+{behind} 个提交）。");
                }
                else if (ahead > 0)
                {
                    log?.Invoke($"! 本地 PR 分支 {headBranch} 领先远端 {ahead} 个提交，已保留本地提交。");
                }
            }
            else if (ahead == 0)
            {
                log?.Invoke($"切换到并同步本地 PR 分支: {headBranch} ...");
                var (coCode, _, coErr) = await RunGitAsync(gitRoot, ["checkout", "-B", headBranch, "FETCH_HEAD"], ct);
                if (coCode != 0)
                {
                    throw new InvalidOperationException($"切换到 PR 分支 {headBranch} 失败: {coErr.Trim()}");
                }
            }
            else
            {
                log?.Invoke($"切换到本地 PR 分支 {headBranch}（保留本地领先的 {ahead} 个提交）...");
                var (coCode, _, coErr) = await RunGitAsync(gitRoot, ["checkout", headBranch], ct);
                if (coCode != 0)
                {
                    throw new InvalidOperationException($"切换到 PR 分支 {headBranch} 失败: {coErr.Trim()}");
                }
            }
        }

        var (_, shaOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--short", "HEAD"], ct);
        var sha = shaOut.Trim();
        log?.Invoke($"√ 已就绪，当前位于 PR 分支 {headBranch}（{sha}）");
        return sha;
    }

    public static async Task<string> CommitAndPushToExistingPrBranchAsync(
        string gitRoot,
        string expectedPrBranch,
        string baseBranch,
        IReadOnlyList<string> filesToCommit,
        string commitMessage,
        string pushOwner,
        string pushRepo,
        string token,
        string? authorName,
        string? authorEmail,
        bool switchBackAfterPush,
        Action<string>? log = null,
        CancellationToken ct = default,
        string? remoteUrlOverride = null)
    {
        if (filesToCommit.Count == 0)
        {
            throw new InvalidOperationException("请至少勾选一个要提交的文件。");
        }

        var (_, curBranchOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--abbrev-ref", "HEAD"], ct);
        var currentBranch = curBranchOut.Trim();
        if (!string.Equals(currentBranch, expectedPrBranch, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"当前本地分支为 {currentBranch}，与正在编辑的 PR 分支 {expectedPrBranch} 不一致。\n请先重新点击「继续修改此 PR」检出对应分支。");
        }

        var authorCfgArgs = await BuildAuthorConfigArgsAsync(gitRoot, authorName, authorEmail, ct);
        await RunGitAsync(gitRoot, ["reset", "--quiet"], ct);

        log?.Invoke($"暂存 {filesToCommit.Count} 个文件到 PR 分支 {expectedPrBranch} ...");
        var addArgs = new List<string> { "add", "-A", "--" };
        addArgs.AddRange(filesToCommit);
        var (addCode, _, addErr) = await RunGitAsync(gitRoot, addArgs, ct);
        if (addCode != 0)
        {
            throw new InvalidOperationException($"git add 失败: {addErr.Trim()}");
        }

        var (diffCode, _, _) = await RunGitAsync(gitRoot, ["diff", "--cached", "--quiet"], ct);
        if (diffCode == 0)
        {
            throw new InvalidOperationException("所选文件与当前 PR 分支无实际差异，无法创建空提交。");
        }

        var commitArgs = new List<string>(authorCfgArgs) { "commit", "-m", commitMessage };
        log?.Invoke($"追加 Commit 到 PR 分支 ({expectedPrBranch}): {commitMessage}");
        var (cmCode, cmOut, cmErr) = await RunGitAsync(gitRoot, commitArgs, ct);
        if (cmCode != 0)
        {
            throw new InvalidOperationException($"git commit 失败: {(string.IsNullOrWhiteSpace(cmErr) ? cmOut : cmErr).Trim()}");
        }

        var (_, hashOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--short", "HEAD"], ct);
        var commitHash = hashOut.Trim();
        log?.Invoke($"√ 已提交 {commitHash}（PR 分支: {expectedPrBranch}）");

        try
        {
            await PushHeadToBranchAsync(gitRoot, expectedPrBranch, pushOwner, pushRepo, token, log, ct, remoteUrlOverride);
        }
        catch
        {
            // Roll back the unpushed local commit while preserving all working tree edits so user can safely retry
            await RunGitAsync(gitRoot, ["reset", "--mixed", "HEAD~1"], ct);
            throw;
        }

        if (switchBackAfterPush)
        {
            var cleanBase = string.IsNullOrWhiteSpace(baseBranch) ? "master" : baseBranch.Trim();
            var remainingDirty = await CountUncommittedChangesAsync(gitRoot, ct);
            if (remainingDirty > 0)
            {
                log?.Invoke($"! 工作区仍有 {remainingDirty} 个未勾选的本地修改，暂保留在 {expectedPrBranch} 分支不自动切回。");
            }
            else if (await LocalBranchExistsAsync(gitRoot, cleanBase, ct))
            {
                var (backCode, _, backErr) = await RunGitAsync(gitRoot, ["checkout", cleanBase], ct);
                if (backCode == 0)
                {
                    log?.Invoke($"√ 已自动切回主分支: {cleanBase}");
                }
                else
                {
                    log?.Invoke($"! 切回主分支 {cleanBase} 失败（当前仍在 {expectedPrBranch}）: {backErr.Trim()}");
                }
            }
        }

        return commitHash;
    }

    private static async Task<string> ResolveCleanBaseRefAsync(
        string gitRoot,
        string baseBranch,
        string? token,
        Action<string>? log,
        CancellationToken ct)
    {
        var target = string.IsNullOrWhiteSpace(baseBranch) ? "master" : baseBranch.Trim();

        // 1. Prefer upstream/<baseBranch> (fetch latest best-effort so PR is always cleanly based on upstream)
        var (hasUp, _, _) = await RunGitAsync(gitRoot, ["remote", "get-url", "upstream"], ct);
        if (hasUp == 0)
        {
            try
            {
                log?.Invoke($"同步上游基线 upstream/{target} ...");
                var fetchArgs = new List<string>();
                AppendProxyArgs(fetchArgs);
                fetchArgs.AddRange(["fetch", "upstream", target]);
                var (fCode, _, fErr) = await RunGitAsync(gitRoot, fetchArgs, ct, authToken: token, timeout: TimeSpan.FromSeconds(120));
                if (fCode != 0)
                {
                    log?.Invoke($"! 拉取 upstream/{target} 未成功（将使用本地已有基线）: {Sanitize(fErr, token)}");
                }
            }
            catch
            {
                // best effort
            }

            var (upRefCode, _, _) = await RunGitAsync(gitRoot, ["rev-parse", "--verify", "--quiet", $"refs/remotes/upstream/{target}"], ct);
            if (upRefCode == 0)
            {
                return $"upstream/{target}";
            }
        }

        // 2. Fallback to local <baseBranch> (if it exists)
        if (await LocalBranchExistsAsync(gitRoot, target, ct))
        {
            return target;
        }

        // 3. Fallback to origin/<baseBranch>
        var (orRefCode, _, _) = await RunGitAsync(gitRoot, ["rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{target}"], ct);
        if (orRefCode == 0)
        {
            return $"origin/{target}";
        }

        return "HEAD";
    }

    private static async Task<List<string>> BuildAuthorConfigArgsAsync(string gitRoot, string? authorName, string? authorEmail, CancellationToken ct)
    {
        var args = new List<string>();
        var (_, nameOut, _) = await RunGitAsync(gitRoot, ["config", "user.name"], ct);
        var (_, emailOut, _) = await RunGitAsync(gitRoot, ["config", "user.email"], ct);

        if (string.IsNullOrWhiteSpace(nameOut) && !string.IsNullOrWhiteSpace(authorName))
        {
            args.Add("-c");
            args.Add($"user.name={authorName}");
        }

        if (string.IsNullOrWhiteSpace(emailOut) && !string.IsNullOrWhiteSpace(authorEmail))
        {
            args.Add("-c");
            args.Add($"user.email={authorEmail}");
        }

        return args;
    }

    public static async Task<(string BranchUsed, string CommitHash)> CommitAndPushAsync(
        string gitRoot,
        string originalBranch,
        string baseBranch,
        string targetBranch,
        bool autoCreateBranch,
        IReadOnlyList<string> filesToCommit,
        string commitMessage,
        string pushOwner,
        string pushRepo,
        string token,
        string? authorName,
        string? authorEmail,
        bool switchBackAfterPush,
        Action<string>? log = null,
        CancellationToken ct = default,
        string? remoteUrlOverride = null)
    {
        if (filesToCommit.Count == 0)
        {
            throw new InvalidOperationException("请至少勾选一个要提交的文件。");
        }

        var cleanBaseBranch = string.IsNullOrWhiteSpace(baseBranch) ? "master" : baseBranch.Trim();
        var authorCfgArgs = await BuildAuthorConfigArgsAsync(gitRoot, authorName, authorEmail, ct);

        // Always clear any leftover staged files in the index so ONLY filesToCommit are included
        await RunGitAsync(gitRoot, ["reset", "--quiet"], ct);

        if (autoCreateBranch)
        {
            var (existsCode, _, _) = await RunGitAsync(gitRoot, ["rev-parse", "--verify", "--quiet", $"refs/heads/{targetBranch}"], ct);
            if (existsCode == 0)
            {
                targetBranch = $"{targetBranch}-{DateTime.Now:MMddHHmmss}";
                log?.Invoke($"! 本地已存在同名分支，自动改用分支名: {targetBranch}");
            }

            var baseRef = await ResolveCleanBaseRefAsync(gitRoot, cleanBaseBranch, token, log, ct);
            var (_, headShaOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "HEAD"], ct);
            var (_, baseShaOut, _) = await RunGitAsync(gitRoot, ["rev-parse", baseRef], ct);
            var headSha = headShaOut.Trim();
            var baseSha = baseShaOut.Trim();

            if (!string.Equals(headSha, baseSha, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(baseSha))
            {
                // Current HEAD differs from clean base (e.g. left on a previous PR branch or behind upstream/master).
                // Isolate ONLY filesToCommit as a temp commit on detached HEAD, then cherry-pick cleanly onto baseRef!
                var reasonText = string.Equals(originalBranch, cleanBaseBranch, StringComparison.OrdinalIgnoreCase)
                    ? $"检测到本地主分支 ({originalBranch}) 与最新基线 ({baseRef}) 存在差异，正在基于 {baseRef} 创建干净分支 {targetBranch} ..."
                    : $"检测到当前分支 ({originalBranch}) 与基线 ({baseRef}) 不同，正在自动剥离旧分支提交并基于 {baseRef} 创建干净分支 {targetBranch} ...";
                log?.Invoke(reasonText);
                return await CommitIsolatedOntoBaseAndPushAsync(
                    gitRoot,
                    originalBranch,
                    headSha,
                    cleanBaseBranch,
                    baseRef,
                    targetBranch,
                    filesToCommit,
                    commitMessage,
                    pushOwner,
                    pushRepo,
                    token,
                    authorCfgArgs,
                    switchBackAfterPush,
                    log,
                    ct,
                    remoteUrlOverride);
            }
        }

        // Fast path: either autoCreateBranch is off, or HEAD is already cleanly at baseRef
        var effectiveBranch = originalBranch;
        var switchedBranch = false;

        if (autoCreateBranch && !string.Equals(originalBranch, targetBranch, StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke($"创建并切换分支: {targetBranch} ...");
            var (coCode, _, coErr) = await RunGitAsync(gitRoot, ["checkout", "-b", targetBranch], ct);
            if (coCode != 0)
            {
                throw new InvalidOperationException($"创建分支失败: {coErr.Trim()}");
            }

            effectiveBranch = targetBranch;
            switchedBranch = true;
        }

        var pushSucceeded = false;
        var committedInFastPath = false;
        try
        {
            log?.Invoke($"暂存 {filesToCommit.Count} 个文件 ...");
            var addArgs = new List<string> { "add", "-A", "--" };
            addArgs.AddRange(filesToCommit);
            var (addCode, _, addErr) = await RunGitAsync(gitRoot, addArgs, ct);
            if (addCode != 0)
            {
                throw new InvalidOperationException($"git add 失败: {addErr.Trim()}");
            }

            var (diffCode, _, _) = await RunGitAsync(gitRoot, ["diff", "--cached", "--quiet"], ct);
            if (diffCode == 0)
            {
                throw new InvalidOperationException("所选文件与当前分支无实际差异，无法创建空提交。");
            }

            var commitArgs = new List<string>(authorCfgArgs) { "commit", "-m", commitMessage };
            log?.Invoke($"提交 Commit: {commitMessage}");
            var (cmCode, cmOut, cmErr) = await RunGitAsync(gitRoot, commitArgs, ct);
            if (cmCode != 0)
            {
                throw new InvalidOperationException($"git commit 失败: {(string.IsNullOrWhiteSpace(cmErr) ? cmOut : cmErr).Trim()}");
            }

            committedInFastPath = true;
            var (_, hashOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--short", "HEAD"], ct);
            var commitHash = hashOut.Trim();
            log?.Invoke($"√ 已提交 {commitHash}（分支: {effectiveBranch}）");

            await PushHeadToBranchAsync(gitRoot, effectiveBranch, pushOwner, pushRepo, token, log, ct, remoteUrlOverride);
            pushSucceeded = true;
            return (effectiveBranch, commitHash);
        }
        catch
        {
            if (switchedBranch && !string.IsNullOrWhiteSpace(originalBranch) && originalBranch != "HEAD")
            {
                await RunGitAsync(gitRoot, ["reset", "--quiet"], ct);
                if (committedInFastPath)
                {
                    var (_, failedShaOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "HEAD"], ct);
                    var failedSha = failedShaOut.Trim();
                    await RunGitAsync(gitRoot, ["checkout", originalBranch], ct);
                    if (!string.IsNullOrWhiteSpace(failedSha))
                    {
                        await RunGitAsync(gitRoot, ["cherry-pick", "--no-commit", failedSha], ct);
                        await RunGitAsync(gitRoot, ["reset", "--quiet"], ct);
                    }
                }
                else
                {
                    await RunGitAsync(gitRoot, ["checkout", originalBranch], ct);
                }

                await RunGitAsync(gitRoot, ["branch", "-D", effectiveBranch], ct);
            }

            throw;
        }
        finally
        {
            if (pushSucceeded && switchedBranch && switchBackAfterPush)
            {
                var hasLocalBase = await LocalBranchExistsAsync(gitRoot, cleanBaseBranch, ct);
                var returnBranch = hasLocalBase
                    ? cleanBaseBranch
                    : (!string.IsNullOrWhiteSpace(originalBranch) && originalBranch != "HEAD" ? originalBranch : null);

                if (returnBranch is not null)
                {
                    var (backCode, _, backErr) = await RunGitAsync(gitRoot, ["checkout", returnBranch], ct);
                    if (backCode == 0)
                    {
                        log?.Invoke($"√ 已自动切回分支: {returnBranch}");
                    }
                    else
                    {
                        log?.Invoke($"! 切回分支 {returnBranch} 失败（当前仍在 {effectiveBranch}）: {backErr.Trim()}");
                    }
                }
            }
        }
    }

    private static async Task<(string BranchUsed, string CommitHash)> CommitIsolatedOntoBaseAndPushAsync(
        string gitRoot,
        string originalBranch,
        string originalHeadSha,
        string cleanBaseBranch,
        string baseRef,
        string targetBranch,
        IReadOnlyList<string> filesToCommit,
        string commitMessage,
        string pushOwner,
        string pushRepo,
        string token,
        List<string> authorCfgArgs,
        bool switchBackAfterPush,
        Action<string>? log,
        CancellationToken ct,
        string? remoteUrlOverride = null)
    {
        var origReturnTarget = !string.IsNullOrWhiteSpace(originalBranch) && originalBranch != "HEAD"
            ? originalBranch
            : originalHeadSha;

        // 1. Detach at current HEAD so originalBranch ref is never mutated
        var (detCode, _, detErr) = await RunGitAsync(gitRoot, ["checkout", "--detach", "HEAD"], ct);
        if (detCode != 0)
        {
            throw new InvalidOperationException($"准备隔离提交失败: {detErr.Trim()}");
        }

        string? tempCommitSha = null;
        var stashedUnselected = false;
        var createdTargetBranch = false;

        try
        {
            // 2. Stage ONLY filesToCommit and record a temporary commit on detached HEAD
            log?.Invoke($"暂存 {filesToCommit.Count} 个选中文件 ...");
            var addArgs = new List<string> { "add", "-A", "--" };
            addArgs.AddRange(filesToCommit);
            var (addCode, _, addErr) = await RunGitAsync(gitRoot, addArgs, ct);
            if (addCode != 0)
            {
                throw new InvalidOperationException($"git add 失败: {addErr.Trim()}");
            }

            var (diffCode, _, _) = await RunGitAsync(gitRoot, ["diff", "--cached", "--quiet"], ct);
            if (diffCode == 0)
            {
                throw new InvalidOperationException("所选文件与当前分支无实际差异，无法创建空提交。");
            }

            var tempCommitArgs = new List<string>(authorCfgArgs) { "commit", "-m", commitMessage };
            var (cmCode, cmOut, cmErr) = await RunGitAsync(gitRoot, tempCommitArgs, ct);
            if (cmCode != 0)
            {
                throw new InvalidOperationException($"创建临时提交失败: {(string.IsNullOrWhiteSpace(cmErr) ? cmOut : cmErr).Trim()}");
            }

            var (_, tempShaOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "HEAD"], ct);
            tempCommitSha = tempShaOut.Trim();

            // 3. Stash any remaining unselected dirty files so checkout to baseRef never fails or loses them
            var (_, statusOut, _) = await RunGitAsync(gitRoot, ["status", "--porcelain", "-uall"], ct);
            if (!string.IsNullOrWhiteSpace(statusOut))
            {
                var (stCode, _, stErr) = await RunGitAsync(gitRoot, ["stash", "push", "-u", "-m", "vpktoconfigs-preserve-unselected"], ct);
                if (stCode != 0)
                {
                    throw new InvalidOperationException($"暂存未勾选文件失败: {stErr.Trim()}");
                }

                stashedUnselected = true;
            }

            // 4. Create brand-new targetBranch directly from clean baseRef (zero old PR commits!)
            log?.Invoke($"基于 {baseRef} 创建干净分支: {targetBranch} ...");
            var (coCode, _, coErr) = await RunGitAsync(gitRoot, ["checkout", "-b", targetBranch, baseRef], ct);
            if (coCode != 0)
            {
                throw new InvalidOperationException($"基于 {baseRef} 创建分支失败: {coErr.Trim()}");
            }

            createdTargetBranch = true;

            // 5. Cherry-pick ONLY the user's selected edits onto clean baseRef
            log?.Invoke($"将本次修改应用到 {targetBranch} ...");
            var cpArgs = new List<string>(authorCfgArgs) { "cherry-pick", tempCommitSha };
            var (cpCode, cpOut, cpErr) = await RunGitAsync(gitRoot, cpArgs, ct);
            if (cpCode != 0)
            {
                var unmergedFiles = await GetUnmergedFilesAsync(gitRoot, ct);
                var conflictDetails = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                // Attempt lossless key-level 3-way JSON merge for maps.json / mappers.json
                foreach (var relPath in unmergedFiles)
                {
                    var fileName = Path.GetFileName(relPath);
                    if (string.Equals(fileName, "maps.json", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fileName, "mappers.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var (resolved, mergedKeys, collidingKeys) = await TryAutoMergeJsonMapConflictAsync(gitRoot, relPath, ct);
                        if (resolved)
                        {
                            var keyList = mergedKeys.Count > 0 ? $"（保留上游最新条目并合并: {string.Join(", ", mergedKeys)}）" : string.Empty;
                            log?.Invoke($"√ 已自动按 JSON 键名无损合并冲突文件: {relPath}{keyList}");
                        }
                        else if (collidingKeys.Count > 0)
                        {
                            conflictDetails[relPath] = $"同条目冲突: {string.Join(", ", collidingKeys)}";
                        }
                    }
                }

                var remainingConflicts = await GetUnmergedFilesAsync(gitRoot, ct);
                if (unmergedFiles.Count > 0 && remainingConflicts.Count == 0)
                {
                    // All conflicted files were cleanly auto-resolved -> continue cherry-pick non-interactively
                    var (emptyDiffCode, _, _) = await RunGitAsync(gitRoot, ["diff", "--cached", "--quiet"], ct);
                    if (emptyDiffCode == 0)
                    {
                        await RunGitAsync(gitRoot, ["cherry-pick", "--abort"], ct);
                        throw new InvalidOperationException($"本次修改的内容与最新基线 {baseRef} 已完全一致，无需重复提交。");
                    }

                    var contArgs = new List<string>(authorCfgArgs) { "-c", "core.editor=true", "cherry-pick", "--continue" };
                    var (contCode, contOut, contErr) = await RunGitAsync(gitRoot, contArgs, ct);
                    if (contCode != 0)
                    {
                        var contConflicts = await GetUnmergedFilesAsync(gitRoot, ct);
                        await RunGitAsync(gitRoot, ["cherry-pick", "--abort"], ct);
                        throw new InvalidOperationException(await BuildCherryPickConflictMessageAsync(
                            gitRoot, originalBranch, originalHeadSha, cleanBaseBranch, baseRef,
                            contConflicts.Count > 0 ? contConflicts : unmergedFiles,
                            conflictDetails,
                            string.IsNullOrWhiteSpace(contErr) ? contOut : contErr,
                            ct));
                    }
                }
                else
                {
                    var reportFiles = remainingConflicts.Count > 0 ? remainingConflicts : unmergedFiles;
                    await RunGitAsync(gitRoot, ["cherry-pick", "--abort"], ct);
                    throw new InvalidOperationException(await BuildCherryPickConflictMessageAsync(
                        gitRoot, originalBranch, originalHeadSha, cleanBaseBranch, baseRef,
                        reportFiles,
                        conflictDetails,
                        string.IsNullOrWhiteSpace(cpErr) ? cpOut : cpErr,
                        ct));
                }
            }

            var (_, hashOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--short", "HEAD"], ct);
            var commitHash = hashOut.Trim();
            log?.Invoke($"√ 已在干净基线 {baseRef} 上提交 {commitHash}（分支: {targetBranch}）");

            // 6. Push clean branch to fork
            await PushHeadToBranchAsync(gitRoot, targetBranch, pushOwner, pushRepo, token, log, ct, remoteUrlOverride);

            // 7. Return cleanly to baseBranch (or originalBranch if unselected files were stashed)
            if (switchBackAfterPush)
            {
                var hasLocalBase = await LocalBranchExistsAsync(gitRoot, cleanBaseBranch, ct);
                if (!stashedUnselected && hasLocalBase)
                {
                    var (backCode, _, backErr) = await RunGitAsync(gitRoot, ["checkout", cleanBaseBranch], ct);
                    if (backCode == 0)
                    {
                        var extra = !string.Equals(originalBranch, cleanBaseBranch, StringComparison.OrdinalIgnoreCase)
                            ? $"（已自动离开旧分支 {originalBranch}）"
                            : string.Empty;
                        log?.Invoke($"√ 已自动切回主分支: {cleanBaseBranch}{extra}");
                        await TryFastForwardCurrentBranchAsync(gitRoot, baseRef, log, ct);
                    }
                    else
                    {
                        log?.Invoke($"! 切回主分支 {cleanBaseBranch} 失败（当前仍在 {targetBranch}）: {backErr.Trim()}");
                    }
                }
                else
                {
                    var (backCode, _, backErr) = await RunGitAsync(gitRoot, ["checkout", origReturnTarget], ct);
                    if (backCode == 0)
                    {
                        log?.Invoke($"√ 已切回分支: {origReturnTarget}");
                        if (stashedUnselected)
                        {
                            await RunGitAsync(gitRoot, ["stash", "pop"], ct);
                            log?.Invoke("√ 已恢复未勾选的本地修改。");
                        }
                    }
                    else
                    {
                        log?.Invoke($"! 切回分支 {origReturnTarget} 失败: {backErr.Trim()}");
                    }
                }
            }
            else if (stashedUnselected)
            {
                await RunGitAsync(gitRoot, ["stash", "pop"], ct);
            }

            return (targetBranch, commitHash);
        }
        catch
        {
            // Full lossless rollback back to originalBranch with user's edits restored in working tree
            await RunGitAsync(gitRoot, ["cherry-pick", "--abort"], ct);
            await RunGitAsync(gitRoot, ["reset", "--quiet"], ct);
            await RunGitAsync(gitRoot, ["checkout", origReturnTarget], ct);

            if (tempCommitSha is not null)
            {
                await RunGitAsync(gitRoot, ["cherry-pick", "--no-commit", tempCommitSha], ct);
                await RunGitAsync(gitRoot, ["reset", "--quiet"], ct);
            }

            if (stashedUnselected)
            {
                await RunGitAsync(gitRoot, ["stash", "pop"], ct);
            }

            if (createdTargetBranch)
            {
                await RunGitAsync(gitRoot, ["branch", "-D", targetBranch], ct);
            }

            throw;
        }
    }

    private static async Task<List<string>> GetUnmergedFilesAsync(string gitRoot, CancellationToken ct)
    {
        var (code, stdout, _) = await RunGitAsync(gitRoot, ["-c", "core.quotepath=false", "diff", "--name-only", "--diff-filter=U"], ct);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        return stdout.Replace("\r\n", "\n")
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                     .Select(l => l.Trim().Trim('"'))
                     .Where(l => !string.IsNullOrWhiteSpace(l))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .ToList();
    }

    private static async Task<string> BuildCherryPickConflictMessageAsync(
        string gitRoot,
        string originalBranch,
        string originalHeadSha,
        string cleanBaseBranch,
        string baseRef,
        IReadOnlyList<string> conflictedFiles,
        IReadOnlyDictionary<string, string> conflictDetails,
        string rawGitError,
        CancellationToken ct)
    {
        var ahead = 0;
        var behind = 0;
        var (cntCode, cntOut, _) = await RunGitAsync(gitRoot, ["rev-list", "--left-right", "--count", $"{originalHeadSha}...{baseRef}"], ct);
        if (cntCode == 0)
        {
            var parts = cntOut.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                int.TryParse(parts[0], out ahead);
                int.TryParse(parts[1], out behind);
            }
        }

        var onBaseBranch = string.Equals(originalBranch, cleanBaseBranch, StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder();

        if (onBaseBranch)
        {
            if (behind > 0 && ahead == 0)
            {
                sb.AppendLine($"本地主分支 ({originalBranch}) 落后于上游基线 {baseRef}（落后 {behind} 个提交），且上游新提交与本次修改存在内容冲突。");
            }
            else if (behind > 0 || ahead > 0)
            {
                sb.AppendLine($"本地主分支 ({originalBranch}) 与目标基线 {baseRef} 存在提交差异（领先 {ahead} / 落后 {behind}），且存在内容冲突。");
            }
            else
            {
                sb.AppendLine($"本次修改与目标基线 {baseRef} 存在内容冲突，无法自动应用。");
            }
        }
        else
        {
            sb.AppendLine($"当前仓库位于分支 {originalBranch}（非主分支 {cleanBaseBranch}），本次修改与目标基线 {baseRef} 存在内容冲突，无法自动剥离旧分支提交。");
        }

        if (conflictedFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"冲突文件（{conflictedFiles.Count} 个）：");
            foreach (var file in conflictedFiles)
            {
                if (conflictDetails.TryGetValue(file, out var note) && !string.IsNullOrWhiteSpace(note))
                {
                    sb.AppendLine($"  • {file}（{note}）");
                }
                else
                {
                    sb.AppendLine($"  • {file}");
                }
            }
        }

        sb.AppendLine();
        if (onBaseBranch)
        {
            sb.Append($"处理建议：请先备份或丢弃上述冲突文件的本地改动 → 点击右上角「同步上游」更新本地 {cleanBaseBranch} 至最新 → 重新修改后再提交 PR。");
        }
        else
        {
            sb.Append($"处理建议：请先点击「切回 {cleanBaseBranch}」并点击「同步上游」更新至最新后再进行修改和提交。");
        }

        if (conflictedFiles.Count == 0 && !string.IsNullOrWhiteSpace(rawGitError))
        {
            sb.AppendLine();
            sb.Append($"详情: {rawGitError.Trim()}");
        }

        return sb.ToString().TrimEnd();
    }

    private static async Task<(bool Resolved, List<string> MergedKeys, List<string> CollidingKeys)> TryAutoMergeJsonMapConflictAsync(
        string gitRoot,
        string relativePath,
        CancellationToken ct)
    {
        var gitPath = relativePath.Replace('\\', '/');
        var (c1, baseText, _) = await RunGitAsync(gitRoot, ["show", $":1:{gitPath}"], ct);
        var (c2, oursText, _) = await RunGitAsync(gitRoot, ["show", $":2:{gitPath}"], ct);
        var (c3, theirsText, _) = await RunGitAsync(gitRoot, ["show", $":3:{gitPath}"], ct);

        if (c1 != 0 || c2 != 0 || c3 != 0
            || string.IsNullOrWhiteSpace(baseText)
            || string.IsNullOrWhiteSpace(oursText)
            || string.IsNullOrWhiteSpace(theirsText))
        {
            return (false, [], []);
        }

        var (ok, mergedText, mergedKeys, collidingKeys) = TryMergeJsonMapThreeWay(baseText, oursText, theirsText);
        if (!ok || mergedText is null)
        {
            return (false, [], collidingKeys);
        }

        var fullPath = PathSafety.EnsureInsideRoot(
            gitRoot,
            Path.Combine(gitRoot, gitPath.Replace('/', Path.DirectorySeparatorChar)),
            gitPath);
        File.WriteAllText(fullPath, mergedText, new UTF8Encoding(false));

        var (addCode, _, _) = await RunGitAsync(gitRoot, ["add", "--", gitPath], ct);
        return addCode == 0
            ? (true, mergedKeys, [])
            : (false, [], []);
    }

    internal static (bool Success, string? MergedText, List<string> MergedKeys, List<string> CollidingKeys) TryMergeJsonMapThreeWay(
        string baseText,
        string oursText,
        string theirsText)
    {
        var mergedKeys = new List<string>();
        var collidingKeys = new List<string>();

        try
        {
            using var baseDoc = JsonDocument.Parse(baseText);
            using var oursDoc = JsonDocument.Parse(oursText);
            using var theirsDoc = JsonDocument.Parse(theirsText);

            if (baseDoc.RootElement.ValueKind != JsonValueKind.Object
                || oursDoc.RootElement.ValueKind != JsonValueKind.Object
                || theirsDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (false, null, [], []);
            }

            var baseMap = ReadTopLevelJsonMap(baseDoc.RootElement);
            var oursMap = ReadTopLevelJsonMap(oursDoc.RootElement);
            var theirsMap = ReadTopLevelJsonMap(theirsDoc.RootElement);

            var addedOrUpdated = new List<string>();
            var deleted = new List<string>();

            // 1. Identify user's key-level delta (theirs vs base) and detect true key-level collisions with ours
            foreach (var (key, theirsVal) in theirsMap)
            {
                var inBase = baseMap.TryGetValue(key, out var baseVal);
                if (!inBase)
                {
                    // User added this key
                    if (oursMap.TryGetValue(key, out var oursVal))
                    {
                        if (!JsonElement.DeepEquals(oursVal, theirsVal))
                        {
                            collidingKeys.Add(key);
                        }
                    }
                    else
                    {
                        addedOrUpdated.Add(key);
                    }
                }
                else if (!JsonElement.DeepEquals(baseVal, theirsVal))
                {
                    // User modified this key
                    if (!oursMap.TryGetValue(key, out var oursVal))
                    {
                        collidingKeys.Add(key); // upstream deleted while user modified
                    }
                    else if (!JsonElement.DeepEquals(baseVal, oursVal) && !JsonElement.DeepEquals(oursVal, theirsVal))
                    {
                        collidingKeys.Add(key); // both upstream and user modified same key differently
                    }
                    else if (!JsonElement.DeepEquals(oursVal, theirsVal))
                    {
                        addedOrUpdated.Add(key);
                    }
                }
            }

            foreach (var (key, baseVal) in baseMap)
            {
                if (!theirsMap.ContainsKey(key))
                {
                    // User deleted this key
                    if (oursMap.TryGetValue(key, out var oursVal))
                    {
                        if (!JsonElement.DeepEquals(baseVal, oursVal))
                        {
                            collidingKeys.Add(key); // upstream modified while user deleted
                        }
                        else
                        {
                            deleted.Add(key);
                        }
                    }
                }
            }

            if (collidingKeys.Count > 0)
            {
                return (false, null, [], collidingKeys);
            }

            // 2. Apply user's delta surgically onto oursText (preserving upstream's exact formatting & ordering)
            var theirsBlocks = ParseTopLevelJsonLineBlocks(theirsText);
            var oursLines = oursText.Replace("\r\n", "\n").Split('\n').ToList();

            foreach (var key in deleted)
            {
                if (!RemoveTopLevelJsonEntry(oursLines, key))
                {
                    return (false, null, [], []);
                }

                mergedKeys.Add($"-{key}");
            }

            foreach (var key in addedOrUpdated)
            {
                if (!theirsBlocks.TryGetValue(key, out var rawBlock) || rawBlock.Count == 0)
                {
                    return (false, null, [], []);
                }

                if (!UpsertTopLevelJsonEntry(oursLines, key, rawBlock))
                {
                    return (false, null, [], []);
                }

                mergedKeys.Add(key);
            }

            var mergedText = string.Join('\n', oursLines);
            if (!mergedText.EndsWith('\n'))
            {
                mergedText += "\n";
            }

            // 3. Strictly verify final JSON parses cleanly and matches expected semantic merged map
            using var verifyDoc = JsonDocument.Parse(mergedText);
            if (verifyDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (false, null, [], []);
            }

            var verifiedMap = ReadTopLevelJsonMap(verifyDoc.RootElement);
            var expectedKeys = new HashSet<string>(oursMap.Keys, StringComparer.Ordinal);
            foreach (var k in deleted) expectedKeys.Remove(k);
            foreach (var k in addedOrUpdated) expectedKeys.Add(k);

            if (verifiedMap.Count != expectedKeys.Count)
            {
                return (false, null, [], []);
            }

            foreach (var k in expectedKeys)
            {
                if (!verifiedMap.TryGetValue(k, out var gotVal))
                {
                    return (false, null, [], []);
                }

                var expectedVal = addedOrUpdated.Contains(k) ? theirsMap[k] : oursMap[k];
                if (!JsonElement.DeepEquals(gotVal, expectedVal))
                {
                    return (false, null, [], []);
                }
            }

            return (true, mergedText, mergedKeys, []);
        }
        catch
        {
            return (false, null, [], collidingKeys);
        }
    }

    private static Dictionary<string, JsonElement> ReadTopLevelJsonMap(JsonElement rootObj)
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in rootObj.EnumerateObject())
        {
            dict[prop.Name] = prop.Value;
        }

        return dict;
    }

    private static readonly Regex TopLevelJsonKeyRegex = new(@"^  ""((?:[^""\\]|\\.)+)""\s*:\s*", RegexOptions.Compiled);

    private static Dictionary<string, List<string>> ParseTopLevelJsonLineBlocks(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var closeIndex = Array.FindLastIndex(lines, l => l.TrimEnd() == "}");
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (closeIndex <= 0)
        {
            return result;
        }

        var entries = FindTopLevelJsonEntries(lines, closeIndex);
        foreach (var (key, start, end) in entries)
        {
            var block = new List<string>(end - start + 1);
            for (var i = start; i <= end; i++)
            {
                block.Add(lines[i]);
            }

            // Normalize trailing comma off the last line of the extracted block
            block[^1] = StripTrailingComma(block[^1]);
            result[key] = block;
        }

        return result;
    }

    private static List<(string Key, int Start, int End)> FindTopLevelJsonEntries(IReadOnlyList<string> lines, int closeIndex)
    {
        var starts = new List<(string Key, int Start)>();
        for (var i = 0; i < closeIndex; i++)
        {
            var m = TopLevelJsonKeyRegex.Match(lines[i]);
            if (m.Success)
            {
                starts.Add((m.Groups[1].Value, i));
            }
        }

        var entries = new List<(string Key, int Start, int End)>(starts.Count);
        for (var idx = 0; idx < starts.Count; idx++)
        {
            var (key, start) = starts[idx];
            var limit = idx + 1 < starts.Count ? starts[idx + 1].Start : closeIndex;
            var end = limit - 1;
            while (end > start && string.IsNullOrWhiteSpace(lines[end]))
            {
                end--;
            }

            entries.Add((key, start, end));
        }

        return entries;
    }

    private static string StripTrailingComma(string line)
    {
        var trimmed = line.TrimEnd();
        return trimmed.EndsWith(',') ? trimmed[..^1] : trimmed;
    }

    private static bool RemoveTopLevelJsonEntry(List<string> lines, string key)
    {
        var closeIndex = lines.FindLastIndex(l => l.TrimEnd() == "}");
        if (closeIndex <= 0) return false;

        var entries = FindTopLevelJsonEntries(lines, closeIndex);
        var idx = entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.Ordinal));
        if (idx < 0) return true;

        var (_, start, end) = entries[idx];
        var wasLast = idx == entries.Count - 1;
        lines.RemoveRange(start, end - start + 1);

        if (wasLast && idx > 0)
        {
            var prevEnd = entries[idx - 1].End;
            if (prevEnd >= 0 && prevEnd < lines.Count)
            {
                lines[prevEnd] = StripTrailingComma(lines[prevEnd]);
            }
        }

        return true;
    }

    private static bool UpsertTopLevelJsonEntry(List<string> lines, string key, List<string> normalizedBlock)
    {
        var closeIndex = lines.FindLastIndex(l => l.TrimEnd() == "}");
        if (closeIndex <= 0) return false;

        var entries = FindTopLevelJsonEntries(lines, closeIndex);
        var block = new List<string>(normalizedBlock);

        var existingIdx = entries.FindIndex(e => string.Equals(e.Key, key, StringComparison.Ordinal));
        if (existingIdx >= 0)
        {
            var (_, start, end) = entries[existingIdx];
            if (lines[end].TrimEnd().EndsWith(','))
            {
                block[^1] = block[^1].TrimEnd() + ",";
            }

            lines.RemoveRange(start, end - start + 1);
            lines.InsertRange(start, block);
            return true;
        }

        var insertIdx = entries.FindIndex(e => string.Compare(e.Key, key, StringComparison.OrdinalIgnoreCase) > 0);
        if (insertIdx >= 0)
        {
            block[^1] = block[^1].TrimEnd() + ",";
            lines.InsertRange(entries[insertIdx].Start, block);
        }
        else
        {
            if (entries.Count > 0)
            {
                var lastEnd = entries[^1].End;
                if (!lines[lastEnd].TrimEnd().EndsWith(','))
                {
                    lines[lastEnd] = lines[lastEnd].TrimEnd() + ",";
                }
            }

            lines.InsertRange(closeIndex, block);
        }

        return true;
    }

    private static async Task PushHeadToBranchAsync(
        string gitRoot,
        string effectiveBranch,
        string pushOwner,
        string pushRepo,
        string token,
        Action<string>? log,
        CancellationToken ct,
        string? remoteUrlOverride = null)
    {
        var pushUrl = !string.IsNullOrWhiteSpace(remoteUrlOverride)
            ? remoteUrlOverride
            : $"https://github.com/{pushOwner}/{pushRepo}.git";
        log?.Invoke($"推送分支 {effectiveBranch} 到 {pushOwner}/{pushRepo} ...");

        var pushArgs = new List<string>();
        AppendProxyArgs(pushArgs);
        pushArgs.AddRange(["push", "-u", pushUrl, $"HEAD:refs/heads/{effectiveBranch}"]);

        var authToken = string.IsNullOrWhiteSpace(remoteUrlOverride) ? token : null;
        var (pushCode, _, pushErr) = await RunGitAsync(gitRoot, pushArgs, ct, authToken: authToken, timeout: TimeSpan.FromSeconds(120));
        if (pushCode != 0)
        {
            throw new InvalidOperationException($"git push 失败: {Sanitize(pushErr, token)}");
        }

        log?.Invoke($"√ 已成功推送分支 {pushOwner}:{effectiveBranch}");
    }

    public static string SanitizeBranchSegment(string name)
    {
        var cleaned = Regex.Replace(name.Trim(), @"[^a-zA-Z0-9._-]+", "-").Trim('-', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? $"update-{DateTime.Now:MMdd-HHmm}" : cleaned;
    }

    private static void AppendProxyArgs(List<string> args)
    {
        var proxyVal = NetworkHelper.GetGitProxyConfigValue();
        if (proxyVal is not null)
        {
            args.Add("-c");
            args.Add($"http.proxy={proxyVal}");
            args.Add("-c");
            args.Add($"https.proxy={proxyVal}");
        }
    }

    private static void ApplyAuthEnv(ProcessStartInfo psi, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var count = 0;
        if (psi.Environment.TryGetValue("GIT_CONFIG_COUNT", out var existing)
            && int.TryParse(existing, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            count = parsed;
        }

        void AddConfig(string key, string value)
        {
            psi.Environment[$"GIT_CONFIG_KEY_{count}"] = key;
            psi.Environment[$"GIT_CONFIG_VALUE_{count}"] = value;
            count++;
        }

        // Pass credentials via GIT_CONFIG_* environment variables (Git 2.31+) instead of CLI arguments
        // so the token never appears in process command-line listings, and scope it strictly to github.com.
        // Note: credential.helper= is passed via -c (contains no secret) because Windows deletes empty env vars.
        AddConfig("http.https://github.com/.extraheader", BuildAuthHeader(token));
        psi.Environment["GIT_CONFIG_COUNT"] = count.ToString(CultureInfo.InvariantCulture);
    }

    private static string BuildAuthHeader(string token)
    {
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{token}"));
        return $"AUTHORIZATION: basic {basic}";
    }

    private static string Sanitize(string text, string? token)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var cleaned = text.Trim();
        if (!string.IsNullOrWhiteSpace(token))
        {
            cleaned = cleaned.Replace(token, "***", StringComparison.Ordinal);
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"x-access-token:{token}"));
            cleaned = cleaned.Replace(basic, "***", StringComparison.Ordinal);
        }

        cleaned = Regex.Replace(cleaned, @"(?i)(authorization\s*[:=]\s*(?:bearer|basic)\s+)[^\s\r\n""']+", "$1***");
        cleaned = Regex.Replace(cleaned, @"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9_]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b", "***");
        cleaned = Regex.Replace(cleaned, @"(?i)((?:https?|socks5h?)://)([^:/@\s]+):([^/@\s]+)@", "$1***:***@");
        return cleaned;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string? workingDir,
        IReadOnlyList<string> args,
        CancellationToken ct,
        string? authToken = null,
        TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveGitExecutable(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            psi.WorkingDirectory = workingDir;
        }

        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        ApplyAuthEnv(psi, authToken);

        if (!string.IsNullOrWhiteSpace(authToken))
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("credential.helper=");
        }

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception e)
        {
            return (-1, string.Empty, e.Message);
        }

        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(60);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(effectiveTimeout);
        var runToken = linkedCts.Token;

        try
        {
            var outTask = process.StandardOutput.ReadToEndAsync(runToken);
            var errTask = process.StandardError.ReadToEndAsync(runToken);
            await process.WaitForExitAsync(runToken);
            return (process.ExitCode, await outTask, await errTask);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return (-1, string.Empty, $"Git 命令执行超时（超过 {(int)effectiveTimeout.TotalSeconds} 秒），请检查网络连接或代理配置。");
        }
    }
}
