using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Infrastructure.Network;
using BetterGenshinImpact.Service.Guide;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

public sealed record BilibiliVideoCandidate(
    string Bvid,
    string Title,
    string Author,
    string Duration,
    long PlayCount,
    string Url);

public static class BilibiliGuideSearcher
{
    private const string DesktopChromeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly Regex HtmlTagRegex = new(@"<[^>]+>", RegexOptions.Compiled);
    private const long MinRequestIntervalMs = 900;
    private static readonly SemaphoreSlim RateGate = new(1, 1);
    private static long _lastRequestTick;
    private static bool _cookieWarmedUp;

    public static string? TryExtractBvid(string? input) => GuideLinkResolver.ExtractBvid(input);

    public static string BuildVideoUrl(string bvid, int page = 1)
    {
        var clean = bvid.Trim();
        return page > 1
            ? $"https://www.bilibili.com/video/{clean}/?p={page}"
            : $"https://www.bilibili.com/video/{clean}/";
    }

    public static bool IsAllowedBilibiliUrl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return GuideLinkResolver.IsBilibiliHost(uri.Host)
            || GuideLinkResolver.IsBilibiliShortHost(uri.Host);
    }

    public static string NormalizeSearchKeyword(string keyword)
    {
        var trimmed = keyword.Trim();
        if (trimmed.Contains("原神", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("genshin", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return $"原神 {trimmed}";
    }

    public static IReadOnlyList<BilibiliVideoCandidate> ParseSearchResponse(string json, int maxResults = 5)
    {
        if (string.IsNullOrWhiteSpace(json) || maxResults <= 0)
        {
            return Array.Empty<BilibiliVideoCandidate>();
        }

        try
        {
            var root = JObject.Parse(json);
            if (root["code"]?.Value<int>() is { } code && code != 0)
            {
                var msg = root["message"]?.ToString() ?? string.Empty;
                TaskControl.Logger.LogWarning("B 站搜索接口返回异常状态码 code={Code} message={Message}", code, msg);
                return Array.Empty<BilibiliVideoCandidate>();
            }

            if (root["data"]?["result"] is not JArray items || items.Count == 0)
            {
                return Array.Empty<BilibiliVideoCandidate>();
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<BilibiliVideoCandidate>();
            foreach (var token in items)
            {
                if (token is not JObject obj)
                {
                    continue;
                }

                var rawBvid = obj["bvid"]?.ToString();
                var bvid = TryExtractBvid(rawBvid);
                if (string.IsNullOrEmpty(bvid) || !seen.Add(bvid))
                {
                    continue;
                }

                var rawTitle = obj["title"]?.ToString() ?? string.Empty;
                var title = WebUtility.HtmlDecode(HtmlTagRegex.Replace(rawTitle, string.Empty)).Trim();
                if (string.IsNullOrEmpty(title))
                {
                    continue;
                }

                var author = obj["author"]?.ToString()?.Trim() ?? string.Empty;
                var duration = obj["duration"]?.ToString()?.Trim() ?? string.Empty;
                var playCount = ParsePlayCount(obj["play"]);

                list.Add(new BilibiliVideoCandidate(
                    bvid,
                    title,
                    author,
                    duration,
                    playCount,
                    BuildVideoUrl(bvid)));

                if (list.Count >= maxResults)
                {
                    break;
                }
            }

            return list;
        }
        catch
        {
            return Array.Empty<BilibiliVideoCandidate>();
        }
    }

    public static async Task<IReadOnlyList<BilibiliVideoCandidate>> SearchVideosAsync(
        string keyword,
        int maxResults = 5,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return Array.Empty<BilibiliVideoCandidate>();
        }

        var normalized = NormalizeSearchKeyword(keyword);
        var apiUrl =
            $"https://api.bilibili.com/x/web-interface/search/type?search_type=video&keyword={Uri.EscapeDataString(normalized)}&order=totalrank&page=1";

        // 外部注入的测试 HttpClient 不占用全局限流器与 Cookie 预热状态
        if (httpClient != null)
        {
            return await SendSearchRequestAsync(httpClient, apiUrl, normalized, maxResults, ct).ConfigureAwait(false);
        }

        var client = App.GetService<IHttpClientFactory>()?.CreateClient(HttpClientNames.BilibiliGuide);
        if (client == null)
        {
            TaskControl.Logger.LogWarning("B 站搜索服务未获取到 IHttpClientFactory 客户端（{Name}）", HttpClientNames.BilibiliGuide);
            return Array.Empty<BilibiliVideoCandidate>();
        }

        await RateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_cookieWarmedUp)
            {
                try
                {
                    using var warmReq = new HttpRequestMessage(HttpMethod.Get, "https://www.bilibili.com/");
                    warmReq.Headers.TryAddWithoutValidation("User-Agent", DesktopChromeUserAgent);
                    warmReq.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
                    using var warmResp = await client.SendAsync(warmReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (warmResp.IsSuccessStatusCode)
                    {
                        _cookieWarmedUp = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                }
            }

            if (_lastRequestTick > 0)
            {
                var elapsedMs = Environment.TickCount64 - _lastRequestTick;
                if (elapsedMs < MinRequestIntervalMs)
                {
                    await Task.Delay((int)(MinRequestIntervalMs - elapsedMs), ct).ConfigureAwait(false);
                }
            }

            try
            {
                return await SendSearchRequestAsync(client, apiUrl, normalized, maxResults, ct).ConfigureAwait(false);
            }
            finally
            {
                _lastRequestTick = Environment.TickCount64;
            }
        }
        finally
        {
            RateGate.Release();
        }
    }

    private static async Task<IReadOnlyList<BilibiliVideoCandidate>> SendSearchRequestAsync(
        HttpClient client,
        string apiUrl,
        string normalizedKeyword,
        int maxResults,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        req.Headers.TryAddWithoutValidation("User-Agent", DesktopChromeUserAgent);
        req.Headers.TryAddWithoutValidation("Referer", "https://search.bilibili.com/");
        req.Headers.TryAddWithoutValidation("Origin", "https://search.bilibili.com");
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");

        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            TaskControl.Logger.LogWarning("B 站搜索接口 HTTP 请求失败：StatusCode={StatusCode} Keyword={Keyword}", (int)resp.StatusCode, normalizedKeyword);
            return Array.Empty<BilibiliVideoCandidate>();
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseSearchResponse(json, maxResults);
    }

    private static long ParsePlayCount(JToken? token)
    {
        if (token == null)
        {
            return 0;
        }

        if (token.Type == JTokenType.Integer)
        {
            return token.Value<long>();
        }

        var text = token.ToString().Trim();
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return 0;
    }
}
