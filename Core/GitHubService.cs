using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VpkToConfigs.Core;

internal sealed class GitHubUserInfo
{
    public required string Login { get; init; }
    public string? Name { get; init; }
    public string? Email { get; init; }
    public long Id { get; init; }
    public string Scopes { get; init; } = string.Empty;

    public string EffectiveEmail => !string.IsNullOrWhiteSpace(Email)
        ? Email!
        : $"{Id}+{Login}@users.noreply.github.com";
}

internal sealed class PullRequestResult
{
    public required int Number { get; init; }
    public required string HtmlUrl { get; init; }
    public required string Title { get; init; }
    public bool AlreadyExisted { get; init; }
}

internal sealed class ForkResult
{
    public required string ForkOwner { get; init; }
    public required string ForkRepo { get; init; }
    public required string CloneUrl { get; init; }
    public required string HtmlUrl { get; init; }
    public string DefaultBranch { get; init; } = "master";
}

internal static class GitHubService
{
    private static HttpClient Http => NetworkHelper.GitHubHttp;

    public static async Task<GitHubUserInfo> GetCurrentUserAsync(string token, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "https://api.github.com/user", token);
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"GitHub 登录校验失败 (HTTP {(int)resp.StatusCode}): {ExtractError(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var scopes = resp.Headers.TryGetValues("X-OAuth-Scopes", out var scopeValues)
            ? string.Join(", ", scopeValues)
            : "Fine-grained PAT";

        return new GitHubUserInfo
        {
            Login = root.GetProperty("login").GetString() ?? throw new InvalidOperationException("无法读取 GitHub 用户名"),
            Name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
            Email = root.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String ? em.GetString() : null,
            Id = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt64() : 0,
            Scopes = scopes,
        };
    }

    public static async Task<string?> GetDefaultBranchAsync(string token, string owner, string repo, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{owner}/{repo}", token);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("default_branch", out var br) && br.ValueKind == JsonValueKind.String
            ? br.GetString()
            : null;
    }

    public static async Task<ForkResult> ForkRepositoryAsync(
        string token,
        string sourceOwner,
        string sourceRepo,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        log?.Invoke($"请求 GitHub Fork 仓库 {sourceOwner}/{sourceRepo} ...");

        using var req = CreateRequest(HttpMethod.Post, $"https://api.github.com/repos/{sourceOwner}/{sourceRepo}/forks", token);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Fork {sourceOwner}/{sourceRepo} 失败 (HTTP {(int)resp.StatusCode}): {ExtractError(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var forkOwner = root.GetProperty("owner").GetProperty("login").GetString()
                        ?? throw new InvalidOperationException("无法读取 Fork 仓库所有者");
        var forkRepo = root.GetProperty("name").GetString() ?? sourceRepo;
        var cloneUrl = root.TryGetProperty("clone_url", out var cu) && cu.ValueKind == JsonValueKind.String
            ? cu.GetString()!
            : $"https://github.com/{forkOwner}/{forkRepo}.git";
        var htmlUrl = root.TryGetProperty("html_url", out var hu) && hu.ValueKind == JsonValueKind.String
            ? hu.GetString()!
            : $"https://github.com/{forkOwner}/{forkRepo}";
        var defBranch = root.TryGetProperty("default_branch", out var db) && db.ValueKind == JsonValueKind.String
            ? db.GetString() ?? "master"
            : "master";

        log?.Invoke($"√ Fork 仓库地址: {htmlUrl}，等待 GitHub 初始化就绪...");

        // GitHub fork creation is asynchronous; wait briefly until the branch API responds cleanly
        for (var attempt = 1; attempt <= 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var checkReq = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{forkOwner}/{forkRepo}/branches?per_page=1", token);
                using var checkResp = await Http.SendAsync(checkReq, ct);
                if (checkResp.IsSuccessStatusCode)
                {
                    var brBody = await checkResp.Content.ReadAsStringAsync(ct);
                    if (brBody.TrimStart().StartsWith('[') && brBody.Contains("\"name\"", StringComparison.Ordinal))
                    {
                        break;
                    }
                }
            }
            catch
            {
                // keep waiting
            }

            await Task.Delay(1500, ct);
        }

        return new ForkResult
        {
            ForkOwner = forkOwner,
            ForkRepo = forkRepo,
            CloneUrl = cloneUrl,
            HtmlUrl = htmlUrl,
            DefaultBranch = defBranch,
        };
    }

    public static async Task<PullRequestResult> CreateOrFindPullRequestAsync(
        string token,
        string baseOwner,
        string baseRepo,
        string baseBranch,
        string headOwner,
        string headBranch,
        string title,
        string bodyText,
        CancellationToken ct = default)
    {
        var headSpec = string.Equals(baseOwner, headOwner, StringComparison.OrdinalIgnoreCase)
            ? headBranch
            : $"{headOwner}:{headBranch}";

        var payload = JsonSerializer.Serialize(new
        {
            title,
            body = bodyText,
            head = headSpec,
            @base = baseBranch,
            maintainer_can_modify = true,
        });

        using var req = CreateRequest(HttpMethod.Post, $"https://api.github.com/repos/{baseOwner}/{baseRepo}/pulls", token);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);

        if (resp.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(respBody);
            var root = doc.RootElement;
            return new PullRequestResult
            {
                Number = root.GetProperty("number").GetInt32(),
                HtmlUrl = root.GetProperty("html_url").GetString() ?? string.Empty,
                Title = root.GetProperty("title").GetString() ?? title,
                AlreadyExisted = false,
            };
        }

        // If a PR already exists for this head branch, fetch and return it cleanly
        if ((int)resp.StatusCode == 422 && respBody.Contains("pull request already exists", StringComparison.OrdinalIgnoreCase))
        {
            var existing = await FindOpenPullRequestAsync(token, baseOwner, baseRepo, $"{headOwner}:{headBranch}", ct);
            if (existing is not null)
            {
                return existing;
            }
        }

        throw new InvalidOperationException($"创建 PR 失败 (HTTP {(int)resp.StatusCode}): {ExtractError(respBody)}");
    }

    private static async Task<PullRequestResult?> FindOpenPullRequestAsync(
        string token,
        string baseOwner,
        string baseRepo,
        string headFilter,
        CancellationToken ct)
    {
        var url = $"https://api.github.com/repos/{baseOwner}/{baseRepo}/pulls?state=open&head={Uri.EscapeDataString(headFilter)}";
        using var req = CreateRequest(HttpMethod.Get, url, token);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var first = doc.RootElement.EnumerateArray().FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new PullRequestResult
        {
            Number = first.GetProperty("number").GetInt32(),
            HtmlUrl = first.GetProperty("html_url").GetString() ?? string.Empty,
            Title = first.GetProperty("title").GetString() ?? string.Empty,
            AlreadyExisted = true,
        };
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private static string ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var parts = new List<string>();
            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                parts.Add(msg.GetString()!);
            }

            if (root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array)
            {
                foreach (var err in errs.EnumerateArray())
                {
                    if (err.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String)
                    {
                        parts.Add(em.GetString()!);
                    }
                }
            }

            if (parts.Count > 0)
            {
                return string.Join("；", parts);
            }
        }
        catch
        {
            // fall through
        }

        return body.Length <= 240 ? body : body[..240] + "...";
    }
}
