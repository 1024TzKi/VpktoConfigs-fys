using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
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
            await p.WaitForExitAsync(ct);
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
            psi.Environment["HTTP_PROXY"] = url;
            psi.Environment["HTTPS_PROXY"] = url;
            psi.Environment["ALL_PROXY"] = url;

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
        await Task.WhenAll(outTask, process.WaitForExitAsync(ct));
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
        using (var doc = System.Text.Json.JsonDocument.Parse(json))
        {
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? string.Empty;
                if (name.StartsWith("Git-", StringComparison.OrdinalIgnoreCase)
                    && name.EndsWith("-64-bit.exe", StringComparison.OrdinalIgnoreCase))
                {
                    assetName = name;
                    downloadUrl = asset.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(assetName))
        {
            throw new InvalidOperationException("未在 GitHub Releases 中找到 Git 64 位安装包。");
        }

        var targetPath = Path.Combine(Path.GetTempPath(), assetName);
        using var dlClient = new System.Net.Http.HttpClient(NetworkHelper.CreateHandler(NetworkHelper.CurrentProxy), disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        dlClient.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("VpkToConfigs", "2.0"));

        using var dlResp = await dlClient.GetAsync(downloadUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, ct);
        dlResp.EnsureSuccessStatusCode();

        var totalBytes = dlResp.Content.Headers.ContentLength ?? -1;
        await using var src = await dlResp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(targetPath);

        var buffer = new byte[65536];
        long readTotal = 0;
        var lastPct = -1;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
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

        return targetPath;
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
            var full = Path.Combine(gitRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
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

        var args = new List<string>();
        AppendProxyArgs(args);

        if (!string.IsNullOrWhiteSpace(token))
        {
            args.Add("-c");
            args.Add("credential.helper=");
            args.Add("-c");
            args.Add($"http.extraheader={BuildAuthHeader(token)}");
        }

        args.Add("clone");
        args.Add("--progress");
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

        var errSb = new StringBuilder();
        var errTask = Task.Run(async () =>
        {
            var buf = new char[512];
            var lineBuf = new StringBuilder();
            int n;
            while ((n = await process.StandardError.ReadAsync(buf, 0, buf.Length)) > 0)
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
        }, ct);

        var outTask = process.StandardOutput.ReadToEndAsync(ct);
        await Task.WhenAll(errTask, outTask, process.WaitForExitAsync(ct));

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

        if (!string.IsNullOrWhiteSpace(token))
        {
            args.Add("-c");
            args.Add("credential.helper=");
            args.Add("-c");
            args.Add($"http.extraheader={BuildAuthHeader(token)}");
        }

        args.Add("fetch");
        args.Add(remote);

        var (code, stdout, stderr) = await RunGitAsync(gitRoot, args, ct);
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
        if (!string.IsNullOrWhiteSpace(token))
        {
            fetchArgs.Add("-c");
            fetchArgs.Add("credential.helper=");
            fetchArgs.Add("-c");
            fetchArgs.Add($"http.extraheader={BuildAuthHeader(token)}");
        }

        fetchArgs.AddRange(["fetch", remote, target]);
        var (fetchCode, _, fetchErr) = await RunGitAsync(gitRoot, fetchArgs, ct);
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
                if (!string.IsNullOrWhiteSpace(token))
                {
                    fetchArgs.Add("-c");
                    fetchArgs.Add("credential.helper=");
                    fetchArgs.Add("-c");
                    fetchArgs.Add($"http.extraheader={BuildAuthHeader(token)}");
                }

                fetchArgs.AddRange(["fetch", "upstream", target]);
                var (fCode, _, fErr) = await RunGitAsync(gitRoot, fetchArgs, ct);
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
        CancellationToken ct = default)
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
                log?.Invoke($"检测到当前分支 ({originalBranch}) 与基线 ({baseRef}) 不同，正在自动剥离旧分支提交并基于 {baseRef} 创建干净分支 {targetBranch} ...");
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
                    ct);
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

            await PushHeadToBranchAsync(gitRoot, effectiveBranch, pushOwner, pushRepo, token, log, ct);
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
        CancellationToken ct)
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
                await RunGitAsync(gitRoot, ["cherry-pick", "--abort"], ct);
                throw new InvalidOperationException(
                    $"当前仓库原位于分支 {originalBranch}，本次修改与目标基线 {baseRef} 存在内容冲突，无法自动剥离旧分支提交。\n"
                    + $"请先点击「切回主分支 ({cleanBaseBranch})」后再进行修改和提交。\n详情: {(string.IsNullOrWhiteSpace(cpErr) ? cpOut : cpErr).Trim()}");
            }

            var (_, hashOut, _) = await RunGitAsync(gitRoot, ["rev-parse", "--short", "HEAD"], ct);
            var commitHash = hashOut.Trim();
            log?.Invoke($"√ 已在干净基线 {baseRef} 上提交 {commitHash}（分支: {targetBranch}）");

            // 6. Push clean branch to fork
            await PushHeadToBranchAsync(gitRoot, targetBranch, pushOwner, pushRepo, token, log, ct);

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

    private static async Task PushHeadToBranchAsync(
        string gitRoot,
        string effectiveBranch,
        string pushOwner,
        string pushRepo,
        string token,
        Action<string>? log,
        CancellationToken ct)
    {
        var pushUrl = $"https://github.com/{pushOwner}/{pushRepo}.git";
        log?.Invoke($"推送分支 {effectiveBranch} 到 {pushOwner}/{pushRepo} ...");

        var pushArgs = new List<string>();
        AppendProxyArgs(pushArgs);
        pushArgs.AddRange([
            "-c", "credential.helper=",
            "-c", $"http.extraheader={BuildAuthHeader(token)}",
            "push", "-u", pushUrl, $"HEAD:refs/heads/{effectiveBranch}",
        ]);

        var (pushCode, _, pushErr) = await RunGitAsync(gitRoot, pushArgs, ct);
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

        return cleaned;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunGitAsync(
        string? workingDir,
        IReadOnlyList<string> args,
        CancellationToken ct)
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

        var outTask = process.StandardOutput.ReadToEndAsync(ct);
        var errTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        return (process.ExitCode, await outTask, await errTask);
    }
}
