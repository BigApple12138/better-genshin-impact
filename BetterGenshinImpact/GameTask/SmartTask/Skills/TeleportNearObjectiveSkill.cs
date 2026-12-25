using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.QuickTeleport.Assets;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// teleport_near_objective：地图感知传送与路径执行技能。
/// 1. 打开任务菜单定位大地图到当前追踪委托，读取目标真实提瓦特坐标；
/// 2. 优先匹配 <c>User\AutoPathing</c> 下现成委托路径脚本，命中时直接交由 BetterGI 原生 <see cref="PathExecutor"/> 沿桥/大路安全抵达；
/// 3. 未命中现成路径时，计算目标附近最多 5 个候选传送点（记录方位与是否曾因地形受阻），支持自动跳过已受阻传送点或由 LLM 指定 <c>candidate_index</c> 切换同岸/高处传送点，并通过 <see cref="TpTask"/> 精准传送；
/// 4. 若大地图坐标无法识别（如特殊地图），自动兜底回退为屏幕中心最近传送点图标点击。
/// </summary>
public sealed class TeleportNearObjectiveSkill : ISmartSkill
{
    private const int QuestMenuOpenDelayMs = 800;
    private const int TrackButtonClickIntervalMs = 300;
    private const int MapReadyDelayMs = 1500;
    private const int WaypointPanelDelayMs = 500;
    private const int TeleportCompleteDelayMs = 2000;
    private const int MainUiWaitTimeoutMs = 10000;
    private const int MainUiPollIntervalMs = 250;
    private const int MaxCandidateTeleports = 5;

    /// <inheritdoc />
    public string Name => "teleport_near_objective";

    /// <inheritdoc />
    public string Description =>
        "读取当前追踪目标的真实提瓦特坐标：若命中本地委托路径脚本则沿路自动跑图；否则列出目标附近 5 个候选传送点并精准传送（可选参数 candidate_index 0~4 用于地形受阻时换同侧/高处传送点，use_pathing 默认 true）。结果码：ok / no_objective / teleport_failed。";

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

        var candidateIndex = SmartArgumentReader.Int(args, "candidate_index", -1, MaxCandidateTeleports - 1, -1);
        var usePathing = SmartArgumentReader.Bool(args, "use_pathing", true);
        // 显式序号越界/无候选时重置为 -1，避免永久短路 use_pathing 路径层
        if (candidateIndex >= 0 && candidateIndex >= session.CandidateTeleports.Count)
        {
            candidateIndex = -1;
        }

        var enteredMapOrMenu = false;
        var teleported = false;
        var normalEnded = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var tracker = new TrackerReader();

            // 1. 前置检查：需要处于主界面且当前有追踪目标
            string? initialTrackerText = null;
            double? initialDistance = null;
            using (var initial = runtime.CaptureToRectArea())
            {
                if (!Bv.IsInMainUi(initial))
                {
                    return new SmartToolResult(false, "teleport_failed", "当前不在主界面，无法打开任务菜单");
                }

                var initialTracker = tracker.Read(initial);
                initialTrackerText = initialTracker?.Text;
                initialDistance = initialTracker?.DistanceMeters;
                if (initialTrackerText == null)
                {
                    return new SmartToolResult(false, "no_objective", "当前没有追踪中的委托目标");
                }
            }

            // 1.5 若用户/LLM 显式指定了 candidate_index 且会话里已有目标附近的候选传送点，可直接用 TpTask 精准传送，无需重复进 J 菜单
            if (candidateIndex >= 0 && candidateIndex < session.CandidateTeleports.Count)
            {
                var explicitCandidate = session.CandidateTeleports[candidateIndex];
                // 显式候选已受阻时回退到最近未受阻候选，避免重复传送走不通的点
                if (explicitCandidate.Failed)
                {
                    explicitCandidate = session.CandidateTeleports.FirstOrDefault(c => !c.Failed) ?? explicitCandidate;
                }
                var explicitMapName = !string.IsNullOrWhiteSpace(session.ObjectiveWorldPosition?.MapName)
                    ? session.ObjectiveWorldPosition!.MapName
                    : nameof(MapTypes.Teyvat);
                var tpTaskDirect = new TpTask(runtime, config, ct);
                enteredMapOrMenu = true;
                TaskControl.Logger.LogInformation("智能任务：按指定候选序号 [{Index}] 传送至「{Name}」({X:0.#}, {Y:0.#})[{Map}]",
                    candidateIndex, explicitCandidate.Name, explicitCandidate.X, explicitCandidate.Y, explicitMapName);
                await tpTaskDirect.Tp(explicitCandidate.X, explicitCandidate.Y, explicitMapName).ConfigureAwait(false);
                session.LastTeleportId = explicitCandidate.Id;
                teleported = true;
                return new SmartToolResult(true, "ok",
                    $"已切换到候选传送点 [{explicitCandidate.Index}] {explicitCandidate.Name}（相对目标 {explicitCandidate.DirectionFromObjective}）");
            }

            // 2. 按 J 打开任务菜单，双击右下角“切换追踪”按钮让地图以任务点为中心
            InputHub.Foreground.SimulateAction(GIActions.OpenQuestMenu);
            enteredMapOrMenu = true;
            await runtime.Delay(QuestMenuOpenDelayMs, ct);
            using (var questCapture = runtime.CaptureToRectArea())
            {
                var scale = questCapture.GetAssetScale();
                var offsetX = (int)Math.Round(250 * scale);
                var offsetY = (int)Math.Round(60 * scale);
                using var trackButton = questCapture.Derive(
                    Math.Max(0, questCapture.Width - offsetX),
                    Math.Max(0, questCapture.Height - offsetY));
                trackButton.Click();
                await runtime.Delay(TrackButtonClickIntervalMs, ct);
                trackButton.Click();
            }

            await runtime.Delay(MapReadyDelayMs, ct);

            // 3. 尝试读取大地图中心（即当前追踪目标）的真实坐标：优先提瓦特，若玩家当前处于独立地图则补充尝试该地图
            var tpTask = new TpTask(runtime, config, ct);
            var candidateMaps = new List<string> { nameof(MapTypes.Teyvat) };
            if (!string.IsNullOrWhiteSpace(session.LastPlayerPosition?.MapName)
                && !string.Equals(session.LastPlayerPosition.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
            {
                candidateMaps.Insert(0, session.LastPlayerPosition.MapName);
            }

            Point2f? objectivePos = null;
            var resolvedMapName = nameof(MapTypes.Teyvat);
            foreach (var mapName in candidateMaps)
            {
                for (var attempt = 0; attempt < 2 && objectivePos == null; attempt++)
                {
                    try
                    {
                        var found = tpTask.GetPositionFromBigMapNullable(mapName);
                        if (found is { } fp && (Math.Abs(fp.X) > 0.01f || Math.Abs(fp.Y) > 0.01f))
                        {
                            objectivePos = fp;
                            resolvedMapName = mapName;
                        }
                    }
                    catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                    {
                        TaskControl.Logger.LogDebug(e, "智能任务：大地图 {Map} 坐标识别失败（第 {Attempt} 次）", mapName, attempt + 1);
                    }
                }

                if (objectivePos != null)
                {
                    break;
                }
            }

            if (objectivePos is { } objPos && (Math.Abs(objPos.X) > 0.01f || Math.Abs(objPos.Y) > 0.01f))
            {
                session.ObjectiveWorldPosition = new MapCoordinate(
                    Math.Round(objPos.X, 1),
                    Math.Round(objPos.Y, 1),
                    resolvedMapName);
                TaskControl.Logger.LogInformation("智能任务：识别到追踪目标坐标 ({X:0.#}, {Y:0.#})[{Map}]", objPos.X, objPos.Y, resolvedMapName);

                // 3.1 第一层：仅每日委托模式匹配本地 User\AutoPathing 现成委托路径，主线/通用代理跳过以免误套委托路线
                if (usePathing && session.UseCommissionPathMatcher && candidateIndex < 0
                    && string.Equals(resolvedMapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
                {
                    var pathRes = await TryRunMatchedPathAsync(runtime, config, session, initialTrackerText, objPos, ct)
                        .ConfigureAwait(false);
                    if (pathRes != null)
                    {
                        teleported = true;
                        return pathRes;
                    }
                }

                // 3.2 第二层：计算目标附近 5 个候选传送点（优先大世界锚点与七天神像，过滤秘境点以免点到未解锁秘境报错）
                var rawNearest = tpTask.GetNearestNTpPoints(objPos.X, objPos.Y, resolvedMapName, MaxCandidateTeleports * 3);
                var nearestPoints = FilterOverworldWaypoints(rawNearest, MaxCandidateTeleports);
                if (nearestPoints.Count > 0)
                {
                    var summaries = BuildCandidateSummaries(nearestPoints, objPos.X, objPos.Y, session.FailedTeleportIds);
                    session.CandidateTeleports.Clear();
                    session.CandidateTeleports.AddRange(summaries);

                    var chosen = SelectCandidateTeleport(summaries, candidateIndex);
                    if (chosen != null)
                    {
                        TaskControl.Logger.LogInformation("智能任务：精准传送至候选 [{Index}]「{Name}」（相对目标 {Dir}）[{Map}]",
                            chosen.Index, chosen.Name, chosen.DirectionFromObjective, resolvedMapName);
                        await tpTask.Tp(chosen.X, chosen.Y, resolvedMapName).ConfigureAwait(false);
                        session.LastTeleportId = chosen.Id;
                        teleported = true;
                        return new SmartToolResult(true, "ok",
                            $"已精准传送到 [{chosen.Index}] {chosen.Name}（目标坐标 ({objPos.X:0.#},{objPos.Y:0.#})[{resolvedMapName}]，传送点位于目标{chosen.DirectionFromObjective}，共 {summaries.Count} 个候选点可切换）");
                    }
                }
            }

            // 3.5 J 菜单未能跳入大地图读到目标坐标时，若会话已有目标坐标或玩家就近（≤250m），
            //     先用近似游戏坐标兜底匹配本地委托路径；仍未命中且已知目标坐标或身处附近（≤120m）时直接算最近锚点传送
            //     （过滤异常图像像素值，且不覆盖 ObjectiveWorldPosition）
            MapCoordinate? fallbackCoord = session.ObjectiveWorldPosition;
            if (fallbackCoord == null && session.LastPlayerPosition != null && (initialDistance == null || initialDistance <= 250))
            {
                fallbackCoord = session.LastPlayerPosition;
            }
            if (fallbackCoord != null && (Math.Abs(fallbackCoord.X) >= 15000 || Math.Abs(fallbackCoord.Y) >= 15000))
            {
                fallbackCoord = null;
            }

            if (fallbackCoord != null)
            {
                var fallbackPos = new Point2f((float)fallbackCoord.X, (float)fallbackCoord.Y);
                if (usePathing && session.UseCommissionPathMatcher && candidateIndex < 0)
                {
                    TaskControl.Logger.LogInformation("智能委托：未从大地图读到目标坐标，改用近似坐标 ({X:0.#}, {Y:0.#}) 兜底匹配本地路径",
                        fallbackPos.X, fallbackPos.Y);
                    var fallbackPathRes = await TryRunMatchedPathAsync(runtime, config, session, initialTrackerText, fallbackPos, ct)
                        .ConfigureAwait(false);
                    if (fallbackPathRes != null)
                    {
                        teleported = true;
                        return fallbackPathRes;
                    }
                }

                if (session.ObjectiveWorldPosition != null || initialDistance is <= 120)
                {
                    var rawFallback = tpTask.GetNearestNTpPoints(fallbackPos.X, fallbackPos.Y, nameof(MapTypes.Teyvat), MaxCandidateTeleports * 3);
                    var fallbackWaypoints = FilterOverworldWaypoints(rawFallback, MaxCandidateTeleports);
                    if (fallbackWaypoints.Count > 0)
                    {
                        var summaries = BuildCandidateSummaries(fallbackWaypoints, fallbackPos.X, fallbackPos.Y, session.FailedTeleportIds);
                        session.CandidateTeleports.Clear();
                        session.CandidateTeleports.AddRange(summaries);

                        var chosen = SelectCandidateTeleport(summaries, candidateIndex);
                        if (chosen != null)
                        {
                            TaskControl.Logger.LogInformation("智能委托：使用近似坐标 ({X:0.#}, {Y:0.#}) 兜底传送至 [{Index}]「{Name}」",
                                fallbackPos.X, fallbackPos.Y, chosen.Index, chosen.Name);
                            // 退出 J 任务菜单前先确认不在对话界面，以免误按 ESC 退出对话
                            using (var preReturn = runtime.CaptureToRectArea())
                            {
                                if (Bv.IsInTalkUi(preReturn))
                                {
                                    return new SmartToolResult(false, "teleport_failed", "当前处于对话界面，已取消兜底传送以免按 ESC 退出对话");
                                }
                            }

                            // J 任务菜单未跳入大地图时先回到主界面，避免 TpOnce 在任务面板下开图失败
                            await new ReturnMainUiTask(runtime).Start(ct).ConfigureAwait(false);
                            await tpTask.Tp(chosen.X, chosen.Y, nameof(MapTypes.Teyvat)).ConfigureAwait(false);
                            session.LastTeleportId = chosen.Id;
                            teleported = true;
                            return new SmartToolResult(true, "ok",
                                $"已兜底传送到 [{chosen.Index}] {chosen.Name}（近似坐标 ({fallbackPos.X:0.#},{fallbackPos.Y:0.#})，传送点位于目标{chosen.DirectionFromObjective}，共 {summaries.Count} 个候选点可切换）");
                        }
                    }
                }
            }

            // 4. 兜底回退：无法识别大地图坐标时，沿用屏幕中心最近传送点图标点击
            using (var mapCapture = runtime.CaptureToRectArea())
            {
                var icons = MatchTemplateHelper.MatchMultiPicForOnePic(
                    mapCapture.CacheGreyMat,
                    QuickTeleportAssets.Get(mapCapture).MapChooseIconGreyMatList);
                var nearest = SelectNearestIcon(icons, mapCapture.Width, mapCapture.Height);
                if (nearest == null)
                {
                    return new SmartToolResult(false, "teleport_failed", "地图上未找到可用的传送点图标");
                }

                using var iconRa = mapCapture.Derive(nearest.Value);
                iconRa.Click();
            }

            await runtime.Delay(WaypointPanelDelayMs, ct);
            await TryConfirmTeleportPanelAsync(runtime, ct);
            await runtime.Delay(TeleportCompleteDelayMs, ct);

            using (var afterTeleport = runtime.CaptureToRectArea())
            {
                if (Bv.IsInBigMapUi(afterTeleport))
                {
                    return new SmartToolResult(false, "teleport_failed", "点击传送点后仍在大地图界面，传送失败");
                }
            }

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < MainUiWaitTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                using (var current = runtime.CaptureToRectArea())
                {
                    if (Bv.IsInMainUi(current))
                    {
                        teleported = true;
                        TaskControl.Logger.LogInformation("智能委托：已通过屏幕兜底传送到追踪目标附近");
                        return new SmartToolResult(true, "ok", "已传送到追踪目标附近的传送点");
                    }
                }

                await runtime.Delay(MainUiPollIntervalMs, ct);
            }

            return new SmartToolResult(false, "teleport_failed", "传送后等待进入主界面超时（10 秒）");
        }
        catch (NormalEndException)
        {
            normalEnded = true;
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：teleport_near_objective 执行失败");
            return new SmartToolResult(false, "exception", $"传送异常：{e.Message}");
        }
        finally
        {
            if (enteredMapOrMenu && !teleported && !normalEnded && !ct.IsCancellationRequested)
            {
                try
                {
                    bool needReturn;
                    using (var capture = runtime.CaptureToRectArea())
                    {
                        needReturn = !Bv.IsInMainUi(capture) && !Bv.IsInTalkUi(capture);
                    }

                    if (needReturn)
                    {
                        await new ReturnMainUiTask(runtime).Start(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(e, "智能委托：传送失败后关闭大地图异常");
                }
            }
        }
    }

    /// <summary>
    /// 过滤掉秘境与周本类传送点，优先保留大世界传送锚点与七天神像（避免点到未解锁秘境报错）；若全为秘境则兜底原样返回。
    /// </summary>
    public static List<GiTpPosition> FilterOverworldWaypoints(
        IReadOnlyList<GiTpPosition> points,
        int maxCount)
    {
        var preferred = new List<GiTpPosition>(maxCount);
        foreach (var p in points)
        {
            if (IsDomainTeleportType(p.Type))
            {
                continue;
            }

            preferred.Add(p);
            if (preferred.Count >= maxCount)
            {
                return preferred;
            }
        }

        if (preferred.Count > 0)
        {
            return preferred;
        }

        return points.Take(maxCount).ToList();
    }

    private static bool IsDomainTeleportType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return false;
        }

        return type.Contains("Domain", StringComparison.OrdinalIgnoreCase)
               || type.Contains("WeeklyBoss", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 将 BetterGI 传送点对象列表转换为带方位、距离与失败标记的候选摘要列表。
    /// </summary>
    public static List<TeleportCandidateSummary> BuildCandidateSummaries(
        IReadOnlyList<GiTpPosition> points,
        double objectiveX,
        double objectiveY,
        ISet<string>? failedTeleportIds)
    {
        var result = new List<TeleportCandidateSummary>(points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (p.Position is not { Length: >= 3 })
            {
                continue;
            }

            // TpTask.Tp 与 GetNearestNTpPoints 统一使用主坐标 p.X / p.Y（避免部分点位 TranPosition 为空引发空引用）
            var x = p.X;
            var y = p.Y;
            var dist = Math.Round(Math.Sqrt((x - objectiveX) * (x - objectiveX) + (y - objectiveY) * (y - objectiveY)), 1);
            var dir = GameObserver.FormatBearing(objectiveX, objectiveY, x, y);
            var label = string.IsNullOrWhiteSpace(p.Name)
                ? (p.Type == "Goddess" ? "七天神像" : $"传送锚点#{result.Count}")
                : p.Name;
            var failed = failedTeleportIds != null && failedTeleportIds.Contains(p.Id);
            result.Add(new TeleportCandidateSummary(
                result.Count,
                p.Id,
                label,
                p.Country ?? string.Empty,
                Math.Round(x, 1),
                Math.Round(y, 1),
                dist,
                dir,
                failed));
        }

        return result;
    }

    /// <summary>
    /// 从候选传送点中选择执行项：若指定了合法序号则按序号取；否则优先取第一个未标记受阻的传送点，全受阻时回退第 0 个。
    /// </summary>
    public static TeleportCandidateSummary? SelectCandidateTeleport(
        IReadOnlyList<TeleportCandidateSummary> candidates,
        int requestedIndex)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        if (requestedIndex >= 0 && requestedIndex < candidates.Count)
        {
            var requested = candidates[requestedIndex];
            if (!requested.Failed)
            {
                return requested;
            }

            // 请求的候选已受阻：确定性回退到最近未受阻候选，避免重复传送到走不通的点
            return candidates.FirstOrDefault(c => !c.Failed) ?? requested;
        }

        return candidates.FirstOrDefault(c => !c.Failed) ?? candidates[0];
    }

    /// <summary>
    /// 生成供本地委托路径匹配的去重候选标题序列：依次尝试当前活跃标题、知识库反推标题，
    /// 以及活跃标题为空时今日委托列表中的全部候选标题（不直接投入整句追踪文案，配合 250 坐标容差防止误命中）。
    /// </summary>
    internal static IReadOnlyList<string> BuildPathMatchTitles(
        string? activeTitle,
        string? trackerText,
        CommissionList? lastCommissions)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddUnique(string? title)
        {
            var trimmed = title?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }

        AddUnique(activeTitle);
        var knowledge = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, trackerText);
        if (knowledge != null)
        {
            AddUnique(knowledge.Title);
        }

        if (string.IsNullOrWhiteSpace(activeTitle) && lastCommissions?.Entries != null)
        {
            foreach (var entry in lastCommissions.Entries)
            {
                AddUnique(entry.Name);
            }
        }

        return list;
    }

    /// <summary>
    /// 尝试按委托标题与坐标匹配本地路径并交由原生 <see cref="PathExecutor"/> 执行；未命中或未完成返回 null。
    /// </summary>
    private static async Task<SmartToolResult?> TryRunMatchedPathAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        string? initialTrackerText,
        Point2f matchPos,
        CancellationToken ct)
    {
        // 按优先级依次尝试活跃标题、知识库别名反推标题与今日候选委托名；
        // 全为空时保留纯坐标（35 单位容差）精确匹配兜底
        PathingTask? matchedPath = null;
        string? matchedByTitle = null;
        var titles = BuildPathMatchTitles(session.ActiveCommissionTitle, initialTrackerText, session.LastCommissions);
        foreach (var candidateTitle in titles)
        {
            matchedPath = CommissionPathMatcher.FindMatchingTask(
                candidateTitle,
                matchPos,
                nameof(MapTypes.Teyvat),
                excludeFilePaths: session.FailedPathFiles);
            if (matchedPath != null)
            {
                matchedByTitle = candidateTitle;
                break;
            }
        }

        if (matchedPath == null && titles.Count == 0)
        {
            matchedPath = CommissionPathMatcher.FindMatchingTask(
                null,
                matchPos,
                nameof(MapTypes.Teyvat),
                excludeFilePaths: session.FailedPathFiles);
        }

        if (matchedPath == null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
            && !string.IsNullOrWhiteSpace(matchedByTitle)
            && !string.Equals(matchedByTitle, initialTrackerText?.Trim(), StringComparison.Ordinal))
        {
            session.ActiveCommissionTitle = matchedByTitle;
        }

        TaskControl.Logger.LogInformation("智能委托：命中本地委托路径脚本「{Name}」，改由原生 PathExecutor 沿路前往",
            matchedPath.Info?.Name ?? matchedPath.FileName);
        await new ReturnMainUiTask(runtime).Start(ct).ConfigureAwait(false);
        try
        {
            var pathExecutor = new PathExecutor(runtime, config, ct);
            var pathResult = await pathExecutor.Pathing(matchedPath).ConfigureAwait(false);
            if (pathResult.IsSuccess)
            {
                // 路径走完不代表贴近目标（社区路径终点可能偏/目标会移动）：复核追踪距离，
                // 仍远则不报成功，降级候选传送，避免"沿路走到错误地点"浪费几十秒
                await runtime.Delay(400, ct).ConfigureAwait(false);
                var postTracker = ReadPostPathTracker(runtime);
                if (postTracker == null)
                {
                    await runtime.Delay(400, ct).ConfigureAwait(false);
                    postTracker = ReadPostPathTracker(runtime);
                }

                var postDist = postTracker?.DistanceMeters;
                if (postDist == null || postDist <= 150)
                {
                    return new SmartToolResult(true, "ok",
                        $"已命中本地委托路径「{matchedPath.Info?.Name ?? matchedPath.FileName}」并沿路抵达目标点 ({matchPos.X:0.#}, {matchPos.Y:0.#})");
                }

                session.FailedPathFiles.Add(string.IsNullOrWhiteSpace(matchedPath.FullPath) ? matchedPath.FileName : matchedPath.FullPath);
                TaskControl.Logger.LogWarning("智能委托：路径走完但距目标仍 {Dist:0.#}m，降级候选传送", postDist);
            }
            else
            {
                session.FailedPathFiles.Add(string.IsNullOrWhiteSpace(matchedPath.FullPath) ? matchedPath.FileName : matchedPath.FullPath);
                TaskControl.Logger.LogWarning("智能委托：委托路径脚本「{Name}」未完全走完，降级为候选传送点精准传送",
                    matchedPath.Info?.Name ?? matchedPath.FileName);
            }
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            // 路径执行异常不中断任务，降级为候选传送点精准传送
            session.FailedPathFiles.Add(string.IsNullOrWhiteSpace(matchedPath.FullPath) ? matchedPath.FileName : matchedPath.FullPath);
            TaskControl.Logger.LogWarning(e, "智能委托：委托路径脚本执行异常，降级为候选传送点精准传送");
        }

        return null;
    }

    private static TrackerObservation? ReadPostPathTracker(GameRuntime runtime)
    {
        try
        {
            using var ra = runtime.CaptureToRectArea();
            return new TrackerReader().Read(ra);
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogDebug(e, "智能委托：路径结束后读取追踪器失败");
            return null;
        }
    }

    private static async Task TryConfirmTeleportPanelAsync(GameRuntime runtime, CancellationToken ct)
    {
        using (var panelCapture = runtime.CaptureToRectArea())
        {
            if (!Bv.IsInBigMapUi(panelCapture))
            {
                return;
            }

            if (TryClickTeleportButton(panelCapture))
            {
                return;
            }

            var assets = QuickTeleportAssets.Get(panelCapture);
            var roi = assets.MapChooseIconRoi.Intersect(new Rect(0, 0, panelCapture.Width, panelCapture.Height));
            if (roi.Width > 0 && roi.Height > 0)
            {
                using var roiMat = new Mat(panelCapture.CacheGreyMat, roi);
                var options = MatchTemplateHelper.MatchMultiPicForOnePic(roiMat, assets.MapChooseIconGreyMatList, 0.75);
                if (options.Count > 0)
                {
                    var first = options[0];
                    var clickRect = new Rect(roi.X + first.X, roi.Y + first.Y, first.Width, first.Height);
                    using var clickRa = panelCapture.Derive(clickRect);
                    clickRa.Click();
                }
            }
        }

        await runtime.Delay(WaypointPanelDelayMs, ct).ConfigureAwait(false);
        using var confirmCapture = runtime.CaptureToRectArea();
        if (Bv.IsInBigMapUi(confirmCapture))
        {
            TryClickTeleportButton(confirmCapture);
        }
    }

    private static bool TryClickTeleportButton(ImageRegion capture)
    {
        using var btn = capture.Find(RecognitionAssets.Get("QuickTeleport", "TeleportButton", capture));
        if (btn.IsEmpty())
        {
            return false;
        }

        btn.Click();
        return true;
    }

    /// <summary>
    /// 从匹配到的传送点图标中选出中心离画面中心最近的一个（兜底策略）。
    /// </summary>
    public static Rect? SelectNearestIcon(IReadOnlyList<Rect> icons, int frameWidth, int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(icons);
        if (icons.Count == 0)
        {
            return null;
        }

        var centerX = frameWidth / 2.0;
        var centerY = frameHeight / 2.0;
        var minDistanceSquared = double.MaxValue;
        Rect? nearest = null;

        foreach (var icon in icons)
        {
            var dx = icon.X + icon.Width / 2.0 - centerX;
            var dy = icon.Y + icon.Height / 2.0 - centerY;
            var distanceSquared = dx * dx + dy * dy;
            if (distanceSquared < minDistanceSquared)
            {
                minDistanceSquared = distanceSquared;
                nearest = icon;
            }
        }

        return nearest;
    }
}
