using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// follow_video_route：B 站攻略小窗离线视频路线自动跟跑桥接技能。
/// 支持列出已离线生成的视频路线（<c>action="list"</c>）并按分段自动交给原生 <see cref="PathExecutor"/> 跑图（<c>action="run"</c>），
/// 默认在路上触发主线/世界任务对话时安全停步并交回大脑继续处理剧情。
/// </summary>
public sealed class FollowVideoRouteSkill : ISmartSkill
{
    /// <inheritdoc />
    public string Name => "follow_video_route";

    /// <inheritdoc />
    public string Description =>
        "复用攻略小窗已离线生成的 B 站视频路线自动跑图或固化为永久资产（参数：action=\"list\"/\"run\"/\"compile\" 默认 run；query 可选 BV 号或标题关键词，有多条路线时建议先 list 再指定 query；segment_index 可选，-1 自动选离玩家最近分段；teleport_first 默认 false，开启时仅吸附附近真实官方锚点；stop_on_dialogue 默认 true 遇剧情对话即停步交回大脑）。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        JObject args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        ct.ThrowIfCancellationRequested();

        try
        {
            var action = (SmartArgumentReader.String(args, "action", "run") ?? "run").Trim().ToLowerInvariant();
            var query = SmartArgumentReader.String(args, "query");
            var routes = VideoRoutePathingBridge.ListRoutes(query: query);

            if (action == "list")
            {
                if (routes.Count == 0)
                {
                    return new SmartToolResult(true, "no_routes",
                        "本地未找到已生成的 B 站离线视频路线（目录：User\\GuideWindow\\Routes）。请先在攻略小窗生成全程路线。");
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
                    string.IsNullOrWhiteSpace(query)
                        ? "本地未找到任何 B 站离线视频路线，请先在攻略小窗生成全程路线。"
                        : $"未找到匹配「{query}」的 B 站离线视频路线。");
            }

            // 命中多条路线且未精确匹配 BV 号时提示缩小关键词，避免静默跟跑错视频
            if (routes.Count > 1
                && (string.IsNullOrWhiteSpace(query)
                    || !string.Equals(routes[0].Bvid, query.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                var names = string.Join("、", routes.Take(5).Select(r => $"{r.Bvid}({r.Title})"));
                return new SmartToolResult(false, "route_ambiguous",
                    $"本地存在 {routes.Count} 条匹配视频路线（{names}…），请传入精确 BV 号或更具体的标题关键词。");
            }

            var selectedSummary = routes[0];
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
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能任务：follow_video_route 执行异常");
            return new SmartToolResult(false, "exception", $"执行视频路线异常：{e.Message}");
        }
    }
}
