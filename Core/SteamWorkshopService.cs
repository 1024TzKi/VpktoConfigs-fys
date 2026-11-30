using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VpkToConfigs.Core;

internal sealed class SteamAuthorLookupResult
{
    public required string WorkshopId { get; init; }
    public required long[] Authors { get; init; }
    public string? WorkshopTitle { get; init; }
    public string Source { get; init; } = string.Empty;
    public string? Error { get; init; }
}

/// <summary>
/// Resolves Steam Workshop PublishedFileId from local VPK/folder paths and queries author SteamID64(s)
/// via Steam Web API (fast, works without proxy) + Workshop page HTML creatorsBlock (for co-authors).
/// </summary>
internal static class SteamWorkshopService
{
    private const long SteamId64Base = 76561197960265728L;
    private const string PublishedFileDetailsUrl = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

    private static readonly Regex WorkshopIdRegex = new(@"^\d{7,12}$", RegexOptions.Compiled);
    private static readonly Regex VpkSuffixRegex = new(@"(?:_dir|_\d{3})?\.vpk$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PublishFileIdRegex = new(@"""publishedfileid""\s+""(\d{7,12})""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SteamId64Regex = new(@"^7656\d{13}$", RegexOptions.Compiled);

    private static readonly Regex CreatorsBlockStartRegex = new(
        @"<div\b[^>]*\bclass\s*=\s*[""'][^""']*\bcreatorsBlock\b[^""']*[""'][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DivTagRegex = new(
        @"<div\b|</div\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FriendBlockRegex = new(
        @"<div\b[^>]*\bclass\s*=\s*[""'][^""']*\bfriendBlock\b[^""']*[""'][^>]*>[\s\S]*?(?=<div\b[^>]*\bclass\s*=\s*[""'][^""']*\bfriendBlock\b|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MiniProfileRegex = new(
        @"data-miniprofile\s*=\s*[""'](\d+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ProfileSteamIdRegex = new(
        @"href\s*=\s*[""']https?://steamcommunity\.com/profiles/(7656\d{13})/?[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VanityUrlRegex = new(
        @"href\s*=\s*[""']https?://steamcommunity\.com/id/([^/""'\s?]+)/?[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex XmlSteamId64Regex = new(
        @"<steamID64>\s*(7656\d{13})\s*</steamID64>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WorkshopTitleRegex = new(
        @"<div\b[^>]*\bclass\s*=\s*[""'][^""']*\bworkshopItemTitle\b[^""']*[""'][^>]*>([\s\S]*?)</div>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, SteamAuthorLookupResult> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Extracts a numeric Steam Workshop PublishedFileId from a VPK file path or workshop folder path.
    /// </summary>
    public static string? TryExtractWorkshopId(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }

        // 1. Filename stem (e.g. 3839631167_dir.vpk -> 3839631167)
        var leaf = Path.GetFileName(full);
        if (!string.IsNullOrEmpty(leaf))
        {
            var stem = VpkSuffixRegex.Replace(leaf, string.Empty);
            if (WorkshopIdRegex.IsMatch(stem))
            {
                return stem;
            }
        }

        // 2. Folder name (directory itself or parent directory of a VPK file)
        var folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(folder))
        {
            var folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (WorkshopIdRegex.IsMatch(folderName))
            {
                return folderName;
            }

            // 3. Path segment directly under ...\content\730\<workshopId>\...
            var segments = full.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + 2 < segments.Length; i++)
            {
                if (segments[i].Equals("content", StringComparison.OrdinalIgnoreCase)
                    && segments[i + 1].Equals("730", StringComparison.Ordinal)
                    && WorkshopIdRegex.IsMatch(segments[i + 2]))
                {
                    return segments[i + 2];
                }
            }

            // 4. Optional publishedfileid in publish_data.txt
            var publishFile = Path.Combine(folder, "publish_data.txt");
            if (File.Exists(publishFile))
            {
                try
                {
                    var text = File.ReadAllText(publishFile);
                    var m = PublishFileIdRegex.Match(text);
                    if (m.Success)
                    {
                        return m.Groups[1].Value;
                    }
                }
                catch
                {
                    // ignore unreadable publish_data.txt
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Queries Steam for the author 64-bit SteamID(s) of a Workshop item.
    /// Uses Steam Web API (reliable primary creator) and Workshop HTML page (co-authors when reachable) in parallel.
    /// </summary>
    public static async Task<SteamAuthorLookupResult> FetchAuthorsAsync(
        string workshopId,
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workshopId) || !WorkshopIdRegex.IsMatch(workshopId.Trim()))
        {
            return new SteamAuthorLookupResult
            {
                WorkshopId = workshopId ?? string.Empty,
                Authors = [],
                Error = "无效的创意工坊 ID",
            };
        }

        var id = workshopId.Trim();
        if (!forceRefresh && Cache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        var apiTask = FetchPrimaryCreatorViaWebApiAsync(id, ct);
        var pageTask = FetchCreatorsFromWorkshopPageAsync(id, ct);

        await Task.WhenAll(apiTask, pageTask);

        var api = await apiTask;
        var page = await pageTask;

        var merged = new List<long>();
        var seen = new HashSet<long>();

        // Preserve Workshop page order first (lists primary creator + co-authors)
        foreach (var sid in page.Authors)
        {
            if (seen.Add(sid))
            {
                merged.Add(sid);
            }
        }

        // Ensure Steam Web API primary creator is always present
        if (api.Creator is { } primary && seen.Add(primary))
        {
            merged.Insert(0, primary);
        }

        string source;
        if (page.Authors.Count > 0 && api.Creator is not null)
        {
            source = merged.Count > 1 ? "创意工坊页面 (多人作者)" : "Steam API + 创意工坊";
        }
        else if (page.Authors.Count > 0)
        {
            source = merged.Count > 1 ? "创意工坊页面 (多人作者)" : "创意工坊页面";
        }
        else if (api.Creator is not null)
        {
            source = "Steam Web API";
        }
        else
        {
            source = string.Empty;
        }

        var error = merged.Count > 0
            ? null
            : api.Error ?? page.Error ?? "未在创意工坊页面找到有效的作者64位id";

        var result = new SteamAuthorLookupResult
        {
            WorkshopId = id,
            Authors = [.. merged],
            WorkshopTitle = api.Title ?? page.Title,
            Source = source,
            Error = error,
        };

        if (result.Authors.Length > 0)
        {
            Cache[id] = result;
        }

        return result;
    }

    private static async Task<(long? Creator, string? Title, string? Error)> FetchPrimaryCreatorViaWebApiAsync(
        string workshopId,
        CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            using var content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("itemcount", "1"),
                new KeyValuePair<string, string>("publishedfileids[0]", workshopId),
            ]);

            using var resp = await NetworkHelper.SteamHttp.PostAsync(PublishedFileDetailsUrl, content, linked.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, null, $"Steam API HTTP {(int)resp.StatusCode}");
            }

            var json = await resp.Content.ReadAsStringAsync(linked.Token);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("response", out var responseEl)
                || !responseEl.TryGetProperty("publishedfiledetails", out var detailsEl)
                || detailsEl.ValueKind != JsonValueKind.Array
                || detailsEl.GetArrayLength() == 0)
            {
                return (null, null, "Steam API 返回空数据");
            }

            var item = detailsEl[0];
            if (item.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.Number && resEl.GetInt32() != 1)
            {
                return (null, null, $"创意工坊条目不可访问 (result={resEl.GetInt32()})");
            }

            string? title = item.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                ? titleEl.GetString()?.Trim()
                : null;

            if (item.TryGetProperty("creator", out var creatorEl)
                && creatorEl.ValueKind == JsonValueKind.String
                && TryParseValidSteamId64(creatorEl.GetString(), out var creatorId))
            {
                return (creatorId, title, null);
            }

            return (null, title, "Steam API 未包含 creator 字段");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, null, "Steam API 请求超时");
        }
        catch (Exception ex)
        {
            return (null, null, ex.InnerException?.Message ?? ex.Message);
        }
    }

    private static async Task<(List<long> Authors, string? Title, string? Error)> FetchCreatorsFromWorkshopPageAsync(
        string workshopId,
        CancellationToken ct)
    {
        var authors = new List<long>();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            var url = $"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}";
            using var resp = await NetworkHelper.SteamHttp.GetAsync(url, linked.Token);
            if (!resp.IsSuccessStatusCode)
            {
                return (authors, null, $"创意工坊页面 HTTP {(int)resp.StatusCode}");
            }

            var html = await resp.Content.ReadAsStringAsync(linked.Token);
            string? title = null;
            var titleMatch = WorkshopTitleRegex.Match(html);
            if (titleMatch.Success)
            {
                title = System.Net.WebUtility.HtmlDecode(Regex.Replace(titleMatch.Groups[1].Value, "<[^>]+>", string.Empty)).Trim();
            }

            var creatorsSlice = ExtractCreatorsBlockHtml(html);
            if (string.IsNullOrEmpty(creatorsSlice))
            {
                return (authors, title, "页面未找到 creatorsBlock");
            }

            var seen = new HashSet<long>();
            var pendingVanities = new List<string>();

            foreach (Match block in FriendBlockRegex.Matches(creatorsSlice))
            {
                var snippet = block.Value;

                // Preferred: data-miniprofile gives exact 32-bit accountId -> SteamID64 without extra HTTP calls
                var mini = MiniProfileRegex.Match(snippet);
                if (mini.Success && uint.TryParse(mini.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var accountId) && accountId > 0)
                {
                    var sid = SteamId64Base + accountId;
                    if (IsValidSteamId64(sid) && seen.Add(sid))
                    {
                        authors.Add(sid);
                        continue;
                    }
                }

                // Direct /profiles/<steamid64> link
                var profile = ProfileSteamIdRegex.Match(snippet);
                if (profile.Success && TryParseValidSteamId64(profile.Groups[1].Value, out var profSid))
                {
                    if (seen.Add(profSid))
                    {
                        authors.Add(profSid);
                    }
                    continue;
                }

                // Fallback: /id/<vanity> link -> resolve via ?xml=1
                var vanity = VanityUrlRegex.Match(snippet);
                if (vanity.Success)
                {
                    pendingVanities.Add(vanity.Groups[1].Value);
                }
            }

            foreach (var vanity in pendingVanities.Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
            {
                var resolved = await ResolveVanitySteamId64Async(vanity, linked.Token);
                if (resolved is { } sid && seen.Add(sid))
                {
                    authors.Add(sid);
                }
            }

            return (authors, title, authors.Count > 0 ? null : "未解析到作者 ID");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (authors, null, "创意工坊页面超时");
        }
        catch (Exception ex)
        {
            return (authors, null, ex.InnerException?.Message ?? ex.Message);
        }
    }

    private static string? ExtractCreatorsBlockHtml(string html)
    {
        var startMatch = CreatorsBlockStartRegex.Match(html);
        if (!startMatch.Success)
        {
            return null;
        }

        var depth = 1;
        var pos = startMatch.Index + startMatch.Length;
        foreach (Match m in DivTagRegex.Matches(html, pos))
        {
            if (m.Value.StartsWith("</", StringComparison.Ordinal))
            {
                depth--;
                if (depth == 0)
                {
                    return html[startMatch.Index..(m.Index + m.Length)];
                }
            }
            else
            {
                depth++;
            }
        }

        // Safety fallback slice if HTML is truncated
        var end = Math.Min(html.Length, startMatch.Index + 12000);
        return html[startMatch.Index..end];
    }

    private static async Task<long?> ResolveVanitySteamId64Async(string vanity, CancellationToken ct)
    {
        try
        {
            var url = $"https://steamcommunity.com/id/{Uri.EscapeDataString(vanity)}/?xml=1";
            using var resp = await NetworkHelper.SteamHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var xml = await resp.Content.ReadAsStringAsync(ct);
            var m = XmlSteamId64Regex.Match(xml);
            return m.Success && TryParseValidSteamId64(m.Groups[1].Value, out var sid) ? sid : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseValidSteamId64(string? raw, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var s = raw.Trim();
        return SteamId64Regex.IsMatch(s)
               && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value)
               && IsValidSteamId64(value);
    }

    private static bool IsValidSteamId64(long value)
        => value > SteamId64Base && value.ToString(CultureInfo.InvariantCulture) is { Length: 17 } s && s.StartsWith("7656", StringComparison.Ordinal);
}
