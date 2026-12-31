using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VpkToConfigs.Core;

internal static class TextHelper
{
    private static readonly Regex Cjk = new(@"[\u3400-\u9fff\uf900-\ufaff]", RegexOptions.Compiled);
    private static readonly Regex Latin = new("[A-Za-z]", RegexOptions.Compiled);

    private static readonly (string From, string To)[] ChinesePunctuation =
    [
        ("……", "..."),
        ("——", "-"),
        ("…", "..."),
        ("，", ","),
        ("。", "."),
        ("、", ","),
        ("；", ";"),
        ("：", ":"),
        ("！", "!"),
        ("？", "?"),
        ("“", "\""),
        ("”", "\""),
        ("‘", "'"),
        ("’", "'"),
        ("（", "("),
        ("）", ")"),
        ("【", "["),
        ("】", "]"),
        ("《", "<"),
        ("》", ">"),
        ("～", "~"),
        ("·", "."),
        ("％", "%"),
        ("＃", "#"),
        ("＆", "&"),
        ("＊", "*"),
        ("＋", "+"),
        ("＝", "="),
        ("／", "/"),
        ("＼", "\\"),
        ("｜", "|"),
        ("＜", "<"),
        ("＞", ">"),
        ("＠", "@"),
        ("　", " "),
    ];

    public static bool NeedsTranslation(string text)
        => !string.IsNullOrWhiteSpace(text) && Latin.IsMatch(text) && !Cjk.IsMatch(text);

    public static string RestoreMarkup(string source, string result)
    {
        if (source.StartsWith(">>", StringComparison.Ordinal) && !result.StartsWith(">>", StringComparison.Ordinal))
        {
            result = ">>" + result;
        }

        if (source.EndsWith("<<", StringComparison.Ordinal) && !result.EndsWith("<<", StringComparison.Ordinal))
        {
            result += "<<";
        }

        return result;
    }

    public static string NormalizePunctuation(string text)
    {
        foreach (var (from, to) in ChinesePunctuation)
        {
            text = text.Replace(from, to, StringComparison.Ordinal);
        }

        return text;
    }

    public static bool NormalizeAll(JsonObject root)
    {
        var changed = false;

        foreach (var (_, value) in root)
        {
            if (value is not JsonObject entry || entry["translation"] is not JsonValue translation)
            {
                continue;
            }

            var original = translation.GetValue<string>();
            var normalized = NormalizePunctuation(original);

            if (!string.Equals(original, normalized, StringComparison.Ordinal))
            {
                entry["translation"] = JsonValue.Create(normalized);
                changed = true;
            }
        }

        return changed;
    }

    public static string Header()
    {
        var builder = new StringBuilder();
        builder.AppendLine("// Console SayText i18n file generator.");
        builder.AppendLine("// i18n Version v21");
        builder.AppendLine($"// Copyright {DateTime.Now.Year} Kyle 'Kxnrl' Frankiss.");
        builder.AppendLine("// https://github.com/Kxnrl");
        builder.AppendLine("");
        builder.AppendLine("  // 可用字段:");
        builder.AppendLine("  // blocked    (bool) -> 屏蔽本句输出");
        builder.AppendLine("  // clearText  (bool) -> 清除所有HUD文本");
        builder.AppendLine("  // clearTimer (bool) -> 清除所有倒计时");
        builder.AppendLine("  // countdown  (int)  -> 添加特殊的独立的倒计时");
        builder.AppendLine("");
        return builder.ToString();
    }

    public static (string Header, string Json) SplitHeader(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var start = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith('{'))
            {
                start = i;
                break;
            }
        }

        var header = string.Join(Environment.NewLine, lines.Take(start));
        var json = string.Join('\n', lines.Skip(start));

        return (header.Length == 0 ? Header() : header + Environment.NewLine, json);
    }

    public static async Task WriteJsoncAsync(string path, string header, JsonObject root, Action<string>? log = null)
    {
        var body = root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await File.WriteAllTextAsync(path, header + body + Environment.NewLine, new UTF8Encoding(false));
        log?.Invoke($"√ 已写入 {path}");
    }

    public static long[]? ParseAuthors(string text)
    {
        var parts = text.Split([',', '，', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length == 0)
        {
            return null;
        }

        var ids = new List<long>();

        foreach (var part in parts)
        {
            var value = part.Trim();

            if (value.Length != 17 || !value.All(char.IsAsciiDigit) || !value.StartsWith("7656", StringComparison.Ordinal))
            {
                return null;
            }

            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                return null;
            }

            ids.Add(id);
        }

        return [.. ids];
    }
}

internal sealed class TranslationSummary
{
    public required Dictionary<string, string> Translated { get; init; }
    public required Dictionary<string, string> ProvidersUsed { get; init; }
    public required HashSet<string> CachedSources { get; init; }
    public required HashSet<string> FailedSources { get; init; }
    public int Reused => CachedSources.Count;
    public int Failed => FailedSources.Count;
}

internal static class Translator
{
    public static HttpClient Http => NetworkHelper.TranslatorHttp;

    public static List<string> Chain(Options options)
    {
        if (!options.Provider.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return [options.Provider];
        }

        var list = new List<string>();

        if (!string.IsNullOrWhiteSpace(options.AppId) && !string.IsNullOrWhiteSpace(options.Secret))
        {
            list.Add("baidu");
        }

        if (!string.IsNullOrWhiteSpace(options.SecretId) && !string.IsNullOrWhiteSpace(options.SecretKey))
        {
            list.Add("tencent");
        }

        list.Add("bing");
        list.Add("youdao");
        list.Add("mymemory");

        if (!string.IsNullOrWhiteSpace(options.Key))
        {
            list.Add("openai");
        }

        return list;
    }

    public static async Task<TranslationSummary> TranslateAllAsync(
        Options options,
        List<string> sources,
        bool bypassCache = false,
        Action<string>? log = null,
        Action<string, string, string, int, int>? onItemTranslated = null,
        CancellationToken ct = default)
    {
        var cache = Cache.Load();
        var chain = Chain(options);
        var translated = new Dictionary<string, string>(StringComparer.Ordinal);
        var providersUsed = new Dictionary<string, string>(StringComparer.Ordinal);
        var cachedSources = new HashSet<string>(StringComparer.Ordinal);
        var failedSources = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<string>();

        var distinct = sources.Distinct(StringComparer.Ordinal).ToList();

        foreach (var source in distinct)
        {
            if (!bypassCache && cache.TryGetAnyWithProvider(chain, source, out var cached, out var cachedProvider))
            {
                translated[source] = cached;
                providersUsed[source] = cachedProvider;
                cachedSources.Add(source);
            }
            else
            {
                pending.Add(source);
            }
        }

        log?.Invoke($"共 {distinct.Count} 条待处理，缓存命中 {cachedSources.Count} 条，需在线翻译 {pending.Count} 条");
        log?.Invoke("翻译链路: " + string.Join(" -> ", chain));

        var totalOnline = pending.Count;
        var done = 0;

        foreach (var provider in chain)
        {
            ct.ThrowIfCancellationRequested();

            if (pending.Count == 0)
            {
                break;
            }

            try
            {
                var results = await TranslateBatchAsync(Http, options, provider, pending, (src, dst) =>
                {
                    done++;
                    var restored = TextHelper.RestoreMarkup(src, dst);
                    onItemTranslated?.Invoke(src, restored, provider, done, totalOnline);
                    if (!options.Quiet)
                    {
                        log?.Invoke($"  [{done}/{totalOnline}] ({provider}) {src}  =>  {restored}");
                    }
                }, ct);

                foreach (var (src, dst) in results)
                {
                    var text = TextHelper.RestoreMarkup(src, dst);
                    translated[src] = text;
                    providersUsed[src] = provider;
                    cache.Set(provider, src, text);
                }

                cache.Save();
                pending = pending.Where(p => !results.ContainsKey(p)).ToList();
            }
            catch (OperationCanceledException)
            {
                cache.Save();
                throw;
            }
            catch (Exception e)
            {
                log?.Invoke($"[{provider}] 失败: {e.Message}");
            }
        }

        foreach (var source in pending)
        {
            translated[source] = source;
            failedSources.Add(source);
        }

        if (failedSources.Count > 0 && failedSources.Count == distinct.Count)
        {
            log?.Invoke("提示：所有翻译后端均失败（免费额度用完 / 限频 / 未配置 Key），建议配置百度、腾讯或 DeepSeek/OpenAI Key。");
        }

        log?.Invoke($"翻译完成: 成功 {distinct.Count - failedSources.Count}/{distinct.Count} (缓存复用 {cachedSources.Count}, 失败 {failedSources.Count})");

        return new TranslationSummary
        {
            Translated = translated,
            ProvidersUsed = providersUsed,
            CachedSources = cachedSources,
            FailedSources = failedSources,
        };
    }

    public static async Task<Dictionary<string, string>> TranslateBatchAsync(
        HttpClient http,
        Options options,
        string provider,
        List<string> items,
        Action<string, string> report,
        CancellationToken ct = default)
    {
        return provider switch
        {
            "baidu" => await BatchAsync(options, items, 1800, (lines, token) => BaiduAsync(http, options, lines, token), report, ct),
            "tencent" => await BatchAsync(options, items, 1800, (lines, token) => TencentAsync(http, options, lines, token), report, ct),
            "bing" => await BatchAsync(options, items, 1800, (lines, token) => BingAsync(http, options, lines, token), report, ct),
            "youdao" => await BatchAsync(options, items, 800, (lines, token) => YoudaoAsync(http, options, lines, token), report, ct),
            "mymemory" => await PerItemAsync(options, items, (line, token) => MyMemoryAsync(http, options, line, token), report, ct),
            "openai" => await PerItemAsync(options, items, (line, token) => OpenAiAsync(http, options, line, token), report, ct),
            _ => throw new NotSupportedException($"未知翻译后端 '{provider}'"),
        };
    }

    // ------------------------------------------------------------- batching core

    private static async Task<Dictionary<string, string>> BatchAsync(
        Options options,
        List<string> items,
        int maxChars,
        Func<string[], CancellationToken, Task<string[]>> translate,
        Action<string, string> report,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var batch = new List<string>();
        var length = 0;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            if (batch.Count > 0 && length + item.Length + 1 > maxChars)
            {
                await Flush(batch);
                batch.Clear();
                length = 0;
            }

            batch.Add(item);
            length += item.Length + 1;
        }

        if (batch.Count > 0)
        {
            await Flush(batch);
        }

        return result;

        async Task Flush(List<string> lines)
        {
            ct.ThrowIfCancellationRequested();
            var translated = await TryBatch(lines.ToArray());

            if (translated is null)
            {
                foreach (var line in lines)
                {
                    ct.ThrowIfCancellationRequested();
                    var single = await TryBatch([line]);
                    if (single is not null && single.Length == 1)
                    {
                        result[line] = single[0];
                        report(line, single[0]);
                    }

                    if (options.DelayMs > 0)
                    {
                        await Task.Delay(options.DelayMs, ct);
                    }
                }

                return;
            }

            for (var i = 0; i < lines.Count; i++)
            {
                result[lines[i]] = translated[i];
                report(lines[i], translated[i]);
            }

            if (options.DelayMs > 0)
            {
                await Task.Delay(options.DelayMs, ct);
            }
        }

        async Task<string[]?> TryBatch(string[] lines)
        {
            try
            {
                var translated = await translate(lines, ct);
                return translated.Length == lines.Length ? translated : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (lines.Length > 1)
            {
                return null;
            }
        }
    }

    private static async Task<Dictionary<string, string>> PerItemAsync(
        Options options,
        List<string> items,
        Func<string, CancellationToken, Task<string>> translate,
        Action<string, string> report,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var text = await translate(item, ct);
            result[item] = text;
            report(item, text);

            if (options.DelayMs > 0)
            {
                await Task.Delay(options.DelayMs, ct);
            }
        }

        return result;
    }

    // --------------------------------------------------------------------- bing

    private static async Task<string[]> BingAsync(HttpClient http, Options options, string[] lines, CancellationToken ct)
    {
        var text = string.Join("\n", lines);
        var target = options.TargetLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-Hans" : options.TargetLanguage;

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var session = await BingSession.GetAsync(http, attempt > 1, ct);

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["fromLang"] = "en",
                ["text"] = text,
                ["to"] = target,
                ["token"] = session.Token,
                ["key"] = session.Key,
            });

            var url = $"https://cn.bing.com/ttranslatev3?isVertical=1&&IG={session.Ig}&IID={session.Iid}";
            using var response = await http.PostAsync(url, form, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode || !body.TrimStart().StartsWith('['))
            {
                BingSession.Invalidate();

                if (attempt == 3)
                {
                    throw new InvalidOperationException($"bing HTTP {(int)response.StatusCode}: {Trim(body, 160)}");
                }

                continue;
            }

            using var doc = JsonDocument.Parse(body);
            var translated = doc.RootElement[0].GetProperty("translations")[0].GetProperty("text").GetString() ?? text;

            return Split([translated], lines.Length);
        }

        throw new InvalidOperationException("bing: no response");
    }

    // ------------------------------------------------------------------- youdao

    private static async Task<string[]> YoudaoAsync(HttpClient http, Options options, string[] lines, CancellationToken ct)
    {
        var query = string.Join("\n", lines);
        var body = await PostFormAsync(http, "https://aidemo.youdao.com/trans", new Dictionary<string, string>
        {
            ["q"] = query,
            ["from"] = "en",
            ["to"] = options.TargetLanguage.Replace("zh-CN", "zh-CHS"),
        }, ct);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.TryGetProperty("errorCode", out var code))
        {
            var codeText = code.ValueKind == JsonValueKind.Number
                ? code.GetInt32().ToString(CultureInfo.InvariantCulture)
                : code.GetString();

            if (codeText != "0")
            {
                var message = root.TryGetProperty("msg", out var msg) ? msg.ToString() : "no message";
                throw new InvalidOperationException($"youdao error {codeText}: {message}");
            }
        }

        if (!root.TryGetProperty("translation", out var array))
        {
            throw new InvalidOperationException("youdao: empty translation");
        }

        var result = array.EnumerateArray()
                          .Select(x => x.ValueKind == JsonValueKind.String ? (x.GetString() ?? string.Empty) : x.ToString())
                          .ToArray();

        return result.Length == lines.Length ? result : Split(result, lines.Length);
    }

    // -------------------------------------------------------------------- baidu

    private static async Task<string[]> BaiduAsync(HttpClient http, Options options, string[] lines, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.AppId) || string.IsNullOrWhiteSpace(options.Secret))
        {
            throw new InvalidOperationException("baidu needs --appid and --secret (or BAIDU_APPID / BAIDU_SECRET)");
        }

        var query = string.Join("\n", lines);
        var salt = Random.Shared.Next(100000, 999999).ToString(CultureInfo.InvariantCulture);
        var sign = Md5Hex(options.AppId + query + salt + options.Secret);

        var url = "https://fanyi-api.baidu.com/api/trans/vip/translate"
                  + "?q=" + Uri.EscapeDataString(query)
                  + "&from=en&to=zh&appid=" + Uri.EscapeDataString(options.AppId)
                  + "&salt=" + salt
                  + "&sign=" + sign;

        var body = await GetWithRetry(http, url, ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.TryGetProperty("error_code", out var error))
        {
            throw new InvalidOperationException($"baidu error {error.GetString()}: {root.GetProperty("error_msg").GetString()}");
        }

        var result = root.GetProperty("trans_result")
                         .EnumerateArray()
                         .Select(x => x.GetProperty("dst").GetString() ?? string.Empty)
                         .ToArray();

        return result.Length == lines.Length ? result : Split(result, lines.Length);
    }

    // ------------------------------------------------------------------ tencent

    private static async Task<string[]> TencentAsync(HttpClient http, Options options, string[] lines, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.SecretId) || string.IsNullOrWhiteSpace(options.SecretKey))
        {
            throw new InvalidOperationException("tencent needs --secret-id and --secret-key (or TENCENT_SECRET_ID / TENCENT_SECRET_KEY)");
        }

        var query = string.Join("\n", lines);
        var body = await TencentRequestAsync(http, options, query, ct);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement.GetProperty("Response");

        if (root.TryGetProperty("Error", out var error))
        {
            throw new InvalidOperationException($"tencent error {error.GetProperty("Code").GetString()}: {error.GetProperty("Message").GetString()}");
        }

        return Split([root.GetProperty("TargetText").GetString() ?? string.Empty], lines.Length);
    }

    private static async Task<string> TencentRequestAsync(HttpClient http, Options options, string text, CancellationToken ct)
    {
        const string host = "tmt.tencentcloudapi.com";
        const string service = "tmt";
        const string action = "TextTranslate";
        const string version = "2018-03-21";

        var payload = JsonSerializer.Serialize(new
        {
            SourceText = text,
            Source = "en",
            Target = "zh",
            ProjectId = 0,
        });

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var date = DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var contentType = "application/json; charset=utf-8";

        var canonicalRequest = "POST\n/\n\n"
                               + "content-type:" + contentType + "\n"
                               + "host:" + host + "\n\n"
                               + "content-type;host\n"
                               + Sha256Hex(payload);

        var scope = $"{date}/{service}/tc3_request";
        var stringToSign = "TC3-HMAC-SHA256\n" + timestamp + "\n" + scope + "\n" + Sha256Hex(canonicalRequest);

        var secretDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + options.SecretKey), date);
        var secretService = HmacSha256(secretDate, service);
        var secretSigning = HmacSha256(secretService, "tc3_request");
        var signature = Convert.ToHexString(HmacSha256(secretSigning, stringToSign)).ToLowerInvariant();

        var authorization = $"TC3-HMAC-SHA256 Credential={options.SecretId}/{scope}, "
                            + "SignedHeaders=content-type;host, "
                            + $"Signature={signature}";

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://" + host)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.TryAddWithoutValidation("X-TC-Action", action);
        request.Headers.TryAddWithoutValidation("X-TC-Version", version);
        request.Headers.TryAddWithoutValidation("X-TC-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("X-TC-Region", options.Region);
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
        {
            CharSet = "utf-8",
        };

        using var response = await http.SendAsync(request, ct);
        return await response.Content.ReadAsStringAsync(ct);
    }

    // ----------------------------------------------------------------- mymemory

    private static async Task<string> MyMemoryAsync(HttpClient http, Options options, string text, CancellationToken ct)
    {
        var sb = new StringBuilder();

        foreach (var chunk in Chunk(text, 450))
        {
            var url = "https://api.mymemory.translated.net/get"
                      + "?q=" + Uri.EscapeDataString(chunk)
                      + "&langpair=" + Uri.EscapeDataString("en|" + options.TargetLanguage)
                      + (string.IsNullOrWhiteSpace(options.Email) ? string.Empty : "&de=" + Uri.EscapeDataString(options.Email));

            var body = await GetWithRetry(http, url, ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("quotaFinished", out var quota) && quota.ValueKind == JsonValueKind.True)
            {
                throw new InvalidOperationException("MyMemory daily quota finished");
            }

            var status = root.GetProperty("responseStatus");
            if (status.GetInt32() != 200)
            {
                throw new InvalidOperationException(root.GetProperty("responseDetails").GetString());
            }

            var translated = root.GetProperty("responseData").GetProperty("translatedText").GetString() ?? chunk;
            sb.Append(WebUtility.HtmlDecode(translated));
        }

        return sb.ToString().Trim();
    }

    // -------------------------------------------------------------------- openai

    private static async Task<string> OpenAiAsync(HttpClient http, Options options, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Key))
        {
            throw new InvalidOperationException("missing --key (or env VPKTRANSLATE_KEY)");
        }

        var payload = new
        {
            model = options.Model,
            temperature = 0.2,
            messages = new object[]
            {
                new
                {
                    role = "system",
                    content = "You are a professional game localizer. Translate the user's English text into Simplified Chinese. "
                              + "Keep the original tone and length; keep markup such as >> << | | : , numbers and placeholders unchanged; "
                              + "do not add explanations. Output only the translation.",
                },
                new { role = "user", content = text },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, options.Endpoint.TrimEnd('/') + "/chat/completions")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Authorization", "Bearer " + options.Key);

        using var response = await http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{(int)response.StatusCode}: {Trim(body, 300)}");
        }

        using var doc = JsonDocument.Parse(body);
        var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();

        return (content ?? text).Trim();
    }

    // ------------------------------------------------------------------- helpers

    private static string[] Split(string[] source, int count)
    {
        var joined = string.Join("\n", source);
        var lines = joined.Split('\n');

        if (lines.Length == count)
        {
            return lines.Select(x => x.Trim()).ToArray();
        }

        return [joined.Trim()];
    }

    private static async Task<string> PostFormAsync(HttpClient http, string url, Dictionary<string, string> form, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var content = new FormUrlEncodedContent(form);
            using var response = await http.PostAsync(url, content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            var retryable = (int)response.StatusCode is 411 or 429 or 500 or 502 or 503
                            || body.Contains("\"errorCode\":\"411\"", StringComparison.Ordinal)
                            || body.Contains("\"errorCode\":411", StringComparison.Ordinal);

            if (!retryable || attempt >= 4)
            {
                return body;
            }

            await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
        }
    }

    private static async Task<string> GetWithRetry(HttpClient http, string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await http.GetAsync(url, ct);
                var body = await response.Content.ReadAsStringAsync(ct);

                if (response.IsSuccessStatusCode)
                {
                    return body;
                }

                if (attempt >= 3 || ((int)response.StatusCode < 500 && (int)response.StatusCode != 429))
                {
                    throw new InvalidOperationException($"HTTP {(int)response.StatusCode}: {Trim(body, 200)}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (attempt < 3)
            {
                // retry below
            }

            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }
    }

    private static IEnumerable<string> Chunk(string text, int max)
    {
        if (text.Length <= max)
        {
            yield return text;
            yield break;
        }

        var start = 0;

        while (start < text.Length)
        {
            var length = Math.Min(max, text.Length - start);
            var window = text.Substring(start, length);
            var cut = window.LastIndexOfAny(['.', '!', '?', ';']);

            if (cut < max / 3)
            {
                cut = window.LastIndexOf(' ');
            }

            if (cut <= 0)
            {
                cut = length;
            }
            else
            {
                cut++;
            }

            yield return window[..cut].Trim();
            start += cut;

            while (start < text.Length && text[start] == ' ')
            {
                start++;
            }
        }
    }

    private static string Md5Hex(string value)
        => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string Sha256Hex(string value)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static byte[] HmacSha256(byte[] key, string value)
        => System.Security.Cryptography.HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    private static string Trim(string value, int max) => value.Length <= max ? value : value[..max] + "...";
}

internal sealed class Cache
{
    private readonly Dictionary<string, string> entries = new(StringComparer.Ordinal);
    private readonly string path;

    private Cache(string path) => this.path = path;

    public int Count => entries.Count;
    public string FilePath => path;

    public static Cache Load()
    {
        var dir = AppSettings.DataDir;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cache.json");
        var cache = new Cache(path);

        if (File.Exists(path))
        {
            try
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));

                foreach (var (key, value) in data ?? [])
                {
                    cache.entries[key] = value;
                }
            }
            catch
            {
                // ignore broken cache
            }
        }

        return cache;
    }

    public bool TryGetAnyWithProvider(IEnumerable<string> providers, string text, out string value, out string matchedProvider)
    {
        foreach (var provider in providers)
        {
            if (entries.TryGetValue(Key(provider, text), out value!))
            {
                matchedProvider = provider;
                return true;
            }
        }

        value = string.Empty;
        matchedProvider = string.Empty;
        return false;
    }

    public void Set(string provider, string text, string value) => entries[Key(provider, text)] = value;

    public void Clear()
    {
        entries.Clear();
        Save();
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            PathSafety.WriteAllTextAtomic(path, json);
        }
        catch
        {
            // best effort
        }
    }

    private static string Key(string provider, string text) => provider + "|" + text;
}

internal sealed class BingSession
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static BingSession? current;

    public required string Ig { get; init; }
    public required string Iid { get; init; }
    public required string Key { get; init; }
    public required string Token { get; init; }
    public DateTimeOffset Expires { get; init; }

    public static void Invalidate() => current = null;

    public static async Task<BingSession> GetAsync(HttpClient http, bool force = false, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);

        try
        {
            if (!force && current is not null && current.Expires > DateTimeOffset.UtcNow)
            {
                return current;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://cn.bing.com/translator");
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");

            using var response = await http.SendAsync(request, ct);
            var html = await response.Content.ReadAsStringAsync(ct);

            var ig = Regex.Match(html, "IG:\"([0-9A-Fa-f]+)\"").Groups[1].Value;
            var iid = Regex.Match(html, "data-iid=\"([^\"]+)\"").Groups[1].Value;

            if (iid.Length == 0)
            {
                iid = Regex.Match(html, "IID:\"([^\"]+)\"").Groups[1].Value;
            }

            var abuse = Regex.Match(html, "params_AbusePreventionHelper\\s*=\\s*\\[\\s*(\\d+)\\s*,\\s*\"([^\"]+)\"");

            if (ig.Length == 0 || iid.Length == 0 || !abuse.Success)
            {
                throw new InvalidOperationException("bing: cannot read translator session (page changed or blocked)");
            }

            current = new BingSession
            {
                Ig = ig,
                Iid = iid,
                Key = abuse.Groups[1].Value,
                Token = abuse.Groups[2].Value,
                Expires = DateTimeOffset.UtcNow.AddMinutes(20),
            };

            return current;
        }
        finally
        {
            Gate.Release();
        }
    }
}
