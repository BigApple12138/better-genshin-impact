using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 自动开图与探索独立任务：
/// 按大区先点亮七天神像揭开黑雾、再按最近邻解锁传送锚点，沿途顺手开箱打怪，
/// 全部完成后可自动衔接 <see cref="SmartStoryQuestTask"/> 推进主线剧情。
/// </summary>
[SoloTaskInfo(TaskId, "自动开图与探索",
    Description = "按大区自动点亮七天神像与传送锚点（优先神像解黑雾），沿途见到宝箱自动开箱打怪，完成后可自动衔接智能主线",
    Group = "采集与生活", Order = 345)]
public sealed class AutoMapUnlockTask : ISoloTask<AutoMapUnlockParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "auto_map_unlock";

    private const int MaxStepsPerTarget = 28;
    private const int MaxAnchorFailoverAttempts = 3;

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;

    /// <summary>
    /// 创建自动开图与探索任务。
    /// </summary>
    public AutoMapUnlockTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <inheritdoc />
    public async Task<SoloTaskResult<NoData>> RunAsync(AutoMapUnlockParam param, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cfg = _config.AutoMapUnlockConfig ?? new AutoMapUnlockConfig();
        var targetRegion = string.IsNullOrWhiteSpace(param?.TargetRegion) ? cfg.TargetRegion : param!.TargetRegion!;
        var unlockStatuesFirst = param?.UnlockStatuesFirst ?? cfg.UnlockStatuesFirst;
        var includeWaypoints = param?.IncludeWaypoints ?? cfg.IncludeWaypoints;
        var openChestsAlongWay = param?.OpenChestsAlongWay ?? cfg.OpenChestsAlongWay;
        var continueMainStory = param?.ContinueMainStoryAfterUnlock ?? cfg.ContinueMainStoryAfterUnlock;
        var maxTargets = Math.Clamp(param?.MaxTargetsPerRun ?? cfg.MaxTargetsPerRun, 1, 150);
        var maxMinutesPerTarget = Math.Clamp(param?.MaxMinutesPerTarget ?? cfg.MaxMinutesPerTarget, 1, 10);

        var smartConfig = _config.SmartTaskConfig;
        var plannerModel = SmartLlmClient.ResolveModelName(_config, SmartModelTier.Planner);
        var configError = SmartLlmClient.ValidateConfiguration(_config, plannerModel);
        if (configError != null)
        {
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{configError}");
        }

        // 1. 从全量 tp.json 规划本轮待解锁点位（区分“该区域无点位配置”与“已全部解锁”）
        if (!MapLazyAssets.Get().ScenesDic.TryGetValue(nameof(MapTypes.Teyvat), out var teyvatScene)
            || teyvatScene.Points == null)
        {
            return SoloTaskResult.Failed("map_data_missing", "未找到提瓦特传送点数据（tp.json），无法执行自动开图。");
        }

        var completedIds = MapUnlockProgressStore.LoadUnlockedIds(logger: TaskControl.Logger);
        var allRegionTargets = MapUnlockPlanner.BuildTargets(
            teyvatScene.Points,
            targetRegion,
            unlockStatuesFirst,
            includeWaypoints,
            completedIds: null);
        if (allRegionTargets.Count == 0)
        {
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter,
                $"传送点数据中未找到区域「{targetRegion}」的可用神像/锚点，请检查大区选择。");
        }

        var pendingTargets = MapUnlockPlanner.BuildTargets(
            teyvatScene.Points,
            targetRegion,
            unlockStatuesFirst,
            includeWaypoints,
            completedIds);
        var targets = pendingTargets.Take(maxTargets).ToList();

        if (targets.Count == 0 && !continueMainStory)
        {
            return SoloTaskResult.Success($"区域「{targetRegion}」的已选点位已全部记录为解锁完成。");
        }

        var timeout = TimeSpan.FromSeconds(Math.Clamp(smartConfig.LlmTimeoutSeconds, 5, 120));
        var skillSession = new SmartSkillSession
        {
            MarkerMode = QuestMarkerMode.All,
            UseCommissionPathMatcher = false
        };

        var skills = new Dictionary<string, ISmartSkill>(StringComparer.Ordinal)
        {
            ["walk_to_coordinate"] = new WalkToCoordinateSkill(),
            ["move_character"] = new MoveCharacterSkill(),
            ["interact"] = new InteractSkill(),
            ["auto_fight"] = new AutoFightSkill(),
            ["auto_dialogue"] = new AutoDialogueSkill(),
            ["wait"] = new WaitSkill(),
            ["press_key"] = new PressKeySkill(),
            ["click_point"] = new ClickPointSkill(),
            ["return_main_ui"] = new ReturnMainUiSkill(),
            ["ocr_screen"] = new OcrScreenSkill()
        };
        if (smartConfig.EnableHumanTakeover)
        {
            skills["request_human_takeover"] = new RequestHumanTakeoverSkill(SmartHumanTakeoverHub.Shared);
        }

        var allowedTools = skills.Keys
            .Concat([SmartAgentToolkit.ToolUpdatePlan, SmartAgentRuntime.ToolFinishTask])
            .ToHashSet(StringComparer.Ordinal);
        var systemPrompt = MapUnlockPlanner.BuildSystemPrompt(skills.Values, openChestsAlongWay, smartConfig.EnableHumanTakeover);

        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;
        LivePerceptionBus? perceptionBus = null;
        var unlockedCount = 0;
        var skippedCount = 0;
        var stoppedForFocus = false;
        var regionInFogOfWar = false;
        var fogBluePickIndex = 0;
        var unactivatedAnchorIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            // 挂载精准滚轮自动拾取与自动吃药
            try
            {
                autoPickLease = TaskTriggerDispatcher.Instance().AddTrigger(
                    "AutoPick",
                    new AutoPickExternalConfig { ScrollPick = true });
            }
            catch (Exception e)
            {
                TaskControl.Logger.LogWarning(e, "自动开图：启用自动拾取租约失败");
            }

            if (smartConfig.EnableAutoEatInSmartTask)
            {
                try { autoEatLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoEat"); }
                catch (Exception e) { TaskControl.Logger.LogWarning(e, "自动开图：启用自动吃药租约失败"); }
            }

            perceptionBus = new LivePerceptionBus(_runtime, _config, skillSession, TaskControl.Logger);
            skillSession.PerceptionBus = perceptionBus;
            perceptionBus.Start(ct);

            var observer = new GameObserver(_runtime, _config, new TrackerReader());
            TaskControl.Logger.LogInformation(
                "自动开图与探索启动：区域「{Region}」，待处理 {Count} 个点位（神像优先={StatuesFirst}，开锚点={Waypoints}，沿途开箱={Chest}，完成后推主线={Story}）",
                targetRegion, targets.Count, unlockStatuesFirst, includeWaypoints, openChestsAlongWay, continueMainStory);

            for (var idx = 0; idx < targets.Count; idx++)
            {
                ct.ThrowIfCancellationRequested();

                if (!await SmartForegroundGuard.WaitUntilOperableAsync(_runtime, TaskControl.Logger, ct).ConfigureAwait(false))
                {
                    stoppedForFocus = true;
                    TaskControl.Logger.LogWarning("自动开图：游戏窗口持续不在前台或已关闭，停止后续开图点位");
                    break;
                }

                var target = targets[idx];
                TaskControl.Logger.LogInformation(
                    "自动开图：[{Index}/{Total}] 前往{Kind}「{Name}」({X:0.#}, {Y:0.#})",
                    idx + 1, targets.Count, target.IsStatue ? "七天神像" : "传送锚点", target.Name, target.X, target.Y);

                // 先尝试传送到离目标最近的已解锁锚点；若遇黑雾区大地图范围识别失败，立刻改走可见蓝锚点直传不再空转
                var (teleportedNear, detectedFog) = await TryTeleportNearTargetAsync(
                    teyvatScene.Points, target, unactivatedAnchorIds, regionInFogOfWar, unlockedCount == 0, fogBluePickIndex, ct)
                    .ConfigureAwait(false);
                if (detectedFog)
                {
                    regionInFogOfWar = true;
                }
                // 立即清空旧坐标残留（含感知总线快照），防止黑雾区定位失败时沿用传送前旧地图坐标
                skillSession.LastPlayerPosition = null;
                perceptionBus.ResetPlayerPosition();
                skillSession.ObjectiveWorldPosition = new MapCoordinate(target.X, target.Y, nameof(MapTypes.Teyvat));

                // 若传送未成功且当前可定位位置距目标仍超过 1800m，绝不从蒙德/枫丹硬跑 10km 浪费额度
                if (!teleportedNear)
                {
                    var latestPos = perceptionBus.Latest.IsPlayerPositionFresh(TimeSpan.FromSeconds(2))
                        ? perceptionBus.Latest.PlayerPosition
                        : null;
                    if (latestPos != null && string.Equals(latestPos.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
                    {
                        var remainDist = Math.Sqrt(
                            (target.X - latestPos.X) * (target.X - latestPos.X)
                            + (target.Y - latestPos.Y) * (target.Y - latestPos.Y));
                        if (remainDist > 1800)
                        {
                            skillSession.ObjectiveWorldPosition = null;
                            skippedCount++;
                            TaskControl.Logger.LogWarning(
                                "自动开图：未能传送到「{Name}」附近（当前距离约 {Dist:0}m），已跳过以免超远徒步",
                                target.Name, remainDist);
                            continue;
                        }
                    }
                }

                skillSession.LastTool = null;
                SmartToolResult? lastResult = null;
                var goal = $"解锁「{target.Country}」{(target.IsStatue ? "七天神像" : "传送锚点")}：{target.Name}（目标坐标 {target.X:0.#}, {target.Y:0.#}）";
                var profile = new SmartAgentProfile(
                    ProfileId: $"{TaskId}_{target.Id}",
                    Goal: goal,
                    SystemPrompt: systemPrompt,
                    AllowedTools: allowedTools,
                    MaxSteps: MaxStepsPerTarget,
                    MaxMinutes: maxMinutesPerTarget,
                    MaxConsecutiveFailures: 5,
                    MaxStepsWithoutProgress: 12,
                    EnableDualModelRouting: false,
                    EnableHumanTakeover: smartConfig.EnableHumanTakeover,
                    HumanTakeoverTimeoutMinutes: smartConfig.HumanTakeoverTimeoutMinutes,
                    HumanTakeoverTimeoutAction: SmartTaskConfig.ResolveTakeoverTimeoutAction(smartConfig.HumanTakeoverTimeoutAction));

                using var session = SmartLlmClient.CreateSession(
                    _config, plannerModel, systemPrompt, TaskControl.Logger, maxHistoryTurns: 14, enableSemanticCompaction: false);
                var startedAt = DateTime.Now;
                var llmCalls = 0;

                var runtimeLoop = new SmartAgentRuntime(profile, TaskControl.Logger, SmartHumanTakeoverHub.Shared);
                var runResult = await runtimeLoop.RunAsync(
                    decide: async (step, prompt, _, token) =>
                    {
                        skillSession.CurrentStep = step + 1;
                        var pause = await SmartForegroundGuard.EnsureOperableOrPauseDecisionAsync(
                            _runtime, profile, SmartHumanTakeoverHub.Shared, step + 1, goal, TaskControl.Logger, token)
                            .ConfigureAwait(false);
                        if (pause != null)
                        {
                            stoppedForFocus = true;
                            return (pause, "[FOREGROUND_GUARD] " + pause.Reason, null);
                        }

                        // 过场与对话 0-LLM 快反射
                        using (var snap = _runtime.CaptureToRectArea())
                        {
                            if (Bv.IsInTalkUi(snap))
                            {
                                return (new SmartDecision("auto_dialogue", new JObject { ["seconds"] = 30 }, "对话快反射"), "[REFLEX] talk", null);
                            }
                        }

                        GameObservation? obs = null;
                        try { obs = observer.Observe(skillSession, lastResult, step, llmCalls, startedAt, token); }
                        catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                        {
                            TaskControl.Logger.LogDebug(ex, "自动开图：单步观察失败");
                        }

                        byte[]? jpeg = null;
                        if (smartConfig.SendScreenshots)
                        {
                            using var frame = _runtime.CaptureToRectArea();
                            jpeg = SmartScreenshot.ToJpeg(frame);
                        }

                        var elevationText = Math.Abs(target.Z) > 0.1 ? $"，海拔 Z≈{target.Z:0.#}" : string.Empty;
                        var sb = new StringBuilder(prompt).AppendLine();
                        sb.AppendLine($"【目标点位】{(target.IsStatue ? "七天神像" : "传送锚点")}「{target.Name}」({target.X:0.#}, {target.Y:0.#}{elevationText})");
                        if (obs?.PlayerPosition != null)
                        {
                            var dist = Math.Sqrt(
                                (target.X - obs.PlayerPosition.X) * (target.X - obs.PlayerPosition.X)
                                + (target.Y - obs.PlayerPosition.Y) * (target.Y - obs.PlayerPosition.Y));
                            sb.AppendLine($"【当前位置】({obs.PlayerPosition.X:0.#}, {obs.PlayerPosition.Y:0.#})[{obs.PlayerPosition.MapName}]，距目标约 {dist:0.#}m");
                        }

                        else
                        {
                            sb.AppendLine("【黑雾区无坐标提示】当前小地图处于黑雾区暂无法读取坐标，请勿调用 walk_to_coordinate！请直接观察左上角小地图里的灰色神像/锚点图标方向，并结合 3D 画面里冲天的红色光柱，用 move_character 转向并直奔红光柱点亮。");
                        }

                        if (!string.IsNullOrWhiteSpace(obs?.RelativeDirectionToObjective))
                        {
                            sb.AppendLine($"【目标相对镜头方向】{obs.RelativeDirectionToObjective}");
                        }

                        llmCalls++;
                        var llmRes = await session.AskAsync(sb.ToString(), jpeg, timeout, token).ConfigureAwait(false);
                        if (llmRes.Error != null)
                        {
                            return (null, llmRes.Reply, llmRes.Error);
                        }

                        var decision = SmartDecisionParser.Parse(llmRes.Reply, allowedTools);
                        return decision != null
                            ? (decision, llmRes.Reply, null)
                            : (null, llmRes.Reply, "模型输出不是合法的 JSON 决策");
                    },
                    execute: async (decision, token) =>
                    {
                        if (!skills.TryGetValue(decision.Tool, out var skill))
                        {
                            return new SmartToolResult(false, "unknown_tool", $"未注册技能：{decision.Tool}");
                        }

                        var revive = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(_runtime, _config, skillSession, token)
                            .ConfigureAwait(false);
                        if (revive != null)
                        {
                            lastResult = revive;
                            return revive;
                        }

                        skillSession.LastTool = decision.Tool;
                        var res = await skill.ExecuteAsync(_runtime, _config, skillSession, decision.Args, token)
                            .ConfigureAwait(false);
                        lastResult = res;
                        return res;
                    },
                    log: null,
                    ct: ct).ConfigureAwait(false);

                if (stoppedForFocus)
                {
                    break;
                }

                if (runResult.Success)
                {
                    unlockedCount++;
                    if (target.IsStatue)
                    {
                        // 成功点亮七天神像后该片区黑雾已解开，后续点位恢复常规精准传送
                        regionInFogOfWar = false;
                    }
                    MapUnlockProgressStore.MarkUnlocked(target.Id, logger: TaskControl.Logger);
                    TaskControl.Logger.LogInformation("自动开图：已完成「{Name}」（累计成功 {Unlocked}，跳过 {Skipped}）",
                        target.Name, unlockedCount, skippedCount);
                }
                else
                {
                    skippedCount++;
                    if (regionInFogOfWar)
                    {
                        fogBluePickIndex++;
                    }
                    TaskControl.Logger.LogWarning("自动开图：跳过「{Name}」：{Reason}", target.Name, runResult.Message);
                }
            }
        }
        finally
        {
            skillSession.PerceptionBus = null;
            if (perceptionBus != null)
            {
                await perceptionBus.DisposeAsync().ConfigureAwait(false);
            }

            autoEatLease?.Dispose();
            autoPickLease?.Dispose();
        }

        if (stoppedForFocus)
        {
            return SoloTaskResult.Partial("map_unlock_paused",
                $"游戏窗口失焦或已关闭，自动开图已安全暂停（已解锁 {unlockedCount} 个，跳过 {skippedCount} 个）。");
        }

        var unlockSummary = $"自动开图完成：区域「{targetRegion}」已解锁 {unlockedCount}/{targets.Count} 个，跳过 {skippedCount} 个。";
        if (continueMainStory && !ct.IsCancellationRequested)
        {
            if (targets.Count > 0 && unlockedCount == 0)
            {
                var deferMsg = $"{unlockSummary} 本轮未能解锁任何新神像/锚点（可能目标大区黑雾尚未开放，请先手动传送进该大区任意蓝色锚点一次再启动），已暂缓自动衔接主线。";
                TaskControl.Logger.LogWarning("自动开图：{Msg}", deferMsg);
                return SoloTaskResult.Partial("map_unlock_no_progress", deferMsg);
            }

            TaskControl.Logger.LogInformation("自动开图：{Summary} 即将自动衔接智能主线/世界任务", unlockSummary);
            Notify.Event(NotificationEvent.SmartTaskStart).Success($"{unlockSummary} 开始推进主线");
            var storyRes = await new SmartStoryQuestTask(_runtime, _config)
                .RunAsync(new SmartStoryQuestParam(), ct)
                .ConfigureAwait(false);
            var combined = $"{unlockSummary} 主线结果：{storyRes.Message}";
            return storyRes.Kind == SoloTaskResultKind.Succeeded
                ? SoloTaskResult.Success(combined)
                : SoloTaskResult.Partial("map_unlock_story_partial", combined);
        }

        return unlockedCount > 0 || targets.Count == 0
            ? SoloTaskResult.Success(unlockSummary)
            : SoloTaskResult.Partial("map_unlock_partial", unlockSummary);
    }

    private static bool IsBigMapLocationFailure(Exception ex)
    {
        for (var cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur.GetType().Name.Contains("TeleportLocationException", StringComparison.Ordinal)
                || cur.Message.Contains("大地图范围识别失败", StringComparison.Ordinal)
                || cur.Message.Contains("识别地图中心失败", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<(bool Teleported, bool DetectedFogOfWar)> TryTeleportNearTargetAsync(
        IReadOnlyList<AutoTrackPath.Model.GiTpPosition> allTeyvatPoints,
        MapUnlockTarget target,
        HashSet<string> unactivatedAnchorIds,
        bool regionInFogOfWar,
        bool isFirstUnlockProbe,
        int fogBluePickIndex,
        CancellationToken ct)
    {
        var detectedFog = regionInFogOfWar;
        try
        {
            var tpTask = new TpTask(_runtime, _config, ct);
            var regionSwitchFailed = false;

            // 首座神像先用 ~2.6s 切到目标大区做 50ms 黑雾快判，命中黑雾立刻省掉 TpTask.Tp 的 30s 无效重试
            if (!regionInFogOfWar && target.IsStatue && isFirstUnlockProbe && !string.IsNullOrWhiteSpace(target.Country))
            {
                var openedBigMap = false;
                using (var cap0 = _runtime.CaptureToRectArea())
                {
                    openedBigMap = Bv.IsInBigMapUi(cap0);
                }

                if (!openedBigMap)
                {
                    InputHub.Foreground.Keyboard.KeyPress(Vanara.PInvoke.User32.VK.VK_M);
                    await _runtime.Delay(700, ct).ConfigureAwait(false);
                }

                try
                {
                    await tpTask.SwitchArea(target.Country).ConfigureAwait(false);
                    await _runtime.Delay(300, ct).ConfigureAwait(false);
                    using var fogCap = _runtime.CaptureToRectArea();
                    if (Bv.IsInBigMapUi(fogCap) && TeleportNearObjectiveSkill.IsBigMapMostlyFogOfWar(fogCap.SrcMat))
                    {
                        detectedFog = true;
                        TaskControl.Logger.LogInformation(
                            "自动开图：检测到区域「{Country}」大地图中央大面积为未解锁黑雾，直接秒切「已解锁蓝锚点」直点传送",
                            target.Country);
                    }
                }
                catch (Exception switchEx) when (switchEx is not NormalEndException and not OperationCanceledException)
                {
                    regionSwitchFailed = true;
                    TaskControl.Logger.LogDebug(switchEx, "自动开图：黑雾预检切换区域「{Country}」失败", target.Country);
                }
            }

            if (!detectedFog && !regionSwitchFailed)
            {
                var nearest = tpTask.GetNearestNTpPoints(target.X, target.Y, nameof(MapTypes.Teyvat), 12)
                    .Where(p => !string.Equals(p.Id, target.Id, StringComparison.Ordinal)
                                && !unactivatedAnchorIds.Contains(p.Id)
                                && (p.Type == "Goddess" || p.Type == "TeleportWaypoint"))
                    .Take(MaxAnchorFailoverAttempts)
                    .ToList();

                foreach (var anchor in nearest)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await tpTask.Tp(anchor.X, anchor.Y, nameof(MapTypes.Teyvat)).ConfigureAwait(false);
                        return (true, false);
                    }
                    catch (TpPointNotActivate)
                    {
                        unactivatedAnchorIds.Add(anchor.Id);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not NormalEndException)
                    {
                        if (IsBigMapLocationFailure(ex))
                        {
                            detectedFog = true;
                            TaskControl.Logger.LogWarning(
                                "自动开图：大地图处于黑雾区无法特征点定位，立即切换为「已解锁蓝锚点」直点传送（不再空转重试）");
                            break;
                        }

                        if (CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion(ex.Message, ex) != null)
                        {
                            regionSwitchFailed = true;
                            TaskControl.Logger.LogWarning("自动开图：目标大区「{Country}」暂未出现在区域列表，尝试边界跨区锚点", anchor.Country);
                            break;
                        }

                        TaskControl.Logger.LogDebug(ex, "自动开图：候选锚点 {Name} 传送失败，尝试下一个", anchor.Name);
                    }
                }
            }

            // 黑雾区快路径：仅在确认已切入目标大区大地图时，直接识别并点击可见的已解锁蓝锚点
            if (detectedFog && !regionSwitchFailed)
            {
                var onBigMap = false;
                using (var cap = _runtime.CaptureToRectArea())
                {
                    onBigMap = Bv.IsInBigMapUi(cap);
                }

                var areaReady = true;
                if (!onBigMap)
                {
                    InputHub.Foreground.Keyboard.KeyPress(Vanara.PInvoke.User32.VK.VK_M);
                    await _runtime.Delay(700, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(target.Country))
                    {
                        try
                        {
                            await tpTask.SwitchArea(target.Country).ConfigureAwait(false);
                        }
                        catch (Exception switchEx) when (switchEx is not NormalEndException and not OperationCanceledException)
                        {
                            regionSwitchFailed = true;
                            areaReady = false;
                            TaskControl.Logger.LogDebug(switchEx, "自动开图：黑雾区切换区域「{Country}」失败，放弃在旧区点击蓝锚点", target.Country);
                        }
                    }
                }

                if (areaReady)
                {
                    var blueTeleported = await TeleportNearObjectiveSkill
                        .TryTeleportViaVisibleBlueWaypointAsync(
                            _runtime,
                            QuestMarkerMode.StoryGoldAndBlue,
                            ct,
                            preferredAnchor: null,
                            blueWaypointRankIndex: fogBluePickIndex)
                        .ConfigureAwait(false);
                    if (blueTeleported)
                    {
                        return (true, true);
                    }
                }

                // 未点击成功时安全退出大地图回到主界面，避免影响后续动作
                try { await new ReturnMainUiTask(_runtime).Start(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogDebug(ex, "自动开图：黑雾区蓝锚点未命中后返回主界面异常");
                }
            }

            // 目标大区尚未解锁导致区域列表缺失时，改试离目标最近的跨区边界锚点（如须弥浮罗囿→纳塔）
            if (regionSwitchFailed && !string.IsNullOrWhiteSpace(target.Country))
            {
                var borderAnchors = allTeyvatPoints
                    .Where(p => p.Position is { Length: >= 3 }
                                && !string.IsNullOrWhiteSpace(p.Country)
                                && !string.Equals(p.Country, target.Country, StringComparison.OrdinalIgnoreCase)
                                && !unactivatedAnchorIds.Contains(p.Id)
                                && (p.Type == "Goddess" || p.Type == "TeleportWaypoint"))
                    .OrderBy(p => (p.X - target.X) * (p.X - target.X) + (p.Y - target.Y) * (p.Y - target.Y))
                    .Take(2)
                    .ToList();

                foreach (var border in borderAnchors)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await tpTask.Tp(border.X, border.Y, nameof(MapTypes.Teyvat)).ConfigureAwait(false);
                        return (true, detectedFog);
                    }
                    catch (TpPointNotActivate)
                    {
                        unactivatedAnchorIds.Add(border.Id);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not NormalEndException)
                    {
                        TaskControl.Logger.LogDebug(ex, "自动开图：跨区边界锚点 {Name} 传送失败", border.Name);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is not NormalEndException)
        {
            TaskControl.Logger.LogDebug(e, "自动开图：传送至目标附近失败，改从当前位置出发");
        }

        return (false, detectedFog);
    }
}
