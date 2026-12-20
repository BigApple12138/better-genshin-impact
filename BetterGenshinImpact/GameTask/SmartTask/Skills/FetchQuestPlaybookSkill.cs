using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// 联网获取并清洗原神任务攻略技能（BWIKI / Fandom MediaWiki API）。
/// 内置桌面 Chrome User-Agent、串行节流、EdgeOne WAF 567/514 冷却保护与本地磁盘缓存，
/// 避免在控制环中重复请求外网，并确定性剔除冗长的剧情对白。
/// </summary>
public sealed class FetchQuestPlaybookSkill : ISmartSkill
{
    private const string BwikiApiBase = "https://wiki.biligame.com/ys/api.php";
    private const string FandomApiBase = "https://genshin-impact.fandom.com/api.php";

    private const string DesktopChromeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private static readonly TimeSpan MinRequestInterval = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan WafCooldownDuration = TimeSpan.FromMinutes(3);
    private static readonly SemaphoreSlim RateGate = new(1, 1);
    private static DateTimeOffset _lastRequestUtc = DateTimeOffset.MinValue;
    private static DateTimeOffset _bwikiCooldownUntilUtc = DateTimeOffset.MinValue;

    private static readonly HttpClient SharedHttpClient = CreateDefaultHttpClient();

    private readonly HttpClient _httpClient;
    private readonly string _cacheDirectory;

    /// <summary>
    /// 创建联网攻略抓取技能。
    /// </summary>
    /// <param name="httpClient">可选的自定义 HttpClient（便于单测注入）。</param>
    /// <param name="cacheDirectory">可选的本地缓存目录，默认落在 User/AgentPlaybooks。</param>
    public FetchQuestPlaybookSkill(HttpClient? httpClient = null, string? cacheDirectory = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? Global.Absolute(Path.Combine("User", "AgentPlaybooks"))
            : cacheDirectory;
    }

    /// <inheritdoc />
    public string Name => "fetch_quest_playbook";

    /// <inheritdoc />
    public string Description =>
        "联网查询指定原神任务（剧情/世界任务）的精简流程与解谜攻略（参数：quest_title 任务名，source 可选 bwiki 或 fandom 默认 bwiki）。结果自动本地缓存并剥离冗长对白。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(GameRuntime runtime, AllConfig config, SmartSkillSession session,
        JObject args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var title = SmartArgumentReader.String(args, "quest_title");
        if (string.IsNullOrWhiteSpace(title))
        {
            return new SmartToolResult(false, "invalid_args", "缺少参数 quest_title（需要查询的任务名称）。");
        }

        var source = SmartArgumentReader.String(args, "source");
        var useFandom = string.Equals(source, "fandom", StringComparison.OrdinalIgnoreCase);
        var wikiKey = useFandom ? "fandom" : "bwiki";

        // 1. 优先命中本地磁盘缓存（避免重复访问外网触发 WAF）
        var cachePath = BuildCachePath(_cacheDirectory, wikiKey, title);
        if (File.Exists(cachePath))
        {
            try
            {
                var cached = await File.ReadAllTextAsync(cachePath, Encoding.UTF8, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(cached))
                {
                    session.ActivePlaybookSummary = BuildSessionSummary(title, cached);
                    return new SmartToolResult(true, "cache_hit", $"[本地缓存 {wikiKey}:{title}]\n{cached}");
                }
            }
            catch
            {
                // 缓存读取失败时静默降级为联网拉取
            }
        }

        if (!useFandom && DateTimeOffset.UtcNow < _bwikiCooldownUntilUtc)
        {
            var remain = (int)Math.Ceiling((_bwikiCooldownUntilUtc - DateTimeOffset.UtcNow).TotalSeconds);
            return new SmartToolResult(false, "waf_cooldown",
                $"BWIKI 触发了 EdgeOne 频控冷却（剩余约 {remain} 秒），请稍后重试或改用 source=\"fandom\"。");
        }

        // 2. 串行节流并请求 MediaWiki API
        var apiUrl = BuildApiUrl(useFandom, title);
        string body;
        HttpStatusCode statusCode;
        await RateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var sinceLast = DateTimeOffset.UtcNow - _lastRequestUtc;
            if (sinceLast < MinRequestInterval)
            {
                await Task.Delay(MinRequestInterval - sinceLast, ct).ConfigureAwait(false);
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", DesktopChromeUserAgent);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("Accept-Language", useFandom ? "en-US,en;q=0.9" : "zh-CN,zh;q=0.9");

            using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
            _lastRequestUtc = DateTimeOffset.UtcNow;
            statusCode = resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SmartToolResult(false, "network_error", $"拉取攻略失败：{ex.Message}");
        }
        finally
        {
            RateGate.Release();
        }

        if ((int)statusCode is 567 or 514)
        {
            if (!useFandom)
            {
                _bwikiCooldownUntilUtc = DateTimeOffset.UtcNow.Add(WafCooldownDuration);
            }

            return new SmartToolResult(false, "waf_blocked",
                $"攻略站返回 HTTP {(int)statusCode}（防爬拦截），已进入冷却，建议改用英文任务名查 Fandom 或先凭游戏内追踪推进。");
        }

        if ((int)statusCode < 200 || (int)statusCode >= 300)
        {
            return new SmartToolResult(false, "http_error", $"攻略站返回 HTTP {(int)statusCode}。");
        }

        // 3. 解析 formatversion=2 JSON 并确定性清洗 Wikitext
        var rawWikitext = ExtractWikitextFromMediaWikiJson(body);
        if (string.IsNullOrWhiteSpace(rawWikitext))
        {
            return new SmartToolResult(false, "page_not_found", $"未在 {wikiKey} 找到任务「{title}」的攻略页面。");
        }

        var cleaned = QuestPlaybookToolkit.StripWikitextBloat(rawWikitext);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return new SmartToolResult(false, "empty_content", $"任务「{title}」页面存在但未提取到有效流程步骤。");
        }

        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            await File.WriteAllTextAsync(cachePath, cleaned, new UTF8Encoding(false), ct).ConfigureAwait(false);
        }
        catch
        {
            // 写缓存失败不影响本次返回
        }

        session.ActivePlaybookSummary = BuildSessionSummary(title, cleaned);
        return new SmartToolResult(true, "ok", $"[{wikiKey}:{title}]\n{cleaned}");
    }

    private static string BuildSessionSummary(string title, string cleaned)
    {
        const int maxSessionChars = 1800;
        var body = cleaned.Length > maxSessionChars ? cleaned[..maxSessionChars] + "…" : cleaned;
        return $"任务「{title}」攻略要点：\n{body}";
    }

    /// <summary>
    /// 构造标准 MediaWiki Action API（formatversion=2）查询地址。
    /// </summary>
    internal static string BuildApiUrl(bool useFandom, string title)
    {
        var baseUrl = useFandom ? FandomApiBase : BwikiApiBase;
        var encodedTitle = Uri.EscapeDataString(title.Trim());
        return $"{baseUrl}?action=query&prop=revisions&titles={encodedTitle}&rvprop=timestamp|content&rvslots=main&redirects=1&format=json&formatversion=2";
    }

    /// <summary>
    /// 从 MediaWiki formatversion=2 JSON 中提取正文 Wikitext。
    /// </summary>
    internal static string? ExtractWikitextFromMediaWikiJson(string json)
    {
        try
        {
            var root = JObject.Parse(json);
            var pages = root["query"]?["pages"] as JArray;
            var firstPage = pages?.FirstOrDefault() as JObject;
            if (firstPage == null || firstPage.Value<bool?>("missing") == true)
            {
                return null;
            }

            var revisions = firstPage["revisions"] as JArray;
            var firstRev = revisions?.FirstOrDefault() as JObject;
            return firstRev?["slots"]?["main"]?["content"]?.Value<string>();
        }
        catch
        {
            return null;
        }
    }

    private static string BuildCachePath(string cacheDir, string wikiKey, string title)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{wikiKey}:{title.Trim().ToLowerInvariant()}")));
        return Path.Combine(cacheDir, $"{wikiKey}_{hash[..16]}.txt");
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        return client;
    }
}
