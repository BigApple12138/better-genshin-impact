using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Exceptions;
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
    private const int MaxCandidateTeleports = 8;
    private const int MaxUnactivatedFailoverAttempts = 5;
    private const int MaxFailoverTotalSeconds = 90;

    /// <inheritdoc />
    public string Name => "teleport_near_objective";

    /// <inheritdoc />
    public string Description =>
        "读取当前追踪目标的真实提瓦特坐标：若命中本地委托路径脚本则沿路自动跑图；否则列出目标附近最多 8 个候选传送点并精准传送（遇未激活锚点会自动拉黑并顺延尝试下一个候选；可选参数 candidate_index（0~7，默认 -1 自动选择）用于地形受阻时换同侧/高处传送点，use_pathing 默认 true）。结果码：ok / no_objective / teleport_candidates_unactivated / teleport_failed。";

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
        // 仅在已有候选列表且显式序号越界时重置为 -1；候选列表为空时保留显式序号供后续重建候选后使用
        if (candidateIndex >= 0 && session.CandidateTeleports.Count > 0 && candidateIndex >= session.CandidateTeleports.Count)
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

            string? initialTrackerText = null;
            double? initialDistance = null;
            var isSwimming = false;
            var startedInBigMap = false;
            using (var initial = runtime.CaptureToRectArea())
            {
                if (Bv.IsInBigMapUi(initial))
                {
                    startedInBigMap = true;
                    enteredMapOrMenu = true;
                }
                else if (!Bv.IsInMainUi(initial))
                {
                    if (!GameObserver.IsModalConfirmDialog(initial) && Bv.IsInDomain(initial))
                    {
                        return new SmartToolResult(false, "teleport_disabled_in_domain",
                            "当前处于特殊剧情模式或秘境中，无法大地图传送；请直接调用 walk_toward_objective 朝追踪标记步行前往目标，不要按 ESC 或重复尝试传送");
                    }

                    return new SmartToolResult(false, "teleport_failed", "当前不在主界面，无法打开任务菜单");
                }
                else
                {
                    isSwimming = Bv.GetMotionStatus(initial) == MotionStatus.Normal
                                 && LocomotionSafetyGate.IsSurroundedByWater(initial.SrcMat);
                    var initialTracker = tracker.Read(initial, session.MarkerMode);
                    initialTrackerText = initialTracker?.Text;
                    initialDistance = initialTracker?.DistanceMeters;
                    if (initialTrackerText == null)
                    {
                        return new SmartToolResult(false, "no_objective", "当前没有追踪中的委托目标");
                    }
                }
            }

            if (!startedInBigMap && candidateIndex >= 0 && candidateIndex < session.CandidateTeleports.Count)
            {
                var explicitMapName = !string.IsNullOrWhiteSpace(session.ObjectiveWorldPosition?.MapName)
                    ? session.ObjectiveWorldPosition!.MapName
                    : nameof(MapTypes.Teyvat);
                var tpTaskDirect = new TpTask(runtime, config, ct);
                enteredMapOrMenu = true;
                var (succeeded, skippedUnactivated, skippedOther, remaining) = await TryTeleportCandidatesAsync(
                    tpTaskDirect, session, explicitMapName, candidateIndex, ct).ConfigureAwait(false);
                if (succeeded != null)
                {
                    teleported = true;
                    var skipNote = skippedUnactivated + skippedOther > 0
                        ? $"（已自动跳过 {skippedUnactivated} 个未激活、{skippedOther} 个异常锚点）"
                        : string.Empty;
                    return new SmartToolResult(true, "ok",
                        $"已切换到候选传送点 [{succeeded.Index}] {succeeded.Name}（相对目标 {succeeded.DirectionFromObjective}）{skipNote}");
                }

                return new SmartToolResult(false, "teleport_candidates_unactivated",
                    $"本次候选传送均失败（未激活 {skippedUnactivated} 个、异常 {skippedOther} 个、未尝试 {remaining} 个）；请改用 walk_toward_objective 步行前往，或打开大地图手动选择已解锁锚点");
            }

            if (!startedInBigMap)
            {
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
            }

            // 3. 尝试读取大地图中心（即当前追踪目标）的真实坐标：优先提瓦特，若玩家当前处于独立地图则补充尝试该地图
            var tpTask = new TpTask(runtime, config, ct);
            var candidateMaps = new List<string> { nameof(MapTypes.Teyvat) };
            if (!string.IsNullOrWhiteSpace(session.LastPlayerPosition?.MapName)
                && !string.Equals(session.LastPlayerPosition.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
            {
                candidateMaps.Insert(0, session.LastPlayerPosition.MapName);
            }

            var isFogBigMap = false;
            var hasVisibleQuestMarker = false;
            using (var bigMapSnap = runtime.CaptureToRectArea())
            {
                if (Bv.IsInBigMapUi(bigMapSnap))
                {
                    isFogBigMap = IsBigMapMostlyFogOfWar(bigMapSnap.SrcMat);
                    hasVisibleQuestMarker = QuestMarkerDetector.DetectPixelCenter(
                        bigMapSnap.SrcMat,
                        ignoreCharacterBodyMask: true,
                        mode: session.MarkerMode) != null;
                }
            }

            Point2f? objectivePos = null;
            var resolvedMapName = nameof(MapTypes.Teyvat);
            if (isFogBigMap)
            {
                TaskControl.Logger.LogInformation("智能任务：当前大地图为未解锁黑雾区，跳过特征点定位并改用可见已解锁蓝锚点兜底");
            }
            else
            {
                foreach (var mapName in candidateMaps)
                {
                    for (var attempt = 0; attempt < 2 && objectivePos == null; attempt++)
                    {
                        try
                        {
                            var found = tpTask.GetPositionFromBigMapNullable(mapName);
                            if (found is { } fp && (Math.Abs(fp.X) > 0.01f || Math.Abs(fp.Y) > 0.01f))
                            {
                                var shouldValidateDist = session.LastPlayerPosition != null
                                                         && initialDistance is > 250
                                                         && string.Equals(session.LastPlayerPosition.MapName, mapName, StringComparison.OrdinalIgnoreCase);
                                if (!shouldValidateDist || IsMapCenterNearExpectedObjective(session.LastPlayerPosition, new MapCoordinate(fp.X, fp.Y, mapName), initialDistance))
                                {
                                    objectivePos = fp;
                                    resolvedMapName = mapName;
                                }
                                else
                                {
                                    TaskControl.Logger.LogWarning(
                                        "智能任务：大地图识别坐标 ({X:0.#}, {Y:0.#})[{Map}] 与追踪距离 {Dist:0}m 不符，判定为误匹配并放弃采用",
                                        fp.X, fp.Y, mapName, initialDistance);
                                }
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
            }

            if (objectivePos is { } objPos && (Math.Abs(objPos.X) > 0.01f || Math.Abs(objPos.Y) > 0.01f))
            {
                var prevObj = session.ObjectiveWorldPosition;
                var objChangedFar = prevObj == null
                                    || !string.Equals(prevObj.MapName, resolvedMapName, StringComparison.OrdinalIgnoreCase)
                                    || Math.Sqrt((objPos.X - prevObj.X) * (objPos.X - prevObj.X) + (objPos.Y - prevObj.Y) * (objPos.Y - prevObj.Y)) > 80;
                if (objChangedFar)
                {
                    session.CandidateTeleports.Clear();
                }

                session.ObjectiveWorldPosition = new MapCoordinate(
                    Math.Round(objPos.X, 1),
                    Math.Round(objPos.Y, 1),
                    resolvedMapName);
                TaskControl.Logger.LogInformation("智能任务：识别到追踪目标坐标 ({X:0.#}, {Y:0.#})[{Map}]", objPos.X, objPos.Y, resolvedMapName);

                // 3.1 第一层：仅每日委托模式匹配本地 User\AutoPathing 现成委托路径，主线/通用代理跳过以免误套委托路线
                if (usePathing && session.UseCommissionPathMatcher && candidateIndex < 0
                    && string.Equals(resolvedMapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
                {
                    var pathRes = await TryRunMatchedPathAsync(runtime, config, session, initialTrackerText, objPos, ct, initialDistance)
                        .ConfigureAwait(false);
                    if (pathRes != null)
                    {
                        teleported = true;
                        return pathRes;
                    }
                }

                // 3.2 第二层：计算目标附近最多 8 个候选传送点（优先大世界锚点与七天神像，过滤秘境点；遇未激活锚点自动拉黑顺延）
                var rawNearest = tpTask.GetNearestNTpPoints(objPos.X, objPos.Y, resolvedMapName, MaxCandidateTeleports * 3);
                var nearestPoints = FilterOverworldWaypoints(rawNearest, MaxCandidateTeleports);
                if (nearestPoints.Count > 0)
                {
                    var summaries = BuildCandidateSummaries(nearestPoints, objPos.X, objPos.Y, session.FailedTeleportIds);
                    session.CandidateTeleports.Clear();
                    session.CandidateTeleports.AddRange(summaries);

                    var (succeeded, skippedUnactivated, skippedOther, remaining) = await TryTeleportCandidatesAsync(
                        tpTask, session, resolvedMapName, candidateIndex, ct).ConfigureAwait(false);
                    if (succeeded != null)
                    {
                        teleported = true;
                        var skipNote = skippedUnactivated + skippedOther > 0
                            ? $"，已自动跳过 {skippedUnactivated} 个未激活、{skippedOther} 个异常锚点"
                            : string.Empty;
                        return new SmartToolResult(true, "ok",
                            $"已精准传送到 [{succeeded.Index}] {succeeded.Name}（目标坐标 ({objPos.X:0.#},{objPos.Y:0.#})[{resolvedMapName}]，传送点位于目标{succeeded.DirectionFromObjective}，共 {summaries.Count} 个候选点可切换{skipNote}）");
                    }

                    return new SmartToolResult(false, "teleport_candidates_unactivated",
                        $"目标附近候选传送均失败（未激活 {skippedUnactivated} 个、异常 {skippedOther} 个、未尝试 {remaining} 个）；请改用 walk_toward_objective 步行前往，或打开大地图手动选择已解锁锚点");
                }
            }

            // 3.5 J 菜单未能跳入大地图读到目标坐标时，若会话已有目标坐标或玩家就近（≤250m），
            //     先用近似游戏坐标兜底匹配本地委托路径；仍未命中且已知目标坐标或身处附近（≤120m）时直接算最近锚点传送
            //     （过滤异常图像像素值，且不覆盖 ObjectiveWorldPosition）
            MapCoordinate? fallbackCoord = isFogBigMap ? null : session.ObjectiveWorldPosition;
            if (isFogBigMap)
            {
                session.ObjectiveWorldPosition = null;
                session.CandidateTeleports.Clear();
            }
            if (!isFogBigMap && fallbackCoord == null && session.LastPlayerPosition != null && (initialDistance == null || initialDistance <= 250))
            {
                fallbackCoord = session.LastPlayerPosition;
            }
            if (fallbackCoord != null && (Math.Abs(fallbackCoord.X) >= 15000 || Math.Abs(fallbackCoord.Y) >= 15000))
            {
                fallbackCoord = null;
            }

            if (fallbackCoord != null && !IsFallbackCoordinateConsistent(session.LastPlayerPosition, fallbackCoord, initialDistance))
            {
                TaskControl.Logger.LogWarning(
                    "智能任务：旧目标坐标 ({X:0.#}, {Y:0.#}) 与当前追踪距离 {Dist:0}m 严重不符，判定已过期并放弃复用",
                    fallbackCoord.X, fallbackCoord.Y, initialDistance);
                session.ObjectiveWorldPosition = null;
                session.CandidateTeleports.Clear();
                fallbackCoord = null;
                if (initialDistance is > 400 && !hasVisibleQuestMarker)
                {
                    return new SmartToolResult(false, "teleport_failed",
                        $"目标位于较远或未解锁黑雾区（距离约 {initialDistance:0}m），大地图特征点暂无法定位；请按 M 打开大地图缩小视野，手动点击目标附近最近的已解锁蓝色锚点传送。");
                }
            }

            if (fallbackCoord != null)
            {
                var fallbackPos = new Point2f((float)fallbackCoord.X, (float)fallbackCoord.Y);
                if (usePathing && session.UseCommissionPathMatcher && candidateIndex < 0)
                {
                    TaskControl.Logger.LogInformation("智能委托：未从大地图读到目标坐标，改用近似坐标 ({X:0.#}, {Y:0.#}) 兜底匹配本地路径",
                        fallbackPos.X, fallbackPos.Y);
                    var fallbackPathRes = await TryRunMatchedPathAsync(runtime, config, session, initialTrackerText, fallbackPos, ct, initialDistance)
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
                        if (ShouldRejectFarFallbackTeleport(candidateIndex, initialDistance, summaries[0].Distance, isSwimming))
                        {
                            return new SmartToolResult(false, "teleport_failed",
                                $"当前距目标仅 {initialDistance:0}m，附近最近锚点反而在 {summaries[0].Distance:0}m 外且无可用续段路径，请直接步行/绕路靠近（如需换其他高台锚点请显式传 candidate_index）");
                        }

                        session.CandidateTeleports.Clear();
                        session.CandidateTeleports.AddRange(summaries);

                        if (BuildCandidateAttemptOrder(summaries, candidateIndex).Count == 0)
                        {
                            return new SmartToolResult(false, "teleport_candidates_unactivated",
                                "近似目标坐标附近的候选传送点均已标记不可用或未激活；请改用 walk_toward_objective 步行前往，或打开大地图手动选择已解锁锚点");
                        }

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
                        var (succeeded, skippedUnactivated, skippedOther, remaining) = await TryTeleportCandidatesAsync(
                            tpTask, session, nameof(MapTypes.Teyvat), candidateIndex, ct).ConfigureAwait(false);
                        if (succeeded != null)
                        {
                            teleported = true;
                            var skipNote = skippedUnactivated + skippedOther > 0
                                ? $"，已自动跳过 {skippedUnactivated} 个未激活、{skippedOther} 个异常锚点"
                                : string.Empty;
                            return new SmartToolResult(true, "ok",
                                $"已兜底传送到 [{succeeded.Index}] {succeeded.Name}（近似坐标 ({fallbackPos.X:0.#},{fallbackPos.Y:0.#})，传送点位于目标{succeeded.DirectionFromObjective}，共 {summaries.Count} 个候选点可切换{skipNote}）");
                        }

                        return new SmartToolResult(false, "teleport_candidates_unactivated",
                            $"兜底候选传送均失败（未激活 {skippedUnactivated} 个、异常 {skippedOther} 个、未尝试 {remaining} 个）；请改用 walk_toward_objective 步行前往，或打开大地图手动选择已解锁锚点");
                    }
                }
            }

            if (session.ObjectiveWorldPosition == null && initialDistance is > 250 && !isFogBigMap && !hasVisibleQuestMarker)
            {
                return new SmartToolResult(false, "teleport_failed",
                    $"未能从大地图读取追踪目标坐标且当前目标在 {initialDistance:0}m 外，放弃盲选屏幕蓝锚点以免误传无关锚点；请重试 teleport_near_objective 或先朝追踪方向 walk_toward_objective 缩短距离");
            }

            var clickedBlueOrFallback = await TryClickVisibleBlueOrFallbackWaypointAsync(
                runtime, session.MarkerMode, allowNonBlueFallback: !isFogBigMap, ct, preferredAnchor: null).ConfigureAwait(false);
            if (!clickedBlueOrFallback.Clicked)
            {
                return new SmartToolResult(false, "teleport_failed", clickedBlueOrFallback.FailReason ?? "地图上未找到可用的传送点图标");
            }

            return await ConfirmAndWaitMainUiAfterMapClickAsync(runtime, ct,
                onConfirmed: () =>
                {
                    teleported = true;
                    TaskControl.Logger.LogInformation("智能委托：已通过屏幕兜底传送到追踪目标附近");
                }).ConfigureAwait(false);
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
                    var needReturn = false;
                    var isDomainModal = false;
                    using (var capture = runtime.CaptureToRectArea())
                    {
                        var isModal = GameObserver.IsModalConfirmDialog(capture);
                        var isDomain = Bv.IsInDomain(capture);
                        if (isModal && isDomain)
                        {
                            // 特殊剧情/秘境中残留确认弹窗时仅安全点取消，避免调用会点退本门的 ReturnMainUiTask
                            isDomainModal = true;
                        }
                        else
                        {
                            needReturn = !GameObserver.IsPlayableMainUi(capture, isModal)
                                         && !Bv.IsInTalkUi(capture)
                                         && !isDomain;
                        }
                    }

                    if (isDomainModal)
                    {
                        using var modalRa = runtime.CaptureToRectArea();
                        await ReturnMainUiSkill.TryCancelConfirmDialogAsync(runtime, modalRa, ct).ConfigureAwait(false);
                    }
                    else if (needReturn)
                    {
                        await new ReturnMainUiTask(runtime).Start(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception e)
                {
                    // finally 内吞掉全部异常（含取消），防止覆盖 try 中已确定的返回值或原始异常
                    TaskControl.Logger.LogWarning(e, "智能委托：传送失败后清理界面异常");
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

    internal static bool IsMapCenterNearExpectedObjective(
        MapCoordinate? playerPos,
        MapCoordinate? centerPos,
        double? trackerDistanceMeters)
    {
        if (playerPos == null || centerPos == null || trackerDistanceMeters is not > 30)
        {
            return false;
        }

        if (!string.Equals(playerPos.MapName, centerPos.MapName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dx = centerPos.X - playerPos.X;
        var dy = centerPos.Y - playerPos.Y;
        var coordDist = Math.Sqrt(dx * dx + dy * dy);
        if (coordDist < 30)
        {
            return false;
        }

        var tolerance = Math.Max(150.0, trackerDistanceMeters.Value * 0.35);
        return Math.Abs(coordDist - trackerDistanceMeters.Value) <= tolerance;
    }

    /// <summary>
    /// 校验兜底复用的旧目标坐标是否与当前追踪距离一致，防止跨章节/跨国后仍把玩家传回上一章的旧锚点。
    /// </summary>
    internal static bool IsFallbackCoordinateConsistent(
        MapCoordinate? playerPos,
        MapCoordinate? fallbackObjective,
        double? trackerDistanceMeters)
    {
        if (playerPos == null || fallbackObjective == null || trackerDistanceMeters is not >= 250)
        {
            return true;
        }

        if (!string.Equals(playerPos.MapName, fallbackObjective.MapName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var dx = fallbackObjective.X - playerPos.X;
        var dy = fallbackObjective.Y - playerPos.Y;
        var coordDist = Math.Sqrt(dx * dx + dy * dy);
        // 避免使用玩家自身坐标做兜底时误判过期
        if (coordDist < 1.0)
        {
            return true;
        }

        var tolerance = Math.Max(150.0, trackerDistanceMeters.Value * 0.35);
        return Math.Abs(coordDist - trackerDistanceMeters.Value) <= tolerance;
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
    /// 构建单次传送的去重顺延候选顺序：优先选择请求项（若未失败），其余未失败候选按原距离顺序顺延，
    /// 全部已标记失败时返回空列表以避免死磕未激活或不可达锚点。
    /// </summary>
    internal static List<TeleportCandidateSummary> BuildCandidateAttemptOrder(
        IReadOnlyList<TeleportCandidateSummary> candidates,
        int requestedIndex,
        int maxAttempts = MaxUnactivatedFailoverAttempts,
        string? excludeId = null)
    {
        var order = new List<TeleportCandidateSummary>();
        if (candidates.Count == 0 || maxAttempts <= 0)
        {
            return order;
        }

        var startPos = requestedIndex >= 0 && requestedIndex < candidates.Count
            ? requestedIndex
            : Math.Max(0, candidates.ToList().FindIndex(c => !c.Failed));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = startPos; i < candidates.Count && order.Count < maxAttempts; i++)
        {
            var candidate = candidates[i];
            if (candidate.Failed || !seen.Add(candidate.Id))
            {
                continue;
            }

            if (excludeId != null && string.Equals(candidate.Id, excludeId, StringComparison.Ordinal))
            {
                continue;
            }

            order.Add(candidate);
        }

        return order;
    }

    /// <summary>
    /// 批量将同一未解锁/切换失败大区的所有候选传送点标记为不可用，避免连续撞击同大区其余锚点浪费数十秒。
    /// </summary>
    internal static int MarkCountryCandidatesFailed(
        IList<TeleportCandidateSummary> candidates,
        string failedCountry,
        ISet<string> failedTeleportIds)
    {
        var marked = 0;
        if (string.IsNullOrWhiteSpace(failedCountry))
        {
            return 0;
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            if (!string.Equals(candidates[i].Country, failedCountry, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!candidates[i].Failed)
            {
                candidates[i] = candidates[i] with { Failed = true };
                marked++;
            }

            failedTeleportIds.Add(candidates[i].Id);
        }

        return marked;
    }

    /// <summary>
    /// 按候选顺序执行传送；遇未激活锚点（<see cref="TpPointNotActivate"/>）立即拉黑并顺延下一候选，
    /// 遇其它非取消异常（如 <see cref="TpTask"/> 重试退化出的 <see cref="InvalidOperationException"/> 或超时）仅本次跳过并顺延，
    /// 同时受总时间预算约束防止单步长时间阻塞。
    /// </summary>
    private static async Task<(TeleportCandidateSummary? Succeeded, int UnactivatedCount, int OtherErrorCount, int RemainingUntried)> TryTeleportCandidatesAsync(
        TpTask tpTask,
        SmartSkillSession session,
        string mapName,
        int requestedIndex,
        CancellationToken ct)
    {
        var attemptOrder = BuildCandidateAttemptOrder(session.CandidateTeleports, requestedIndex,
            excludeId: requestedIndex >= 0 ? session.LastTeleportId : null);
        var totalAvailable = session.CandidateTeleports.Count(c => !c.Failed);
        var unactivatedCount = 0;
        var otherErrorCount = 0;
        var triedCount = 0;
        var budgetSw = Stopwatch.StartNew();

        foreach (var candidate in attemptOrder)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(candidate.Country)
                && session.UnavailableTeleportCountries.Contains(candidate.Country))
            {
                otherErrorCount++;
                TaskControl.Logger.LogInformation(
                    "智能任务：大区「{Country}」本轮已确认不可切换，0ms 跳过候选 [{Index}]「{Name}」",
                    candidate.Country, candidate.Index, candidate.Name);
                continue;
            }

            if (triedCount > 0 && budgetSw.Elapsed.TotalSeconds >= MaxFailoverTotalSeconds)
            {
                TaskControl.Logger.LogWarning("智能任务：传送顺延已达 {Seconds}s 总时限，停止继续尝试剩余候选", MaxFailoverTotalSeconds);
                break;
            }

            triedCount++;
            try
            {
                TaskControl.Logger.LogInformation("智能任务：尝试传送至候选 [{Index}]「{Name}」({X:0.#}, {Y:0.#})[{Map}]",
                    candidate.Index, candidate.Name, candidate.X, candidate.Y, mapName);
                await tpTask.Tp(candidate.X, candidate.Y, mapName).ConfigureAwait(false);
                session.LastTeleportId = candidate.Id;
                session.MarkTeleportSucceeded(DateTimeOffset.UtcNow);
                return (candidate, unactivatedCount, otherErrorCount, Math.Max(0, totalAvailable - triedCount));
            }
            catch (TpPointNotActivate ex)
            {
                unactivatedCount++;
                session.FailedTeleportIds.Add(candidate.Id);
                for (var i = 0; i < session.CandidateTeleports.Count; i++)
                {
                    if (string.Equals(session.CandidateTeleports[i].Id, candidate.Id, StringComparison.Ordinal))
                    {
                        session.CandidateTeleports[i] = session.CandidateTeleports[i] with { Failed = true };
                    }
                }

                TaskControl.Logger.LogWarning(
                    "智能任务：候选传送点 [{Index}]「{Name}」未激活（{Reason}），已拉黑并自动顺延下一候选",
                    candidate.Index, candidate.Name, ex.Message);
            }
            catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
            {
                otherErrorCount++;
                var failedRegion = CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion(ex.Message, ex);
                if (!string.IsNullOrWhiteSpace(failedRegion))
                {
                    session.UnavailableTeleportCountries.Add(failedRegion);
                    var blockedCount = MarkCountryCandidatesFailed(session.CandidateTeleports, failedRegion, session.FailedTeleportIds);
                    TaskControl.Logger.LogWarning(
                        "智能任务：大区「{Country}」切换失败，已整区拉黑（{Blocked} 个候选）以免连续空撞",
                        failedRegion, blockedCount);
                    continue;
                }

                TaskControl.Logger.LogWarning(
                    "智能任务：候选传送点 [{Index}]「{Name}」传送异常（{Reason}），本次跳过并自动顺延下一候选",
                    candidate.Index, candidate.Name, ex.Message);
            }
        }

        return (null, unactivatedCount, otherErrorCount, Math.Max(0, totalAvailable - triedCount));
    }

    /// <summary>
    /// 生成供本地委托路径匹配的去重候选标题序列：依次尝试当前活跃标题、知识库反推标题，
    /// 仅在两者均为空时才回退今日委托列表中的未完成候选标题（避免 250m 容差内串台命中其他委托路径）。
    /// </summary>
    internal static IReadOnlyList<string> BuildPathMatchTitles(
        string? activeTitle,
        string? trackerText,
        CommissionList? lastCommissions,
        ISet<string>? untrackableNames = null)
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

        if (list.Count == 0 && lastCommissions?.Entries != null)
        {
            foreach (var entry in lastCommissions.Entries)
            {
                if (untrackableNames is { Count: > 0 })
                {
                    var normEntry = SmartSkillSession.NormalizeCommissionName(entry.Name);
                    if (!string.IsNullOrEmpty(normEntry) && untrackableNames.Contains(normEntry))
                    {
                        continue;
                    }
                }

                AddUnique(entry.Name);
            }
        }

        return list;
    }

    /// <summary>
    /// 尝试按委托标题与坐标匹配本地路径并交由原生 <see cref="PathExecutor"/> 执行；未命中或未完成返回 null。
    /// </summary>
    /// <summary>
    /// 判断自动兜底传送是否会把已靠近目标的玩家反而传回远处锚点。
    /// 仅在 <paramref name="candidateIndex"/> 为自动选择（&lt; 0）且不在水中时拦截；游泳溺水或显式指定候选索引仍放行。
    /// </summary>
    internal static bool ShouldRejectFarFallbackTeleport(
        int candidateIndex,
        double? initialDistance,
        double bestAnchorDistanceMeters,
        bool isSwimming = false)
    {
        if (isSwimming)
        {
            return false;
        }

        return candidateIndex < 0
               && initialDistance is > 0 and <= 80
               && bestAnchorDistanceMeters > initialDistance.Value + 80;
    }

    /// <summary>
    /// 判断命中的本地委托路径是否缺少起点传送点且距玩家当前位置过远。
    /// 若首点非 <c>teleport</c> 且玩家位于同图 120 米之外（例如 <c>餐品订单-4.json</c> 差 580m），应跳过路径直接走候选锚点传送。
    /// </summary>
    /// <param name="path">匹配到的本地路径任务。</param>
    /// <param name="playerPos">玩家当前已知坐标。</param>
    /// <param name="maxWalkStartMeters">允许直接从当前位置步行至首点的最大距离（米）。</param>
    /// <returns>应跳过该路径并降级传送返回 true。</returns>
    internal static bool ShouldSkipMatchedPathWithoutTeleport(
        PathingTask path,
        MapCoordinate? playerPos,
        double maxWalkStartMeters = 120)
    {
        if (path?.Positions is not { Count: > 0 } || playerPos == null)
        {
            return false;
        }

        if (!string.Equals(playerPos.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var first = path.Positions[0];
        if (string.Equals(first.Type, "teleport", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dx = first.X - playerPos.X;
        var dy = first.Y - playerPos.Y;
        return Math.Sqrt(dx * dx + dy * dy) > maxWalkStartMeters;
    }

    /// <summary>
    /// 判断路径走完后的追踪距离是否说明该路径带偏或指向了错误阶段
    /// （仍 &gt;150m，或出发时已 ≤150m 却越走越远且仍 &gt;35m）。
    /// </summary>
    internal static bool IsPathResultDetourOrWrongTarget(double? initialDistance, double? postDistance)
    {
        if (postDistance is not { } post)
        {
            return false;
        }

        if (post > 150.0)
        {
            return true;
        }

        return initialDistance is > 0 and <= 150.0
               && post > 35.0
               && post > initialDistance.Value + 8.0;
    }

    private static async Task<SmartToolResult?> TryRunMatchedPathAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        string? initialTrackerText,
        Point2f matchPos,
        CancellationToken ct,
        double? initialDistance = null)
    {
        // 按优先级依次尝试活跃标题、知识库别名反推标题与今日候选委托名；
        // 全为空时保留纯坐标（35 单位容差）精确匹配兜底
        var excludedPaths = new HashSet<string>(session.FailedPathFiles, StringComparer.OrdinalIgnoreCase);
        excludedPaths.UnionWith(session.CompletedPathFiles);
        var playerPos = session.LastPlayerPosition
                        ?? (session.PerceptionBus?.Latest.IsPlayerPositionFresh(TimeSpan.FromSeconds(3)) == true
                            ? session.PerceptionBus.Latest.PlayerPosition
                            : null);

        PathingTask? matchedPath = null;
        string? matchedByTitle = null;
        var titles = BuildPathMatchTitles(session.ActiveCommissionTitle, initialTrackerText, session.LastCommissions, session.UntrackableCommissionNames);
        foreach (var candidateTitle in titles)
        {
            var titleExcluded = new HashSet<string>(excludedPaths, StringComparer.OrdinalIgnoreCase);
            titleExcluded.UnionWith(SmartAgentMemoryStore.GetBadPathsForStage(candidateTitle, initialTrackerText));
            matchedPath = CommissionPathMatcher.FindMatchingTask(
                candidateTitle,
                matchPos,
                nameof(MapTypes.Teyvat),
                excludeFilePaths: titleExcluded,
                playerX: playerPos?.X,
                playerY: playerPos?.Y);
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
                excludeFilePaths: excludedPaths,
                playerX: playerPos?.X,
                playerY: playerPos?.Y);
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

        if (ShouldSkipMatchedPathWithoutTeleport(matchedPath, session.LastPlayerPosition))
        {
            var first = matchedPath.Positions[0];
            session.FailedPathFiles.Add(string.IsNullOrWhiteSpace(matchedPath.FullPath) ? matchedPath.FileName : matchedPath.FullPath);
            TaskControl.Logger.LogWarning(
                "智能委托：本地委托路径「{Name}」首点非 teleport 且距当前位置过远（首点 ({Fx:0.#}, {Fy:0.#})，玩家 ({Px:0.#}, {Py:0.#})），跳过路径直接降级候选传送",
                matchedPath.Info?.Name ?? matchedPath.FileName,
                first.X,
                first.Y,
                session.LastPlayerPosition!.X,
                session.LastPlayerPosition.Y);
            return null;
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
                var pathKey = string.IsNullOrWhiteSpace(matchedPath.FullPath) ? matchedPath.FileName : matchedPath.FullPath;
                var pathDisplayName = matchedPath.Info?.Name ?? matchedPath.FileName;
                var memoryTitle = !string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
                    ? session.ActiveCommissionTitle
                    : matchedByTitle;
                var isTimedChallenge = CommissionIntentClassifier.Classify(initialTrackerText) == CommissionIntent.TimedChallenge
                                       || session.ActiveCommissionKnowledge?.Category == CommissionCategory.TimedChallenge;
                var isCombatOrTimed = isTimedChallenge
                                      || CommissionIntentClassifier.Classify(initialTrackerText) == CommissionIntent.Combat
                                      || session.ActiveCommissionKnowledge?.Category is CommissionCategory.Combat or CommissionCategory.TimedChallenge;
                // 限时跑酷踩盘成功开启倒计时后，距离可能从起点 92m 切到下一波怪 110m，绝不能误判为走偏拉黑
                var challengeActivated = isTimedChallenge && CommissionIntentClassifier.IsActiveTimedChallenge(postTracker?.Text);
                if (challengeActivated || !IsPathResultDetourOrWrongTarget(initialDistance, postDist))
                {
                    // 限时挑战失败重开仍需复用起点路径，不锁入已完成集合以免纯坐标兜底串台跑错委托
                    if (!isTimedChallenge)
                    {
                        session.CompletedPathFiles.Add(pathKey);
                    }
                    session.MarkTeleportSucceeded(DateTimeOffset.UtcNow);
                    SmartAgentMemoryStore.RecordEffectivePath(memoryTitle, initialTrackerText, pathKey, session.LlmAssessedTaskType);
                    if (session.ObjectiveWorldPosition == null)
                    {
                        var endWp = matchedPath.Positions.LastOrDefault(p =>
                                        !string.Equals(p.Type, "teleport", StringComparison.OrdinalIgnoreCase))
                                    ?? matchedPath.Positions[^1];
                        session.ObjectiveWorldPosition = new MapCoordinate(
                            Math.Round(endWp.X, 1),
                            Math.Round(endWp.Y, 1),
                            nameof(MapTypes.Teyvat));
                    }

                    // 自动发现并串联同点位后续全部多段路径（兼容 4 大家族；编号续段仅对战斗/限时类启用避免误串对话任务）
                    var followUpStages = CommissionPathMatcher.DiscoverSequentialStages(
                        matchedPath.FullPath, includeNumberedCombatStages: isCombatOrTimed);
                    if (followUpStages.Count > 0)
                    {
                        var postText = postTracker?.Text ?? string.Empty;
                        var needFollowUp = isTimedChallenge
                            ? challengeActivated
                            : !postText.Contains("任务完成", StringComparison.Ordinal);
                        if (needFollowUp)
                        {
                            var (stagesCompleted, earlyStopResult, stopReason) = await RunSequentialCombatStagesAsync(
                                runtime, config, session, pathExecutor, followUpStages, isTimedChallenge, isCombatOrTimed, ct)
                                .ConfigureAwait(false);
                            if (earlyStopResult != null)
                            {
                                return earlyStopResult;
                            }

                            var suffixNote = stopReason switch
                            {
                                "completed" => $"，串联第 {stagesCompleted} 段后已检测到任务完成",
                                "challenge_ended" => $"，串联执行 {stagesCompleted}/{followUpStages.Count} 段后挑战已结束/重置",
                                "stage_path_failed" => $"，串联完成 {stagesCompleted}/{followUpStages.Count} 段后某段寻路未走完已中止（交回状态机接管）",
                                "load_failed" => $"，串联完成 {stagesCompleted}/{followUpStages.Count} 段后加载续段失败已中止",
                                _ => $"并自动串联完成 {stagesCompleted}/{followUpStages.Count} 个后续战斗寻路段"
                            };
                            return new SmartToolResult(true, "ok",
                                $"已命中本地委托路径「{pathDisplayName}」{suffixNote}");
                        }
                    }

                    return new SmartToolResult(true, "ok",
                        $"已命中本地委托路径「{pathDisplayName}」并沿路抵达目标点 ({matchPos.X:0.#}, {matchPos.Y:0.#})");
                }

                session.FailedPathFiles.Add(pathKey);
                var pitfallTip = initialDistance.HasValue && postDist.HasValue
                    ? $"路径「{pathDisplayName}」走完后距离由 {initialDistance:0}m 变为 {postDist:0}m，疑似指向其他阶段"
                    : $"路径「{pathDisplayName}」走完后距目标仍 {postDist:0}m";
                SmartAgentMemoryStore.RecordBadPath(memoryTitle, initialTrackerText, pathKey, pitfallTip);
                TaskControl.Logger.LogWarning("智能委托：{Tip}，已拉入本阶段避坑记忆并降级候选传送（不覆盖目标坐标）", pitfallTip);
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

    /// <summary>
    /// 按顺序串联执行同点位后续战斗寻路段（清当前波次怪 → 执行下一段寻路）。
    /// 限时模式下自动缩短单段战斗时间并由 AutoFightSkill 禁用战后拾取，遇阵亡神像复活立刻透传中止。
    /// </summary>
    private static async Task<(int CompletedStages, SmartToolResult? EarlyStopResult, string? StopReason)>
        RunSequentialCombatStagesAsync(
            GameRuntime runtime,
            AllConfig config,
            SmartSkillSession session,
            PathExecutor pathExecutor,
            IReadOnlyList<CommissionPathMatcher.SequentialStage> stages,
            bool isTimedChallenge,
            bool isCombatOrTimed,
            CancellationToken ct)
    {
        var completed = 0;
        var total = stages.Count;
        var fightSkill = new AutoFightSkill();

        for (var i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            var stageNo = i + 2;
            var stage = stages[i];
            var stageFile = stage.FilePath;

            var preTracker = ReadPostPathTracker(runtime);
            if (preTracker?.Text?.Contains("任务完成", StringComparison.Ordinal) == true)
            {
                return (completed, null, "completed");
            }
            if (isTimedChallenge
                && !CommissionIntentClassifier.IsActiveTimedChallenge(preTracker?.Text)
                && preTracker?.DistanceMeters is > 60)
            {
                return (completed, null, "challenge_ended");
            }

            if (stage.Kind == CommissionPathMatcher.SequentialStageKind.CombatThenMove)
            {
                TaskControl.Logger.LogInformation("智能委托：第 {StageNo} 段前速清当前波次敌人（限时={IsTimed}）",
                    stageNo, isTimedChallenge);
                var fightArgs = new JObject
                {
                    ["seconds"] = isTimedChallenge ? 18 : 25,
                    ["skip_distance_gate"] = true
                };
                var fightResult = await fightSkill.ExecuteAsync(runtime, config, session, fightArgs, ct).ConfigureAwait(false);
                if (fightResult.Code == "recovered_at_statue")
                {
                    return (completed, fightResult, "recovered_at_statue");
                }

                var midTracker = ReadPostPathTracker(runtime);
                if (midTracker?.Text?.Contains("任务完成", StringComparison.Ordinal) == true)
                {
                    return (completed, null, "completed");
                }
                if (isTimedChallenge
                    && !CommissionIntentClassifier.IsActiveTimedChallenge(midTracker?.Text)
                    && midTracker?.DistanceMeters is > 60)
                {
                    return (completed, null, "challenge_ended");
                }
            }

            PathingTask? stageTask;
            try
            {
                stageTask = PathingTask.BuildFromFilePath(stageFile);
            }
            catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogWarning(ex, "智能委托：加载第 {StageNo} 段路径失败，中止后续串联：{File}", stageNo, stageFile);
                return (completed, null, "load_failed");
            }

            if (stageTask?.Positions is not { Count: > 0 })
            {
                continue;
            }

            var stageName = !string.IsNullOrWhiteSpace(stageTask.Info?.Name)
                ? stageTask.Info.Name
                : Path.GetFileNameWithoutExtension(stageFile);
            TaskControl.Logger.LogInformation("智能委托：自动串联执行第 {StageNo}/{Total} 段路径「{Name}」",
                stageNo, total + 1, stageName);
            var stageResult = await pathExecutor.Pathing(stageTask).ConfigureAwait(false);
            if (!stageResult.IsSuccess)
            {
                TaskControl.Logger.LogWarning("智能委托：第 {StageNo} 段路径「{Name}」未完全走完，中止后续串联", stageNo, stageName);
                return (completed, null, "stage_path_failed");
            }

            if (!isTimedChallenge)
            {
                session.CompletedPathFiles.Add(stageFile);
            }

            completed++;
            await runtime.Delay(350, ct).ConfigureAwait(false);
        }

        // 纯战斗多波次委托（非限时终点光圈）到达最后一段目标点后若尚未显示任务完成，顺手清尾
        if (!isTimedChallenge && isCombatOrTimed)
        {
            var finalTracker = ReadPostPathTracker(runtime);
            if (finalTracker?.Text?.Contains("任务完成", StringComparison.Ordinal) != true)
            {
                TaskControl.Logger.LogInformation("智能委托：末段路径已抵达，执行收尾清怪");
                var tailFightArgs = new JObject { ["seconds"] = 25, ["skip_distance_gate"] = true };
                var tailFight = await fightSkill.ExecuteAsync(runtime, config, session, tailFightArgs, ct).ConfigureAwait(false);
                if (tailFight.Code == "recovered_at_statue")
                {
                    return (completed, tailFight, "recovered_at_statue");
                }
            }
        }

        return (completed, null, null);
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

    internal static async Task TryConfirmTeleportPanelAsync(GameRuntime runtime, CancellationToken ct, bool allowCandidateFallback = true)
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

            if (allowCandidateFallback)
            {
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
        }

        await runtime.Delay(WaypointPanelDelayMs, ct).ConfigureAwait(false);
        using (var confirmCapture = runtime.CaptureToRectArea())
        {
            if (!Bv.IsInBigMapUi(confirmCapture) || TryClickTeleportButton(confirmCapture))
            {
                return;
            }
        }

        // 面板滑入动画偶尔略慢，再等 250ms 补查一次「传送」按钮
        await runtime.Delay(250, ct).ConfigureAwait(false);
        using var retryCapture = runtime.CaptureToRectArea();
        if (Bv.IsInBigMapUi(retryCapture))
        {
            TryClickTeleportButton(retryCapture);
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
    /// <summary>
    /// 在大地图界面下直接查找并点击可见的已解锁蓝色锚点完成传送（供黑雾区自动开图与兜底传送复用）。
    /// </summary>
    internal static async Task<bool> TryTeleportViaVisibleBlueWaypointAsync(
        GameRuntime runtime,
        QuestMarkerMode markerMode,
        CancellationToken ct,
        Point? preferredAnchor = null,
        int blueWaypointRankIndex = 0)
    {
        var clickRes = await TryClickVisibleBlueOrFallbackWaypointAsync(
            runtime, markerMode, allowNonBlueFallback: false, ct, preferredAnchor, blueWaypointRankIndex)
            .ConfigureAwait(false);
        if (!clickRes.Clicked)
        {
            return false;
        }

        var confirmRes = await ConfirmAndWaitMainUiAfterMapClickAsync(runtime, ct, onConfirmed: null)
            .ConfigureAwait(false);
        return confirmRes.Success;
    }

    internal static async Task<(bool Teleported, string Reason, double? AnchorX, double? AnchorY)> TryTeleportNearestBlueToWorldTargetAsync(
        GameRuntime runtime,
        double targetX,
        double targetY,
        string mapName,
        TpConfig tpConfig,
        int pickIndex,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            LandmarkGrid? grid = null;
            double? lastZoom = null;
            var candidates = new List<(double Px, double Py, double Wx, double Wy, double Dist)>();
            var mapW = 1920;
            var mapH = 1080;
            using (var mapCapture = runtime.CaptureToRectArea())
            {
                if (!Bv.IsInBigMapUi(mapCapture))
                {
                    return (false, "not_on_big_map", null, null);
                }

                mapW = mapCapture.Width;
                mapH = mapCapture.Height;
                var positioning = new BigMapPositioning(tpConfig, TaskControl.Logger);
                if (positioning.CheckMap(mapCapture, out var zoom) && zoom is double z)
                {
                    lastZoom = z;
                    grid = positioning.GetGrid(mapCapture.CacheGreyMat, mapName, z);
                }

                if (grid != null)
                {
                    var sx = mapW / 1920.0;
                    var sy = mapH / 1080.0;
                    foreach (var p in MapLandmarkDetector.Detect(mapCapture.CacheGreyMat))
                    {
                        if (p.Kind != LandmarkKind.Waypoint)
                        {
                            continue;
                        }

                        var iconRect = new Rect((int)(p.X - 11 * sx), (int)(p.Y - 11 * sy), (int)(22 * sx), (int)(22 * sy));
                        if (IsInBigMapHudArea(iconRect, mapW, mapH) || !IsUnlockedBlueWaypointIcon(mapCapture.SrcMat, iconRect))
                        {
                            continue;
                        }

                        if (p.X < 100 * sx || p.X > mapW - 220 * sx || p.Y < 180 * sy || p.Y > mapH - 200 * sy)
                        {
                            continue;
                        }

                        var wx = (grid.OffsetX - p.X) / grid.PixelsPerUnit;
                        var wy = (grid.OffsetY - p.Y) / grid.PixelsPerUnit;
                        var dist = Math.Sqrt((wx - targetX) * (wx - targetX) + (wy - targetY) * (wy - targetY));
                        candidates.Add((p.X, p.Y, wx, wy, dist));
                    }
                }
            }

            if (candidates.Count > 0 && grid != null)
            {
                var ordered = candidates.OrderBy(c => c.Dist).ToList();
                var startIdx = ((pickIndex % ordered.Count) + ordered.Count) % ordered.Count;
                var tryCount = Math.Min(ordered.Count, 3);
                string lastReason = "unknown";
                for (var k = 0; k < tryCount; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    var chosen = ordered[(startIdx + k) % ordered.Count];
                    using (var mapCapture = runtime.CaptureToRectArea())
                    {
                        if (!Bv.IsInBigMapUi(mapCapture))
                        {
                            return (false, "map_closed_before_click", null, null);
                        }

                        var clickX = chosen.Px;
                        var clickY = chosen.Py;
                        if (k > 0)
                        {
                            var freshPos = new BigMapPositioning(tpConfig, TaskControl.Logger);
                            if (!freshPos.CheckMap(mapCapture, out var fz) || fz is not double fzz
                                || freshPos.GetGrid(mapCapture.CacheGreyMat, mapName, fzz) is not { } freshGrid)
                            {
                                lastReason = "fresh_grid_unavailable";
                                TaskControl.Logger.LogDebug("轮换候选前重算网格失败，跳过该旧像素点击");
                                continue;
                            }

                            clickX = freshGrid.OffsetX - freshGrid.PixelsPerUnit * chosen.Wx;
                            clickY = freshGrid.OffsetY - freshGrid.PixelsPerUnit * chosen.Wy;
                            if (IsInBigMapHudArea(new Rect((int)clickX - 12, (int)clickY - 12, 24, 24), mapCapture.Width, mapCapture.Height)
                                || clickX < 100 || clickX > mapCapture.Width - 260
                                || clickY < 180 || clickY > mapCapture.Height - 150)
                            {
                                lastReason = "projected_click_obscured";
                                TaskControl.Logger.LogDebug("轮换候选重投影落点超出安全区，跳过点击 ({Px:0},{Py:0})", clickX, clickY);
                                continue;
                            }
                        }

                        TaskControl.Logger.LogInformation(
                            "黑雾网络定位选点：地标 {Count} 个（网格RMS {Rms:0.00}px），蓝芯已解锁蓝锚点 {BlueCount} 个，尝试第 {Idx} 近候选（距目标约 {Dist:0}m）",
                            grid.LandmarkCount, grid.ErrorPx, ordered.Count, k + 1, chosen.Dist);

                        var clickHalf = Math.Max(6, (int)Math.Round(10 * (mapCapture.Height / 1080.0)));
                        var clickRect = new Rect((int)clickX - clickHalf, (int)clickY - clickHalf, clickHalf * 2, clickHalf * 2)
                            .Intersect(new Rect(0, 0, mapCapture.Width, mapCapture.Height));
                        using var iconRa = mapCapture.Derive(clickRect);
                        iconRa.Click();
                    }

                    var confirmRes = await ConfirmAndWaitMainUiAfterMapClickAsync(
                        runtime, ct, onConfirmed: null, allowCandidateFallback: false).ConfigureAwait(false);
                    if (confirmRes.Success)
                    {
                        return (true, "ok", chosen.Wx, chosen.Wy);
                    }

                    lastReason = confirmRes.Message;
                    TaskControl.Logger.LogDebug("黑雾网络定位选点候选传送未确认成功，轮换下一候选：{Reason}", lastReason);
                }

                return (false, lastReason, null, null);
            }

            if (attempt < 3)
            {
                var scrollNotches = !lastZoom.HasValue || lastZoom.Value < 2.2 ? 14 : 10;
                TaskControl.Logger.LogInformation(
                    "黑雾网络定位未取到网格或可见蓝锚点（网格存在={HasGrid}，缩放={Zoom}，第 {Attempt} 次缩小视野重扫 {Notches} 格）",
                    grid != null, lastZoom.HasValue ? $"{lastZoom.Value:0.00}" : "未知", attempt + 1, scrollNotches);
                runtime.GameRegionMove((rect, _) => (rect.Width / 2.0, rect.Height / 2.0));
                for (var notch = 0; notch < scrollNotches; notch++)
                {
                    ct.ThrowIfCancellationRequested();
                    InputHub.Foreground.Mouse.VerticalScroll(-1);
                    await runtime.Delay(50, ct).ConfigureAwait(false);
                }

                await runtime.Delay(400, ct).ConfigureAwait(false);
            }
        }

        return (false, "no_grid_or_blue_waypoint", null, null);
    }

    private static async Task<(bool Clicked, string? FailReason)> TryClickVisibleBlueOrFallbackWaypointAsync(
        GameRuntime runtime,
        QuestMarkerMode markerMode,
        bool allowNonBlueFallback,
        CancellationToken ct,
        Point? preferredAnchor,
        int blueWaypointRankIndex = 0)
    {
        for (var zoomAttempt = 0; zoomAttempt < 2; zoomAttempt++)
        {
            ct.ThrowIfCancellationRequested();
            bool shouldZoomOut;
            using (var mapCapture = runtime.CaptureToRectArea())
            {
                if (!Bv.IsInBigMapUi(mapCapture))
                {
                    return (false, "已不在大地图界面，取消黑雾区蓝锚点兜底传送");
                }

                var (blueIcons, allIcons, usedColorFallback) = FindUnlockedBlueWaypointsWithStats(mapCapture);
                shouldZoomOut = blueIcons.Count == 0 && zoomAttempt == 0;
                if (!shouldZoomOut)
                {
                    var candidateIcons = blueIcons.Count > 0
                        ? blueIcons
                        : (allowNonBlueFallback ? allIcons : []);
                    var markerAnchor = preferredAnchor ?? QuestMarkerDetector.DetectPixelCenter(
                        mapCapture.SrcMat,
                        ignoreCharacterBodyMask: true,
                        mode: markerMode);
                    Rect? nearest;
                    if (blueIcons.Count > 1 && blueWaypointRankIndex > 0)
                    {
                        var ax = markerAnchor?.X ?? (mapCapture.Width / 2.0);
                        var ay = markerAnchor?.Y ?? (mapCapture.Height / 2.0);
                        var ordered = blueIcons
                            .OrderBy(r =>
                            {
                                var dx = r.X + r.Width / 2.0 - ax;
                                var dy = r.Y + r.Height / 2.0 - ay;
                                return dx * dx + dy * dy;
                            })
                            .ToList();
                        var safeIdx = ((blueWaypointRankIndex % ordered.Count) + ordered.Count) % ordered.Count;
                        nearest = ordered[safeIdx];
                    }
                    else
                    {
                        nearest = SelectNearestIcon(candidateIcons, mapCapture.Width, mapCapture.Height, markerAnchor);
                    }

                    if (nearest == null)
                    {
                        return (false, allowNonBlueFallback ? "地图上未找到可用的传送点图标" : "黑雾区视野内未找到已解锁蓝色锚点");
                    }

                    if (blueIcons.Count > 0)
                    {
                        TaskControl.Logger.LogInformation(
                            "智能任务：黑雾区识别到 {BlueCount} 个已解锁蓝锚点（{Method}），点击 ({X}, {Y})",
                            blueIcons.Count,
                            usedColorFallback ? "纯色+白边检测" : "模板+蓝芯校验",
                            nearest.Value.X + nearest.Value.Width / 2,
                            nearest.Value.Y + nearest.Value.Height / 2);
                    }

                    using var iconRa = mapCapture.Derive(nearest.Value);
                    iconRa.Click();
                    return (true, null);
                }
            }

            // 已释放截图后移鼠标至画面中心并逐格缩小视野，再等动画完成重扫
            runtime.GameRegionMove((rect, _) => (rect.Width / 2.0, rect.Height / 2.0));
            for (var notch = 0; notch < 4; notch++)
            {
                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.Mouse.VerticalScroll(-1);
                await runtime.Delay(60, ct).ConfigureAwait(false);
            }

            await runtime.Delay(400, ct).ConfigureAwait(false);
        }

        return (false, "地图上未找到可用的传送点图标");
    }

    private static async Task<SmartToolResult> ConfirmAndWaitMainUiAfterMapClickAsync(
        GameRuntime runtime,
        CancellationToken ct,
        Action? onConfirmed,
        bool allowCandidateFallback = true)
    {
        await runtime.Delay(WaypointPanelDelayMs, ct).ConfigureAwait(false);
        await TryConfirmTeleportPanelAsync(runtime, ct, allowCandidateFallback).ConfigureAwait(false);
        await runtime.Delay(TeleportCompleteDelayMs, ct).ConfigureAwait(false);

        using (var afterTeleport = runtime.CaptureToRectArea())
        {
            if (Bv.IsInBigMapUi(afterTeleport))
            {
                if (!allowCandidateFallback && TryClickTeleportButton(afterTeleport))
                {
                    await runtime.Delay(TeleportCompleteDelayMs, ct).ConfigureAwait(false);
                }
            }
        }

        using (var stillMapCheck = runtime.CaptureToRectArea())
        {
            if (Bv.IsInBigMapUi(stillMapCheck))
            {
                return new SmartToolResult(false, "teleport_failed", "点击传送点后仍在大地图界面，传送失败");
            }
        }

        var stopwatch = Stopwatch.StartNew();
        var waitTimeoutMs = allowCandidateFallback ? MainUiWaitTimeoutMs : Math.Max(MainUiWaitTimeoutMs, 25000);
        while (stopwatch.ElapsedMilliseconds < waitTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();
            using (var current = runtime.CaptureToRectArea())
            {
                if (GameObserver.IsPlayableMainUi(current))
                {
                    onConfirmed?.Invoke();
                    return new SmartToolResult(true, "ok", "已传送到追踪目标附近的传送点");
                }
            }

            await runtime.Delay(MainUiPollIntervalMs, ct).ConfigureAwait(false);
        }

        return new SmartToolResult(false, "teleport_failed", $"传送后等待进入主界面超时（{waitTimeoutMs / 1000} 秒）");
    }

    /// <summary>
    /// 在大地图截图中查找已解锁的蓝色锚点/神像：优先走模板匹配 + 蓝芯校验，未命中时回退到纯色 + 白边检测（适配黑雾与任意缩放）。
    /// </summary>
    internal static List<Rect> FindUnlockedBlueWaypoints(ImageRegion mapCapture)
    {
        return FindUnlockedBlueWaypointsWithStats(mapCapture).BlueIcons;
    }

    private static (List<Rect> BlueIcons, List<Rect> AllIcons, bool UsedColorFallback) FindUnlockedBlueWaypointsWithStats(ImageRegion mapCapture)
    {
        var icons = MatchTemplateHelper.MatchMultiPicForOnePic(
            mapCapture.CacheGreyMat,
            QuickTeleportAssets.Get(mapCapture).MapChooseIconGreyMatList);
        var blueIcons = FilterUnlockedBlueWaypoints(mapCapture.SrcMat, icons);
        if (blueIcons.Count > 0)
        {
            return (blueIcons, icons, false);
        }

        var colorIcons = DetectUnlockedBlueWaypointsByColor(mapCapture.SrcMat);
        return (colorIcons, icons, colorIcons.Count > 0);
    }

    /// <summary>
    /// 快速判断当前大地图中央 60% 区域是否大面积为未解锁暗色黑雾（用于首座神像跳过 30s 特征点空转重试）。
    /// </summary>
    /// <param name="bgr">大地图 BGR 截图。</param>
    /// <returns>暗色低亮度像素占比 &gt;= 60% 时返回 true。</returns>
    internal static bool IsBigMapMostlyFogOfWar(Mat bgr)
    {
        if (bgr == null || bgr.Empty() || bgr.Rows < 100 || bgr.Cols < 100)
        {
            return false;
        }

        var roi = new Rect(
            (int)(bgr.Cols * 0.15),
            (int)(bgr.Rows * 0.20),
            (int)(bgr.Cols * 0.55),
            (int)(bgr.Rows * 0.60));
        if (roi.Width <= 0 || roi.Height <= 0)
        {
            return false;
        }

        using var centerBgr = new Mat(bgr, roi);
        using var centerHsv = new Mat();
        using var vCh = new Mat();
        using var darkMask = new Mat();
        Cv2.CvtColor(centerBgr, centerHsv, ColorConversionCodes.BGR2HSV);
        Cv2.ExtractChannel(centerHsv, vCh, 2);
        Cv2.Threshold(vCh, darkMask, 74, 255, ThresholdTypes.BinaryInv);

        var darkRatio = Cv2.CountNonZero(darkMask) / (double)(roi.Width * roi.Height);
        return darkRatio >= 0.60;
    }

    /// <summary>
    /// 不依赖模板匹配的纯色 + 白边已解锁蓝锚点检测器（专为黑雾大地图与不同缩放比例设计）。
    /// 屏蔽四周固定 HUD 后提取蓝芯轮廓，校验白边外框与蓝色占比以排除灰色未激活点及大面积水域。
    /// </summary>
    internal static List<Rect> DetectUnlockedBlueWaypointsByColor(Mat bgr)
    {
        var result = new List<Rect>();
        if (bgr == null || bgr.Empty() || bgr.Rows < 100 || bgr.Cols < 100)
        {
            return result;
        }

        var w = bgr.Cols;
        var h = bgr.Rows;
        var scale = h / 1080.0;

        using var hsv = new Mat();
        using var hsvBlue = new Mat();
        using var bCh = new Mat();
        using var rCh = new Mat();
        using var bMinusR = new Mat();
        using var brMask = new Mat();
        using var blueMask = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));

        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(88, 65, 120), new Scalar(122, 255, 255), hsvBlue);

        // 要求 B - R >= 25，彻底分离灰/白像素与黑雾底色
        Cv2.ExtractChannel(bgr, bCh, 0);
        Cv2.ExtractChannel(bgr, rCh, 2);
        Cv2.Subtract(bCh, rCh, bMinusR);
        Cv2.Threshold(bMinusR, brMask, 24, 255, ThresholdTypes.Binary);
        Cv2.BitwiseAnd(hsvBlue, brMask, blueMask);

        // 屏蔽大地图四周固定 HUD（顶部状态栏与玩家箭头、左上横幅、左侧缩放条、左下齿轮、右下罗盘/UID）
        Cv2.Rectangle(blueMask, new Rect(0, 0, w, (int)(h * 0.18)), Scalar.Black, -1);
        Cv2.Rectangle(blueMask, new Rect(0, 0, (int)(w * 0.24), (int)(h * 0.28)), Scalar.Black, -1);
        Cv2.Rectangle(blueMask, new Rect(0, 0, (int)(w * 0.055), h), Scalar.Black, -1);
        Cv2.Rectangle(blueMask, new Rect(0, (int)(h * 0.86), (int)(w * 0.08), h - (int)(h * 0.86)), Scalar.Black, -1);
        Cv2.Rectangle(blueMask, new Rect((int)(w * 0.85), (int)(h * 0.84), w - (int)(w * 0.85), h - (int)(h * 0.84)), Scalar.Black, -1);

        Cv2.MorphologyEx(blueMask, blueMask, MorphTypes.Close, kernel);
        Cv2.FindContours(blueMask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var minW = 6 * scale;
        var maxW = 42 * scale;
        var minH = 6 * scale;
        var maxH = 52 * scale;
        var minBluePixels = Math.Max(18, (int)Math.Round(20 * scale * scale));
        var minWhitePixels = Math.Max(12, (int)Math.Round(16 * scale * scale));
        var outerPad = Math.Max(6, (int)Math.Round(10 * scale));
        var clickPad = Math.Max(4, (int)Math.Round(8 * scale));

        using var whiteMask = new Mat();
        Cv2.InRange(hsv, new Scalar(0, 0, 150), new Scalar(180, 75, 255), whiteMask);

        foreach (var contour in contours)
        {
            var rect = Cv2.BoundingRect(contour);
            if (rect.Width < minW || rect.Width > maxW || rect.Height < minH || rect.Height > maxH)
            {
                continue;
            }

            // 仅在蓝芯外接框内统计真实蓝像素
            using var coreBlue = new Mat(blueMask, rect);
            var bluePixels = Cv2.CountNonZero(coreBlue);
            if (bluePixels < minBluePixels)
            {
                continue;
            }

            // 校验白边外框并排除大面积蓝色水域
            var ox = Math.Max(0, rect.X - outerPad);
            var oy = Math.Max(0, rect.Y - outerPad);
            var oright = Math.Min(w, rect.Right + outerPad);
            var obottom = Math.Min(h, rect.Bottom + outerPad);
            var outerRect = new Rect(ox, oy, oright - ox, obottom - oy);
            var outerArea = outerRect.Width * outerRect.Height;
            if (outerArea <= 0)
            {
                continue;
            }

            using var outerWhite = new Mat(whiteMask, outerRect);
            using var outerBlue = new Mat(blueMask, outerRect);
            var whitePixels = Cv2.CountNonZero(outerWhite);
            var outerBluePixels = Cv2.CountNonZero(outerBlue);
            if (whitePixels < minWhitePixels || outerBluePixels / (double)outerArea > 0.45)
            {
                continue;
            }

            var cx = Math.Max(0, rect.X - clickPad);
            var cy = Math.Max(0, rect.Y - clickPad);
            var cright = Math.Min(w, rect.Right + clickPad);
            var cbottom = Math.Min(h, rect.Bottom + clickPad);
            result.Add(new Rect(cx, cy, cright - cx, cbottom - cy));
        }

        return result;
    }

    /// <summary>
    /// 判断大地图上的传送点图标是否为已解锁的蓝色锚点/神像（排除灰色未激活点）。
    /// </summary>
    /// <param name="bgr">大地图 BGR 截图。</param>
    /// <param name="rect">模板匹配得到的图标外接矩形。</param>
    /// <returns>包含足够鲜明蓝/青芯像素时返回 true。</returns>
    internal static bool IsUnlockedBlueWaypointIcon(Mat bgr, Rect rect)
    {
        if (bgr == null || bgr.Empty() || rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        // 仅取图标本身与图像相交的核心矩形（不再外扩以免把水域/雪山底色计入蓝芯）
        var x = Math.Max(0, rect.X);
        var y = Math.Max(0, rect.Y);
        var right = Math.Min(bgr.Cols, rect.X + rect.Width);
        var bottom = Math.Min(bgr.Rows, rect.Y + rect.Height);
        var width = right - x;
        var height = bottom - y;
        if (width < 8 || height < 8)
        {
            return false;
        }

        var roiRect = new Rect(x, y, width, height);
        var roiArea = roiRect.Width * roiRect.Height;

        using var roiBgr = new Mat(bgr, roiRect);
        using var roiHsv = new Mat();
        using var blueMask = new Mat();
        Cv2.CvtColor(roiBgr, roiHsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(roiHsv, new Scalar(90, 90, 140), new Scalar(120, 255, 255), blueMask);

        var bluePixels = Cv2.CountNonZero(blueMask);
        var threshold = Math.Max(10, (int)Math.Ceiling(roiArea * 0.04));
        return bluePixels >= threshold;
    }

    /// <summary>
    /// 从大地图匹配到的传送点图标中筛选出已解锁的蓝色锚点/神像。
    /// </summary>
    /// <param name="bgr">大地图 BGR 截图。</param>
    /// <param name="icons">全部匹配到的传送点矩形。</param>
    /// <returns>仅包含已解锁蓝锚点的列表。</returns>
    internal static List<Rect> FilterUnlockedBlueWaypoints(Mat bgr, IReadOnlyList<Rect> icons)
    {
        ArgumentNullException.ThrowIfNull(icons);
        var result = new List<Rect>();
        if (bgr == null || bgr.Empty() || icons.Count == 0)
        {
            return result;
        }

        foreach (var icon in icons)
        {
            if (IsInBigMapHudArea(icon, bgr.Cols, bgr.Rows) || !IsUnlockedBlueWaypointIcon(bgr, icon))
            {
                continue;
            }

            var cx = icon.X + icon.Width / 2d;
            var cy = icon.Y + icon.Height / 2d;
            var dup = false;
            foreach (var existing in result)
            {
                var ex = existing.X + existing.Width / 2d;
                var ey = existing.Y + existing.Height / 2d;
                if (Math.Abs(ex - cx) <= 12 && Math.Abs(ey - cy) <= 12)
                {
                    dup = true;
                    break;
                }
            }

            if (!dup)
            {
                result.Add(icon);
            }
        }

        return result;
    }

    internal static bool IsInBigMapHudArea(Rect r, int w, int h)
    {
        if (w <= 0 || h <= 0)
        {
            return false;
        }

        var cx = r.X + r.Width / 2d;
        var cy = r.Y + r.Height / 2d;
        return cy < h * 0.18
               || (cx < w * 0.24 && cy < h * 0.28)
               || cx < w * 0.055
               || (cy > h * 0.86 && cx < w * 0.08)
               || (cy > h * 0.84 && cx > w * 0.85);
    }

    public static Rect? SelectNearestIcon(
        IReadOnlyList<Rect> icons,
        int frameWidth,
        int frameHeight,
        Point? anchor = null)
    {
        ArgumentNullException.ThrowIfNull(icons);
        if (icons.Count == 0)
        {
            return null;
        }

        var centerX = anchor?.X ?? (frameWidth / 2.0);
        var centerY = anchor?.Y ?? (frameHeight / 2.0);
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
