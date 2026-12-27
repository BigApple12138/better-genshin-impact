using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GuideRoute;
using BetterGenshinImpact.Service.Guide;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

public sealed class FollowVideoRouteSkill : ISmartSkill
{
    private readonly IGuideWindowService? _guideWindowService;
    private readonly GuideRouteService? _guideRouteService;
    private readonly HttpClient? _httpClient;

    public FollowVideoRouteSkill(
        IGuideWindowService? guideWindowService = null,
        GuideRouteService? guideRouteService = null,
        HttpClient? httpClient = null)
    {
        _guideWindowService = guideWindowService;
        _guideRouteService = guideRouteService;
        _httpClient = httpClient;
    }

    public string Name => "follow_video_route";

    public string Description =>
        "B 站攻略小窗与离线视频路线全自动技能（参数：action=\"list\"/\"search\"/\"open\"/\"generate\"/\"auto\"/\"compile\"/\"run\" 默认 run；query 为关键词或 BV 号，区域开荒请搜「地区+开荒/全锚点七天神像/宝箱神瞳一条龙」而非零散隐藏锚点；url 可选 B 站完整链接；page 可选分P号默认 1；segment_index 可选，-1 自动选离玩家最近分段；teleport_first 默认 false；stop_on_dialogue 默认 true 遇对话即停步交回大脑；auto 一键完成搜视频→自动打开攻略小窗→离线生成全程路线→固化资产→自动跟跑）。";

    public async Task<SmartToolResult> ExecuteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        JObject args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        ct.ThrowIfCancellationRequested();

        try
        {
            var action = (SmartArgumentReader.String(args, "action", "run") ?? "run").Trim().ToLowerInvariant();
            var query = SmartArgumentReader.String(args, "query");
            var urlArg = SmartArgumentReader.String(args, "url");
            var bvidArg = SmartArgumentReader.String(args, "bvid");
            var page = SmartArgumentReader.Int(args, "page", 1, 999, 1);

            if (action == "search")
            {
                return await ExecuteSearchAsync(query, ct).ConfigureAwait(false);
            }

            if (action == "open")
            {
                return await ExecuteOpenAsync(urlArg, bvidArg, query, page, ct).ConfigureAwait(false);
            }

            if (action == "generate")
            {
                return await ExecuteGenerateAsync(urlArg, bvidArg, query, page, args, ct).ConfigureAwait(false);
            }

            if (action == "auto")
            {
                ArgumentNullException.ThrowIfNull(runtime);
                return await ExecuteAutoAsync(runtime, config, session, urlArg, bvidArg, query, page, args, ct).ConfigureAwait(false);
            }

            var effectiveQuery = !string.IsNullOrWhiteSpace(bvidArg) ? bvidArg : query;
            var routes = VideoRoutePathingBridge.ListRoutes(query: effectiveQuery);

            if (action == "list")
            {
                if (routes.Count == 0)
                {
                    return new SmartToolResult(true, "no_routes",
                        "本地未找到已生成的 B 站离线视频路线（目录：User\\GuideWindow\\Routes）。可直接调用 follow_video_route(action=\"auto\", query=\"任务或地区名\") 自动搜视频、打开攻略小窗并离线生成路线。");
                }

                var sb = new StringBuilder();
                sb.Append($"共找到 {routes.Count} 条 B 站离线视频路线（按最新排序）：");
                foreach (var r in routes.Take(8))
                {
                    sb.AppendLine();
                    sb.Append($"- {r.Bvid} P{r.Page}「{r.Title}」({r.SegmentCount} 段，{r.TotalPoints} 点)");
                }

                return new SmartToolResult(true, "ok", sb.ToString());
            }

            if (routes.Count == 0)
            {
                return new SmartToolResult(false, "no_routes",
                    string.IsNullOrWhiteSpace(effectiveQuery)
                        ? "本地未找到任何 B 站离线视频路线，可调用 follow_video_route(action=\"auto\", query=\"...\") 自动搜索并生成。"
                        : $"未找到匹配「{effectiveQuery}」的 B 站离线视频路线，可调用 follow_video_route(action=\"auto\", query=\"{effectiveQuery}\") 自动搜索并生成。");
            }

            if (routes.Count > 1
                && (string.IsNullOrWhiteSpace(effectiveQuery)
                    || !string.Equals(routes[0].Bvid, effectiveQuery.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                var names = string.Join("、", routes.Take(5).Select(r => $"{r.Bvid}({r.Title})"));
                return new SmartToolResult(false, "route_ambiguous",
                    $"本地存在 {routes.Count} 条匹配视频路线（{names}…），请传入精确 BV 号或更具体的标题关键词。");
            }

            var selectedSummary = routes[0];
            if (action != "compile")
            {
                ArgumentNullException.ThrowIfNull(runtime);
            }

            return await ExecuteLocalRouteAsync(runtime, config, session, selectedSummary, action, args, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能任务：follow_video_route 执行异常");
            return new SmartToolResult(false, "exception", $"执行视频路线异常：{e.Message}");
        }
    }

    private async Task<SmartToolResult> ExecuteSearchAsync(string? query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return new SmartToolResult(false, "invalid_args", "缺少参数 query（请输入要搜索的 B 站攻略关键词，例如“纳塔 开荒 全锚点 七天神像”或“纳塔 5.0 宝箱 一条龙”）。");
        }

        var candidates = await BilibiliGuideSearcher.SearchVideosAsync(query, 5, _httpClient, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return new SmartToolResult(false, "search_empty", $"未在 B 站搜到与「{query}」相关的攻略视频，请换更简短的关键词或直接提供 BV 号。");
        }

        var sb = new StringBuilder();
        sb.Append($"在 B 站找到 {candidates.Count} 条相关攻略视频：");
        foreach (var item in candidates)
        {
            sb.AppendLine();
            sb.Append($"- {item.Bvid}「{item.Title}」UP:{item.Author} 时长:{item.Duration} 播放:{item.PlayCount}");
        }

        sb.AppendLine();
        sb.Append($"可直接调用 follow_video_route(action=\"auto\", bvid=\"{candidates[0].Bvid}\") 自动打开小窗、生成离线路线并跟跑。");
        return new SmartToolResult(true, "ok", sb.ToString());
    }

    private async Task<SmartToolResult> ExecuteOpenAsync(
        string? urlArg,
        string? bvidArg,
        string? query,
        int page,
        CancellationToken ct)
    {
        var resolved = await ResolveVideoTargetAsync(urlArg, bvidArg, query, page, ct).ConfigureAwait(false);
        if (!resolved.Success)
        {
            return new SmartToolResult(false, resolved.Reason, resolved.Message);
        }

        var guideWindow = _guideWindowService ?? App.GetService<IGuideWindowService>();
        if (guideWindow == null || !guideWindow.IsAvailable)
        {
            return new SmartToolResult(false, "guide_window_unavailable", "当前实例不支持悬浮攻略小窗（仅主实例可用）。");
        }

        guideWindow.Open(new GuideOpenRequest(resolved.Url!, GuideOpenSource.User));
        TaskControl.Logger.LogInformation("智能任务：已自动打开攻略小窗加载 {Bvid} ({Url})", resolved.Bvid ?? "url", resolved.Url);
        return new SmartToolResult(true, "opened",
            $"已自动打开攻略小窗并加载 {resolved.Bvid ?? resolved.Url}{(string.IsNullOrWhiteSpace(resolved.Title) ? string.Empty : $"「{resolved.Title}」")}。");
    }

    private async Task<SmartToolResult> ExecuteGenerateAsync(
        string? urlArg,
        string? bvidArg,
        string? query,
        int page,
        JObject args,
        CancellationToken ct)
    {
        var (result, errorMessage) = await OpenAndGenerateInternalAsync(urlArg, bvidArg, query, page, args, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return new SmartToolResult(false, result.Reason, errorMessage);
        }

        var compiledNote = TryCompileRouteSummary(result.FilePath!, ct);
        return new SmartToolResult(true, "generated",
            $"已完成 B 站视频 {result.Bvid} P{result.Page}「{result.Title}」的离线路线生成（共 {result.SegmentCount} 段）。{compiledNote}");
    }

    private async Task<SmartToolResult> ExecuteAutoAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        string? urlArg,
        string? bvidArg,
        string? query,
        int page,
        JObject args,
        CancellationToken ct)
    {
        var directBvid = ExtractDirectBvid(bvidArg, urlArg, query);

        var localQuery = directBvid ?? query;
        if (!string.IsNullOrWhiteSpace(localQuery))
        {
            var localRoutes = VideoRoutePathingBridge.ListRoutes(query: localQuery);
            VideoRouteSummary? matchedLocal = null;
            if (directBvid != null)
            {
                matchedLocal = localRoutes.FirstOrDefault(r =>
                    string.Equals(r.Bvid, directBvid, StringComparison.OrdinalIgnoreCase)
                    && r.Page == page);
            }
            else if (localRoutes.Count == 1 && localRoutes[0].Page == page)
            {
                matchedLocal = localRoutes[0];
            }

            if (matchedLocal != null)
            {
                TaskControl.Logger.LogInformation("智能任务：命中本地已有视频离线路线 {Bvid} P{Page}，跳过重复生成直接跟跑", matchedLocal.Bvid, matchedLocal.Page);
                return await ExecuteLocalRouteAsync(runtime, config, session, matchedLocal, "run", args, ct).ConfigureAwait(false);
            }
        }

        var (result, errorMessage) = await OpenAndGenerateInternalAsync(urlArg, bvidArg, query, page, args, ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return new SmartToolResult(false, result.Reason, errorMessage);
        }

        var summary = new VideoRouteSummary(
            result.FilePath!,
            result.Bvid ?? string.Empty,
            result.Page,
            result.Title ?? string.Empty,
            string.Empty,
            result.SegmentCount,
            0,
            DateTime.UtcNow);

        TryCompileRouteSummary(result.FilePath!, ct);
        return await ExecuteLocalRouteAsync(runtime, config, session, summary, "run", args, ct).ConfigureAwait(false);
    }

    private static string? ExtractDirectBvid(string? bvidArg, string? urlArg, string? query) =>
        BilibiliGuideSearcher.TryExtractBvid(bvidArg)
        ?? BilibiliGuideSearcher.TryExtractBvid(urlArg)
        ?? BilibiliGuideSearcher.TryExtractBvid(query);

    private async Task<(GuideRouteGenerateResult Result, string ErrorMessage)> OpenAndGenerateInternalAsync(
        string? urlArg,
        string? bvidArg,
        string? query,
        int page,
        JObject args,
        CancellationToken ct)
    {
        var resolved = await ResolveVideoTargetAsync(urlArg, bvidArg, query, page, ct).ConfigureAwait(false);
        if (!resolved.Success)
        {
            return (new GuideRouteGenerateResult(false, resolved.Reason, null, 0, null, null, 0), resolved.Message);
        }

        var guideWindow = _guideWindowService ?? App.GetService<IGuideWindowService>();
        if (guideWindow == null || !guideWindow.IsAvailable)
        {
            return (new GuideRouteGenerateResult(false, "guide_window_unavailable", null, 0, null, null, 0),
                "当前实例不支持悬浮攻略小窗（仅主实例可用）。");
        }

        var routeService = _guideRouteService ?? App.GetService<GuideRouteService>();
        if (routeService == null)
        {
            return (new GuideRouteGenerateResult(false, "guide_route_unavailable", null, 0, null, null, 0),
                "视频离线路线服务未就绪。");
        }

        guideWindow.Open(new GuideOpenRequest(resolved.Url!, GuideOpenSource.User));
        TaskControl.Logger.LogInformation("智能任务：已自动打开攻略小窗，等待加载并离线生成路线：{Bvid} ({Url})", resolved.Bvid ?? "url", resolved.Url);

        var loadTimeoutSec = SmartArgumentReader.Int(args, "load_timeout_seconds", 5, 90, 30);
        var genTimeoutSec = SmartArgumentReader.Int(args, "generate_timeout_seconds", 30, 600, 180);

        var genResult = await routeService.GenerateForAgentAsync(
            resolved.Bvid,
            TimeSpan.FromSeconds(loadTimeoutSec),
            TimeSpan.FromSeconds(genTimeoutSec),
            ct,
            expectedPage: page).ConfigureAwait(false);

        if (!genResult.Success || string.IsNullOrWhiteSpace(genResult.FilePath))
        {
            return (new GuideRouteGenerateResult(false, genResult.Reason, genResult.Bvid, genResult.Page, genResult.Title, genResult.FilePath, genResult.SegmentCount),
                $"离线生成视频路线失败（{genResult.Reason}）。若视频画质低于 1080P、处于纯黑雾未开神像区域或未包含小地图画面，请换视频或先点亮附近七天神像。");
        }

        return (genResult, string.Empty);
    }

    private async Task<(bool Success, string Reason, string Message, string? Url, string? Bvid, string? Title)> ResolveVideoTargetAsync(
        string? urlArg,
        string? bvidArg,
        string? query,
        int page,
        CancellationToken ct)
    {
        var extractedBvid = ExtractDirectBvid(bvidArg, urlArg, query);

        if (!string.IsNullOrEmpty(extractedBvid))
        {
            var url = BilibiliGuideSearcher.IsAllowedBilibiliUrl(urlArg)
                ? urlArg!.Trim()
                : BilibiliGuideSearcher.BuildVideoUrl(extractedBvid, page);
            return (true, "ok", string.Empty, url, extractedBvid, null);
        }

        if (!string.IsNullOrWhiteSpace(urlArg))
        {
            if (!BilibiliGuideSearcher.IsAllowedBilibiliUrl(urlArg))
            {
                return (false, "invalid_url", "仅支持合法的 B 站视频链接（bilibili.com / b23.tv）。", null, null, null);
            }

            return (true, "ok", string.Empty, urlArg.Trim(), null, null);
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return (false, "invalid_args", "缺少参数：请提供 url、bvid 或 query（B 站搜索关键词）。", null, null, null);
        }

        var candidates = await BilibiliGuideSearcher.SearchVideosAsync(query, 3, _httpClient, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            return (false, "search_empty", $"未在 B 站搜到与「{query}」相关的攻略视频，请换关键词或直接传入 BV 号。", null, null, null);
        }

        var best = candidates[0];
        var bestUrl = page > 1 ? BilibiliGuideSearcher.BuildVideoUrl(best.Bvid, page) : best.Url;
        return (true, "ok", string.Empty, bestUrl, best.Bvid, best.Title);
    }

    private static string TryCompileRouteSummary(string routeFilePath, CancellationToken ct)
    {
        try
        {
            var routeFile = VideoRoutePathingBridge.TryLoadRouteFile(routeFilePath);
            if (routeFile == null || routeFile.Route.Segments.Count == 0)
            {
                return string.Empty;
            }

            var compiled = VideoRouteAssetCompiler.CompileAndSaveAssets(routeFile, ct: ct);
            return compiled.Count > 0
                ? $"已自动固化 {compiled.Count} 个标准追踪资产到 User\\AutoPathing\\VideoAssets。"
                : string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TaskControl.Logger.LogDebug(ex, "智能任务：自动固化视频路线资产失败，不影响本次跟跑");
            return string.Empty;
        }
    }

    private static async Task<SmartToolResult> ExecuteLocalRouteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        VideoRouteSummary selectedSummary,
        string action,
        JObject args,
        CancellationToken ct)
    {
        var routeFile = VideoRoutePathingBridge.TryLoadRouteFile(selectedSummary.FilePath);
        if (routeFile == null || routeFile.Route.Segments.Count == 0)
        {
            return new SmartToolResult(false, "route_invalid", $"无法解析视频路线文件：{selectedSummary.FilePath}");
        }

        if (action == "compile")
        {
            var compiled = VideoRouteAssetCompiler.CompileAndSaveAssets(routeFile, ct: ct);
            if (compiled.Count == 0)
            {
                return new SmartToolResult(false, "compile_empty", "该视频路线没有可固化的有效分段。");
            }

            var sb = new StringBuilder();
            sb.Append($"已将视频 {selectedSummary.Bvid}「{selectedSummary.Title}」固化为 {compiled.Count} 个标准地图追踪资产（目录：User\\AutoPathing\\VideoAssets）：");
            foreach (var item in compiled.Take(8))
            {
                sb.AppendLine();
                var anchorNote = string.IsNullOrEmpty(item.SnappedAnchorName) ? "无近邻锚点" : $"已吸附锚点「{item.SnappedAnchorName}」";
                sb.Append($"- 段{item.SegmentIndex + 1}[{item.MapName}] {item.PointCount} 点（{anchorNote}）");
            }

            return new SmartToolResult(true, "compiled", sb.ToString());
        }

        var requestedSeg = SmartArgumentReader.Int(args, "segment_index", -1, routeFile.Route.Segments.Count - 1, -1);
        var segIndex = requestedSeg >= 0
            ? requestedSeg
            : VideoRoutePathingBridge.FindNearestSegmentIndex(routeFile, session.LastPlayerPosition);
        if (routeFile.Route.Segments[segIndex].Points is not { Count: > 0 })
        {
            var nonEmpty = routeFile.Route.Segments
                .Select((s, idx) => (s, idx))
                .FirstOrDefault(x => x.s.Points is { Count: > 0 });
            if (nonEmpty.s == null)
            {
                return new SmartToolResult(false, "route_empty_segment", "该视频路线所有分段均为空，请重新生成全程路线。");
            }

            segIndex = nonEmpty.idx;
        }

        var teleportFirst = SmartArgumentReader.Bool(args, "teleport_first", false);
        var stopOnDialogue = SmartArgumentReader.Bool(args, "stop_on_dialogue", true);

        var (task, snappedAnchor) = VideoRouteAssetCompiler.BuildSmoothedPathingTask(routeFile, segIndex, snapAnchorAtStart: teleportFirst, ct: ct);
        if (!string.IsNullOrEmpty(snappedAnchor))
        {
            TaskControl.Logger.LogInformation("智能任务：视频路线首点已吸附官方锚点「{Anchor}」", snappedAnchor);
        }

        var executor = new PathExecutor(runtime, config, ct);
        var stoppedForDialogue = false;
        if (stopOnDialogue)
        {
            executor.EndAction = ra =>
            {
                if (Bv.IsInTalkUi(ra))
                {
                    stoppedForDialogue = true;
                    return true;
                }

                return false;
            };
        }

        TaskControl.Logger.LogInformation(
            "智能任务：开始执行 B 站离线视频路线 {Bvid} P{Page}「{Title}」第 {Seg}/{Total} 段（{Count} 个路径点）",
            selectedSummary.Bvid, selectedSummary.Page, selectedSummary.Title, segIndex + 1, routeFile.Route.Segments.Count, task.Positions.Count);

        var pathResult = await executor.Pathing(task).ConfigureAwait(false);
        if (!stoppedForDialogue && stopOnDialogue)
        {
            using var postRa = runtime.CaptureToRectArea();
            stoppedForDialogue = Bv.IsInTalkUi(postRa);
        }

        if (stoppedForDialogue)
        {
            return new SmartToolResult(true, "dialogue_triggered",
                $"跟跑视频路线 {selectedSummary.Bvid} 第 {segIndex + 1}/{routeFile.Route.Segments.Count} 段途中已触发剧情对话并安全停步，请立即调用 auto_dialogue。");
        }

        var nextHint = segIndex + 1 < routeFile.Route.Segments.Count
            ? $"如需继续下一段，可调用 follow_video_route(query=\"{selectedSummary.Bvid}\", segment_index={segIndex + 1})。"
            : "本视频路线全部分段已执行完毕。";

        if (pathResult.IsSuccess)
        {
            return new SmartToolResult(true, "ok",
                $"已完成视频路线 {selectedSummary.Bvid} 第 {segIndex + 1}/{routeFile.Route.Segments.Count} 段（共 {task.Positions.Count} 个路径点）。{nextHint}");
        }

        return new SmartToolResult(false, "pathing_incomplete",
            $"视频路线第 {segIndex + 1} 段未完全走完：{pathResult.ErrorMessage ?? "未知原因"}。请结合截图决定续跑、换段或人工接管。");
    }
}
