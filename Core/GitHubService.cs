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

internal sealed class PullRequestFileEntry
{
    public required string Filename { get; init; }
    public required string Status { get; init; }
    public int Additions { get; init; }
    public int Deletions { get; init; }

    public string StatusTag => Status switch
    {
        "added" => "新增",
        "modified" => "修改",
        "removed" => "删除",
        "renamed" => "重命名",
        _ => Status,
    };
}

internal sealed class PullRequestSummary
{
    public required int Number { get; init; }
    public required string Title { get; set; }
    public string Body { get; set; } = string.Empty;
    public required string HtmlUrl { get; init; }
    public required string State { get; init; }
    public bool IsDraft { get; init; }
    public bool IsMerged { get; init; }
    public string BaseOwner { get; init; } = string.Empty;
    public string BaseRepo { get; init; } = string.Empty;
    public string BaseBranch { get; set; } = "master";
    public string HeadOwner { get; set; } = string.Empty;
    public string HeadRepo { get; set; } = string.Empty;
    public string HeadBranch { get; set; } = string.Empty;
    public string HeadSha { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; init; }
    public List<PullRequestFileEntry>? CachedFiles { get; set; }

    public string NumberDisplay => $"#{Number}";
    public bool IsOpen => string.Equals(State, "open", StringComparison.OrdinalIgnoreCase);

    public bool CanContinueEditing => IsOpen
        && !string.IsNullOrWhiteSpace(HeadOwner)
        && !string.IsNullOrWhiteSpace(HeadRepo)
        && !string.IsNullOrWhiteSpace(HeadBranch);

    public string StateLabel => IsMerged
        ? "已合并"
        : IsOpen
            ? (IsDraft ? "草稿" : "进行中")
            : "已关闭";

    public string HeadDisplay => string.IsNullOrWhiteSpace(HeadBranch) ? "—" : HeadBranch;

    public string UpdatedDisplay => UpdatedAt == default
        ? string.Empty
        : UpdatedAt.ToLocalTime().ToString("MM-dd HH:mm");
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

    private static string RepoApiPath(string owner, string repo)
        => $"https://api.github.com/repos/{Uri.EscapeDataString(owner.Trim())}/{Uri.EscapeDataString(repo.Trim())}";

    public static async Task<string?> GetDefaultBranchAsync(string token, string owner, string repo, CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, RepoApiPath(owner, repo), token);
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

        using var req = CreateRequest(HttpMethod.Post, $"{RepoApiPath(sourceOwner, sourceRepo)}/forks", token);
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
        var fallbackCloneUrl = $"https://github.com/{Uri.EscapeDataString(forkOwner)}/{Uri.EscapeDataString(forkRepo)}.git";
        var rawCloneUrl = root.TryGetProperty("clone_url", out var cu) && cu.ValueKind == JsonValueKind.String
            ? cu.GetString()
            : null;
        var cloneUrl = PathSafety.IsSafeHttpsUrl(rawCloneUrl, "github.com") ? rawCloneUrl! : fallbackCloneUrl;

        var fallbackHtmlUrl = $"https://github.com/{Uri.EscapeDataString(forkOwner)}/{Uri.EscapeDataString(forkRepo)}";
        var rawHtmlUrl = root.TryGetProperty("html_url", out var hu) && hu.ValueKind == JsonValueKind.String
            ? hu.GetString()
            : null;
        var htmlUrl = PathSafety.IsSafeHttpsUrl(rawHtmlUrl, "github.com") ? rawHtmlUrl! : fallbackHtmlUrl;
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
                using var checkReq = CreateRequest(HttpMethod.Get, $"{RepoApiPath(forkOwner, forkRepo)}/branches?per_page=1", token);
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

        using var req = CreateRequest(HttpMethod.Post, $"{RepoApiPath(baseOwner, baseRepo)}/pulls", token);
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

    public static async Task<List<PullRequestSummary>> ListUserPullRequestsAsync(
        string token,
        string baseOwner,
        string baseRepo,
        string username,
        bool includeClosed = false,
        CancellationToken ct = default)
    {
        var byNumber = new Dictionary<int, PullRequestSummary>();

        // 1. Fetch open PRs directly from the base repository (fast, full head/base metadata, no search rate limit)
        var openUrl = $"{RepoApiPath(baseOwner, baseRepo)}/pulls?state=open&sort=updated&direction=desc&per_page=100";
        using (var req = CreateRequest(HttpMethod.Get, openUrl, token))
        using (var resp = await Http.SendAsync(req, ct))
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"获取主仓库 PR 列表失败 (HTTP {(int)resp.StatusCode}): {ExtractError(body)}");
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var openCount = 0;
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    openCount++;
                    var author = el.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object
                        ? ReadJsonString(u, "login")
                        : string.Empty;

                    if (!string.Equals(author, username, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var pr = ParsePullRequestSummary(el, baseOwner, baseRepo);
                    byNumber[pr.Number] = pr;
                }

                // 2. If user asked for closed/merged history, or if >100 open PRs exist on the repo, query Search API
                if (includeClosed || openCount >= 100)
                {
                    var stateFilter = includeClosed ? string.Empty : " is:open";
                    var query = $"repo:{baseOwner.Trim()}/{baseRepo.Trim()} is:pr author:{username.Trim()}{stateFilter}";
                    var searchUrl = $"https://api.github.com/search/issues?q={Uri.EscapeDataString(query)}&sort=updated&order=desc&per_page=30";

                    using var sReq = CreateRequest(HttpMethod.Get, searchUrl, token);
                    using var sResp = await Http.SendAsync(sReq, ct);
                    if (sResp.IsSuccessStatusCode)
                    {
                        var sBody = await sResp.Content.ReadAsStringAsync(ct);
                        using var sDoc = JsonDocument.Parse(sBody);
                        if (sDoc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                        {
                            var missingOpenNumbers = new List<int>();
                            foreach (var item in items.EnumerateArray())
                            {
                                var num = item.TryGetProperty("number", out var nEl) && nEl.ValueKind == JsonValueKind.Number
                                    ? nEl.GetInt32()
                                    : 0;
                                if (num <= 0 || byNumber.ContainsKey(num))
                                {
                                    continue;
                                }

                                var state = ReadJsonString(item, "state");
                                var isOpen = string.Equals(state, "open", StringComparison.OrdinalIgnoreCase);
                                if (isOpen)
                                {
                                    missingOpenNumbers.Add(num);
                                }
                                else if (includeClosed)
                                {
                                    var isMerged = item.TryGetProperty("pull_request", out var prObj)
                                        && prObj.ValueKind == JsonValueKind.Object
                                        && prObj.TryGetProperty("merged_at", out var ma)
                                        && ma.ValueKind == JsonValueKind.String
                                        && !string.IsNullOrWhiteSpace(ma.GetString());

                                    byNumber[num] = new PullRequestSummary
                                    {
                                        Number = num,
                                        Title = ReadJsonString(item, "title"),
                                        Body = ReadJsonString(item, "body"),
                                        HtmlUrl = ReadJsonString(item, "html_url"),
                                        State = state,
                                        IsDraft = item.TryGetProperty("draft", out var dEl) && dEl.ValueKind == JsonValueKind.True,
                                        IsMerged = isMerged,
                                        BaseOwner = baseOwner,
                                        BaseRepo = baseRepo,
                                        UpdatedAt = ReadJsonDate(item, "updated_at"),
                                    };
                                }
                            }

                            foreach (var num in missingOpenNumbers.Take(15))
                            {
                                try
                                {
                                    var full = await GetPullRequestDetailAsync(token, baseOwner, baseRepo, num, ct);
                                    byNumber[full.Number] = full;
                                }
                                catch
                                {
                                    // ignore individual lookup errors
                                }
                            }
                        }
                    }
                }
            }
        }

        return byNumber.Values
            .OrderByDescending(p => p.IsOpen)
            .ThenByDescending(p => p.UpdatedAt)
            .ThenByDescending(p => p.Number)
            .ToList();
    }

    public static async Task<PullRequestSummary> GetPullRequestDetailAsync(
        string token,
        string baseOwner,
        string baseRepo,
        int number,
        CancellationToken ct = default)
    {
        var url = $"{RepoApiPath(baseOwner, baseRepo)}/pulls/{number}";
        using var req = CreateRequest(HttpMethod.Get, url, token);
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"读取 PR #{number} 详情失败 (HTTP {(int)resp.StatusCode}): {ExtractError(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        return ParsePullRequestSummary(doc.RootElement, baseOwner, baseRepo);
    }

    public static async Task<List<PullRequestFileEntry>> GetPullRequestFilesAsync(
        string token,
        string baseOwner,
        string baseRepo,
        int number,
        CancellationToken ct = default)
    {
        var url = $"{RepoApiPath(baseOwner, baseRepo)}/pulls/{number}/files?per_page=100";
        using var req = CreateRequest(HttpMethod.Get, url, token);
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"读取 PR #{number} 文件列表失败 (HTTP {(int)resp.StatusCode}): {ExtractError(body)}");
        }

        var list = new List<PullRequestFileEntry>();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var filename = ReadJsonString(el, "filename");
                if (string.IsNullOrWhiteSpace(filename))
                {
                    continue;
                }

                list.Add(new PullRequestFileEntry
                {
                    Filename = filename,
                    Status = ReadJsonString(el, "status"),
                    Additions = el.TryGetProperty("additions", out var aEl) && aEl.ValueKind == JsonValueKind.Number ? aEl.GetInt32() : 0,
                    Deletions = el.TryGetProperty("deletions", out var dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetInt32() : 0,
                });
            }
        }

        return list;
    }

    public static async Task<PullRequestResult> UpdatePullRequestAsync(
        string token,
        string baseOwner,
        string baseRepo,
        int number,
        string title,
        string bodyText,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            title,
            body = bodyText,
        });

        using var req = CreateRequest(HttpMethod.Patch, $"{RepoApiPath(baseOwner, baseRepo)}/pulls/{number}", token);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var respBody = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"更新 PR #{number} 信息失败 (HTTP {(int)resp.StatusCode}): {ExtractError(respBody)}");
        }

        using var doc = JsonDocument.Parse(respBody);
        var root = doc.RootElement;
        return new PullRequestResult
        {
            Number = root.TryGetProperty("number", out var nEl) && nEl.ValueKind == JsonValueKind.Number ? nEl.GetInt32() : number,
            HtmlUrl = ReadJsonString(root, "html_url"),
            Title = ReadJsonString(root, "title"),
            AlreadyExisted = true,
        };
    }

    private static PullRequestSummary ParsePullRequestSummary(JsonElement el, string fallbackBaseOwner, string fallbackBaseRepo)
    {
        var number = el.TryGetProperty("number", out var nEl) && nEl.ValueKind == JsonValueKind.Number ? nEl.GetInt32() : 0;
        var state = ReadJsonString(el, "state");
        var isMerged = el.TryGetProperty("merged_at", out var mEl)
            && mEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(mEl.GetString());

        var baseOwner = fallbackBaseOwner;
        var baseRepo = fallbackBaseRepo;
        var baseBranch = "master";
        if (el.TryGetProperty("base", out var bObj) && bObj.ValueKind == JsonValueKind.Object)
        {
            var bRef = ReadJsonString(bObj, "ref");
            if (!string.IsNullOrWhiteSpace(bRef))
            {
                baseBranch = bRef;
            }

            if (bObj.TryGetProperty("repo", out var brObj) && brObj.ValueKind == JsonValueKind.Object)
            {
                var rName = ReadJsonString(brObj, "name");
                if (!string.IsNullOrWhiteSpace(rName)) baseRepo = rName;
                if (brObj.TryGetProperty("owner", out var boObj) && boObj.ValueKind == JsonValueKind.Object)
                {
                    var oLogin = ReadJsonString(boObj, "login");
                    if (!string.IsNullOrWhiteSpace(oLogin)) baseOwner = oLogin;
                }
            }
        }

        var headOwner = string.Empty;
        var headRepo = string.Empty;
        var headBranch = string.Empty;
        var headSha = string.Empty;
        if (el.TryGetProperty("head", out var hObj) && hObj.ValueKind == JsonValueKind.Object)
        {
            headBranch = ReadJsonString(hObj, "ref");
            headSha = ReadJsonString(hObj, "sha");

            if (hObj.TryGetProperty("repo", out var hrObj) && hrObj.ValueKind == JsonValueKind.Object)
            {
                headRepo = ReadJsonString(hrObj, "name");
                if (hrObj.TryGetProperty("owner", out var hoObj) && hoObj.ValueKind == JsonValueKind.Object)
                {
                    headOwner = ReadJsonString(hoObj, "login");
                }
            }
        }

        return new PullRequestSummary
        {
            Number = number,
            Title = ReadJsonString(el, "title"),
            Body = ReadJsonString(el, "body"),
            HtmlUrl = ReadJsonString(el, "html_url"),
            State = string.IsNullOrWhiteSpace(state) ? "open" : state,
            IsDraft = el.TryGetProperty("draft", out var dEl) && dEl.ValueKind == JsonValueKind.True,
            IsMerged = isMerged,
            BaseOwner = baseOwner,
            BaseRepo = baseRepo,
            BaseBranch = baseBranch,
            HeadOwner = headOwner,
            HeadRepo = headRepo,
            HeadBranch = headBranch,
            HeadSha = headSha,
            UpdatedAt = ReadJsonDate(el, "updated_at"),
        };
    }

    private static string ReadJsonString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? string.Empty
            : string.Empty;

    private static DateTimeOffset ReadJsonDate(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el)
           && el.ValueKind == JsonValueKind.String
           && DateTimeOffset.TryParse(el.GetString(), out var dt)
            ? dt
            : default;

    private static async Task<PullRequestResult?> FindOpenPullRequestAsync(
        string token,
        string baseOwner,
        string baseRepo,
        string headFilter,
        CancellationToken ct)
    {
        var url = $"{RepoApiPath(baseOwner, baseRepo)}/pulls?state=open&head={Uri.EscapeDataString(headFilter)}";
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
