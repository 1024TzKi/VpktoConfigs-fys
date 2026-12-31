using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace VpkToConfigs.Core;

internal sealed class ProxyEndpointResult
{
    public required string Name { get; init; }
    public required bool Success { get; init; }
    public required long ElapsedMs { get; init; }
    public required string Detail { get; init; }
}

internal static class NetworkHelper
{
    public static readonly string AppVersion = ResolveAppVersion();

    private static readonly object Gate = new();
    private static ProxySettings currentProxy = new();
    private static HttpClient translatorHttp = CreateTranslatorClient(currentProxy);
    private static HttpClient githubHttp = CreateGitHubClient(currentProxy);
    private static HttpClient steamHttp = CreateSteamClient(currentProxy);

    private static string ResolveAppVersion()
    {
        var v = typeof(NetworkHelper).Assembly.GetName().Version;
        return v is null ? "2.3.3" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static HttpClient TranslatorHttp
    {
        get { lock (Gate) { return translatorHttp; } }
    }

    public static HttpClient GitHubHttp
    {
        get { lock (Gate) { return githubHttp; } }
    }

    public static HttpClient SteamHttp
    {
        get { lock (Gate) { return steamHttp; } }
    }

    public static ProxySettings CurrentProxy
    {
        get { lock (Gate) { return currentProxy.Clone(); } }
    }

    public static void ApplyProxy(ProxySettings? proxy)
    {
        var next = proxy?.Clone() ?? new ProxySettings();
        HttpClient oldTranslator;
        HttpClient oldGitHub;
        HttpClient oldSteam;
        lock (Gate)
        {
            oldTranslator = translatorHttp;
            oldGitHub = githubHttp;
            oldSteam = steamHttp;
            currentProxy = next;
            translatorHttp = CreateTranslatorClient(next);
            githubHttp = CreateGitHubClient(next);
            steamHttp = CreateSteamClient(next);
        }

        // Reset Bing session so next request uses the updated proxy path cleanly
        BingSession.Invalidate();

        // Defer disposal of replaced HttpClients so in-flight requests finish cleanly without leaking sockets
        DisposeClientsLater(oldTranslator, oldGitHub, oldSteam);
    }

    private static void DisposeClientsLater(params HttpClient[] clients)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            foreach (var c in clients)
            {
                try
                {
                    c.Dispose();
                }
                catch
                {
                    // ignore
                }
            }
        });
    }

    /// <summary>
    /// Returns the git http.proxy value: non-empty URL for Custom (upgrading socks5:// to socks5h:// for remote DNS),
    /// empty string for None (force direct), null for System default.
    /// </summary>
    public static string? GetGitProxyConfigValue()
    {
        var p = CurrentProxy;
        if (string.Equals(p.Mode, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            var url = p.BuildUrl();
            if (url.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase))
            {
                return "socks5h://" + url["socks5://".Length..];
            }

            return url;
        }

        if (string.Equals(p.Mode, "None", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return null;
    }

    public static SocketsHttpHandler CreateHandler(ProxySettings proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(12),
        };

        if (string.Equals(proxy.Mode, "None", StringComparison.OrdinalIgnoreCase))
        {
            handler.UseProxy = false;
        }
        else if (string.Equals(proxy.Mode, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            var url = proxy.BuildUrl();
            // .NET WebProxy supports http://, https://, socks5:// (normalize socks5h -> socks5 for .NET)
            if (url.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
            {
                url = "socks5://" + url["socks5h://".Length..];
            }

            handler.UseProxy = true;
            handler.Proxy = new WebProxy(new Uri(url));
        }
        else
        {
            handler.UseProxy = true;
            handler.Proxy = HttpClient.DefaultProxy;
        }

        return handler;
    }

    private static HttpClient CreateTranslatorClient(ProxySettings proxy)
        => new(CreateHandler(proxy), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(40),
        };

    private static HttpClient CreateGitHubClient(ProxySettings proxy)
    {
        var client = new HttpClient(CreateHandler(proxy), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VpkToConfigs", AppVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static HttpClient CreateSteamClient(ProxySettings proxy)
    {
        var client = new HttpClient(CreateHandler(proxy), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Mozilla/5.0 (Windows NT 10.0; Win64; x64) VpkToConfigs/{AppVersion}");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        return client;
    }

    public static async Task<(ProxyEndpointResult GitHub, ProxyEndpointResult Bing)> TestConnectivityAsync(
        ProxySettings proxy,
        CancellationToken ct = default)
    {
        using var client = new HttpClient(CreateHandler(proxy), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(12),
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VpkToConfigs", AppVersion));

        var ghTask = ProbeAsync(client, "GitHub API", "https://api.github.com/zen", ct);
        var bingTask = ProbeAsync(client, "Bing 翻译", "https://cn.bing.com/translator", ct);

        await Task.WhenAll(ghTask, bingTask);
        return (await ghTask, await bingTask);
    }

    private static async Task<ProxyEndpointResult> ProbeAsync(HttpClient client, string name, string url, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            sw.Stop();
            var ok = (int)resp.StatusCode < 400;
            return new ProxyEndpointResult
            {
                Name = name,
                Success = ok,
                ElapsedMs = sw.ElapsedMilliseconds,
                Detail = $"HTTP {(int)resp.StatusCode} ({sw.ElapsedMilliseconds} ms)",
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = ex.InnerException?.Message ?? ex.Message;
            return new ProxyEndpointResult
            {
                Name = name,
                Success = false,
                ElapsedMs = sw.ElapsedMilliseconds,
                Detail = $"失败: {msg}",
            };
        }
    }
}
