using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing.MapMarker;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Vanara.PInvoke;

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
    private readonly AllConfig _navConfig;

    /// <summary>
    /// 创建自动开图与探索任务。
    /// </summary>
    public AutoMapUnlockTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        try
        {
            _navConfig = JsonSerializer.Deserialize<AllConfig>(
                JsonSerializer.Serialize(config, ConfigService.JsonOptions), ConfigService.JsonOptions) ?? new AllConfig();
            _navConfig.TpConfig.BigMapPositioningMode = BigMapPositioningMode.LandmarkFirst;
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogWarning(ex, "自动开图：克隆导航配置失败，回退到基础配置克隆");
            _navConfig = config;
        }

        try
        {
            _landmarkTpConfig = JsonSerializer.Deserialize<TpConfig>(
                JsonSerializer.Serialize(_navConfig.TpConfig, ConfigService.JsonOptions), ConfigService.JsonOptions)
                ?? new TpConfig();
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogWarning(ex, "自动开图：克隆 TpConfig 失败，使用默认 TpConfig");
            _landmarkTpConfig = new TpConfig();
        }
        _landmarkTpConfig.BigMapPositioningMode = BigMapPositioningMode.LandmarkFirst;
    }

    private readonly TpConfig _landmarkTpConfig;

    /// <inheritdoc />
    public async Task<SoloTaskResult<NoData>> RunAsync(AutoMapUnlockParam param, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cfg = _config.AutoMapUnlockConfig ?? new AutoMapUnlockConfig();
        var targetRegion = string.IsNullOrWhiteSpace(param?.TargetRegion) ? cfg.TargetRegion : param!.TargetRegion!;
        var unlockStatuesFirst = param?.UnlockStatuesFirst ?? cfg.UnlockStatuesFirst;
        var includeWaypoints = param?.IncludeWaypoints ?? cfg.IncludeWaypoints;
        var skipUndergroundWaypoints = param?.SkipUndergroundWaypoints ?? cfg.SkipUndergroundWaypoints;
        var openChestsAlongWay = param?.OpenChestsAlongWay ?? cfg.OpenChestsAlongWay;
        var continueMainStory = param?.ContinueMainStoryAfterUnlock ?? cfg.ContinueMainStoryAfterUnlock;
        var maxTargets = Math.Clamp(param?.MaxTargetsPerRun ?? cfg.MaxTargetsPerRun, 1, 150);
        var maxMinutesPerTarget = Math.Clamp(param?.MaxMinutesPerTarget ?? cfg.MaxMinutesPerTarget, 1, 10);

        var smartConfig = _config.SmartTaskConfig;
        var plannerModel = SmartLlmClient.ResolveModelName(_config, SmartModelTier.Planner);
        var configError = SmartLlmClient.ValidateConfiguration(_config, plannerModel);
        var llmAvailable = configError == null;
        if (!llmAvailable)
        {
            TaskControl.Logger.LogWarning("自动开图：LLM 配置不可用（{Error}），非黑雾兜底段将跳过，黑雾段仍使用网络定位与标记导航推进", configError);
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
            completedIds: null,
            skipUndergroundWaypoints: skipUndergroundWaypoints);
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
            completedIds,
            skipUndergroundWaypoints: skipUndergroundWaypoints);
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
        var allowedTools = skills.Keys
            .Concat([SmartAgentToolkit.ToolUpdatePlan, SmartAgentRuntime.ToolFinishTask])
            .ToHashSet(StringComparer.Ordinal);
        var systemPrompt = MapUnlockPlanner.BuildSystemPrompt(skills.Values, openChestsAlongWay, false);

        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;
        SmartRunLogger? runLogger = null;
        LivePerceptionBus? perceptionBus = null;
        var unlockedCount = 0;
        var skippedCount = 0;
        var stoppedForFocus = false;
        var regionInFogOfWar = false;
        var fogBluePickIndex = 0;
        var unactivatedAnchorIds = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            try
            {
                runLogger = new SmartRunLogger(Global.Absolute(Path.Combine("log", "AutoMapUnlock")));
            }
            catch (Exception ex)
            {
                TaskControl.Logger.LogWarning(ex, "自动开图：创建决策日志目录失败，本次仅写主日志");
            }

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
                    "自动开图：[{Index}/{Total}] 前往{Kind}「{Name}」(ID={Id}, {X:0.#}, {Y:0.#})",
                    idx + 1, targets.Count, target.IsStatue ? "七天神像" : "传送锚点", target.Name, target.Id, target.X, target.Y);

                // 先尝试传送到离目标最近的已解锁锚点；若遇黑雾区大地图范围识别失败，立刻改走可见蓝锚点直传不再空转
                var (teleportedNear, detectedFog, anchorX, anchorY) = await TryTeleportNearTargetAsync(
                    teyvatScene.Points, target, unactivatedAnchorIds, regionInFogOfWar, unlockedCount == 0, fogBluePickIndex, ct)
                    .ConfigureAwait(false);
                if (detectedFog)
                {
                    regionInFogOfWar = true;
                }
                if (teleportedNear && anchorX.HasValue && anchorY.HasValue && (regionInFogOfWar || detectedFog))
                {
                    if (MapUnlockPlanner.ReorderRemainingTargetsByAnchor(targets, idx, anchorX.Value, anchorY.Value, unlockStatuesFirst))
                    {
                        target = targets[idx];
                        TaskControl.Logger.LogInformation(
                            "自动开图：已按当前落点 ({Ax:0.#}, {Ay:0.#}) 重排剩余点位，优先前往最近目标「{Name}」(ID={Id})",
                            anchorX.Value, anchorY.Value, target.Name, target.Id);
                    }
                }
                MapCoordinate? posBeforeReset = null;
                if (!teleportedNear)
                {
                    if (perceptionBus.Latest.IsPlayerPositionFresh(TimeSpan.FromSeconds(2)) && perceptionBus.Latest.PlayerPosition != null)
                    {
                        posBeforeReset = perceptionBus.Latest.PlayerPosition;
                    }
                    else
                    {
                        try
                        {
                            using var cap = _runtime.CaptureToRectArea();
                            posBeforeReset = GameObserver.TryLocatePlayer(cap, _config);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            TaskControl.Logger.LogDebug(ex, "自动开图：传送失败后现读位置失败");
                        }
                    }
                }

                // 立即清空旧坐标残留（含感知总线快照），防止黑雾区定位失败时沿用传送前旧地图坐标
                skillSession.LastPlayerPosition = null;
                perceptionBus.ResetPlayerPosition();
                skillSession.ObjectiveWorldPosition = new MapCoordinate(target.X, target.Y, nameof(MapTypes.Teyvat));

                // 若传送未成功且当前可定位位置距目标仍超过 1800m，绝不从蒙德/枫丹硬跑 10km 浪费额度
                if (ShouldSkipAfterFailedTeleport(teleportedNear, posBeforeReset, target.X, target.Y, regionInFogOfWar || detectedFog, out var remainDist))
                {
                    skillSession.ObjectiveWorldPosition = null;
                    skippedCount++;
                    TaskControl.Logger.LogWarning(
                        "自动开图：未能传送到「{Name}」(ID={Id}) 附近（当前距离约 {Dist}m，位置可读={HasPos}），已跳过以免超远徒步或盲走",
                        target.Name, target.Id, remainDist.HasValue ? $"{remainDist.Value:0}" : "未知", posBeforeReset != null);
                    continue;
                }

                if (regionInFogOfWar || detectedFog)
                {
                    SmartToolResult markerRes;
                    try
                    {
                        markerRes = await TryUnlockByMarkerAsync(target, skillSession, maxMinutesPerTarget, anchorX, anchorY, ct)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
                    {
                        markerRes = new SmartToolResult(false, "marker_nav_exception", $"标记开图流程异常：{ex.Message}");
                    }
                    if (markerRes.Success)
                    {
                        unlockedCount++;
                        fogBluePickIndex = 0;
                        if (target.IsStatue)
                        {
                            regionInFogOfWar = false;
                        }
                        MapUnlockProgressStore.MarkUnlocked(target.Id, logger: TaskControl.Logger);
                        TaskControl.Logger.LogInformation("自动开图：已完成「{Name}」(ID={Id})（累计成功 {Unlocked}，跳过 {Skipped}）",
                            target.Name, target.Id, unlockedCount, skippedCount);
                    }
                    else if (ShouldFallbackToVisualAfterMarkerFailure(
                                 target.X, target.Y, anchorX, anchorY, llmAvailable,
                                 failureReason: markerRes.Code, failureMessage: markerRes.Message))
                    {
                        TaskControl.Logger.LogWarning(
                            "自动开图：「{Name}」(ID={Id}) 标记导航未完成（{Reason}），但距当前落点在近距范围内，改由视觉推进接管",
                            target.Name, target.Id, markerRes.Message);
                    }
                    else
                    {
                        skippedCount++;
                        fogBluePickIndex++;
                        TaskControl.Logger.LogWarning("自动开图：跳过「{Name}」(ID={Id})：{Reason}（锚点轮换索引={Pick}）",
                            target.Name, target.Id, markerRes.Message, fogBluePickIndex);
                        continue;
                    }

                    if (markerRes.Success)
                    {
                        continue;
                    }
                }

                // 非黑雾区优先走 0-LLM A* 分段移动，仅在卡死或未确认点亮时平滑交回 LLM 视觉脱困
                if (!(regionInFogOfWar || detectedFog))
                {
                    var aStarRes = await TryUnlockByAStarWalkAsync(
                        target, skillSession, perceptionBus, openChestsAlongWay, maxMinutesPerTarget, ct)
                        .ConfigureAwait(false);
                    if (aStarRes.Success)
                    {
                        unlockedCount++;
                        if (target.IsStatue)
                        {
                            regionInFogOfWar = false;
                        }
                        MapUnlockProgressStore.MarkUnlocked(target.Id, logger: TaskControl.Logger);
                        TaskControl.Logger.LogInformation(
                            "自动开图：已通过 A* 导航点亮「{Name}」(ID={Id})（累计成功 {Unlocked}，跳过 {Skipped}）",
                            target.Name, target.Id, unlockedCount, skippedCount);
                        continue;
                    }

                    // 恢复总目标坐标，供后续 LLM 视觉脱困继续使用
                    skillSession.ObjectiveWorldPosition = new MapCoordinate(target.X, target.Y, nameof(MapTypes.Teyvat));
                    if (aStarRes.Code is "character_dead" or "target_timeout")
                    {
                        skippedCount++;
                        TaskControl.Logger.LogWarning("自动开图：跳过「{Name}」(ID={Id})：{Reason}",
                            target.Name, target.Id, aStarRes.Message);
                        continue;
                    }

                    if (llmAvailable)
                    {
                        TaskControl.Logger.LogWarning(
                            "自动开图：「{Name}」(ID={Id}) A* 导航未完成（{Reason}），交回 LLM 视觉脱困接管",
                            target.Name, target.Id, aStarRes.Message);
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
                    EnableHumanTakeover: false,
                    HumanTakeoverTimeoutMinutes: smartConfig.HumanTakeoverTimeoutMinutes,
                    HumanTakeoverTimeoutAction: SmartTaskConfig.ResolveTakeoverTimeoutAction(smartConfig.HumanTakeoverTimeoutAction));

                using var session = SmartLlmClient.CreateSession(
                    _config, plannerModel, systemPrompt, TaskControl.Logger, maxHistoryTurns: 14, enableSemanticCompaction: false);
                var startedAt = DateTime.Now;
                var llmCalls = 0;

                var runtimeLoop = new SmartAgentRuntime(profile, TaskControl.Logger, SmartHumanTakeoverHub.Shared);
                if (!llmAvailable)
                {
                    skippedCount++;
                    TaskControl.Logger.LogWarning("自动开图：「{Name}」(ID={Id}) 非黑雾段需要 LLM 但配置不可用，跳过", target.Name, target.Id);
                    continue;
                }

                SmartAgentRunResult? runResult = null;
                using var targetLoopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                targetLoopCts.CancelAfter(TimeSpan.FromMinutes(maxMinutesPerTarget));
                try
                {
                    runResult = await runtimeLoop.RunAsync(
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
                            sb.AppendLine("【黑雾区无坐标提示】当前小地图处于黑雾区暂无法读取坐标，请勿调用 walk_to_coordinate！请结合 3D 画面里冲天的红色光柱、神像轮廓与道路走向，用 move_character 转向推进。");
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
                    log: entry => runLogger?.LogStep(entry),
                    ct: targetLoopCts.Token,
                    logDirectory: runLogger?.RunDirectory).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && targetLoopCts.IsCancellationRequested)
                {
                    TaskControl.Logger.LogWarning("自动开图：「{Name}」(ID={Id}) 达到单点最大运行时间 {Min} 分钟，安全跳过",
                        target.Name, target.Id, maxMinutesPerTarget);
                }

                if (stoppedForFocus)
                {
                    break;
                }

                if (runResult?.Success == true)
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
                    TaskControl.Logger.LogWarning("自动开图：跳过「{Name}」(ID={Id})：{Reason}",
                        target.Name, target.Id, runResult?.Message ?? "单点超时或被中断");
                }
            }
        }
        finally
        {
            runLogger?.Dispose();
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

    internal static bool ShouldSkipAfterFailedTeleport(
        bool teleportedNear, MapCoordinate? currentPos, double targetX, double targetY, bool fogContext, out double? remainDist)
    {
        remainDist = null;
        if (teleportedNear)
        {
            return false;
        }

        if (currentPos != null && string.Equals(currentPos.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
        {
            var dist = Math.Sqrt(
                (targetX - currentPos.X) * (targetX - currentPos.X)
                + (targetY - currentPos.Y) * (targetY - currentPos.Y));
            remainDist = dist;
            return dist > 1800;
        }

        return fogContext;
    }

    internal static Point2d ComputeMarkerOffsetPoint(
        double targetX,
        double targetY,
        double? anchorX,
        double? anchorY,
        double offsetMeters = 32)
    {
        if (anchorX.HasValue && anchorY.HasValue)
        {
            var dx = anchorX.Value - targetX;
            var dy = anchorY.Value - targetY;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len > offsetMeters + 10)
            {
                var scale = offsetMeters / len;
                return new Point2d(targetX + dx * scale, targetY + dy * scale);
            }
        }

        return new Point2d(targetX + offsetMeters, targetY);
    }

    internal static bool ShouldFallbackToVisualAfterMarkerFailure(
        double targetX,
        double targetY,
        double? anchorX,
        double? anchorY,
        bool llmAvailable,
        double maxVisualFallbackMeters = 600,
        string? failureReason = null,
        string? failureMessage = null)
    {
        if (!llmAvailable || !anchorX.HasValue || !anchorY.HasValue)
        {
            return false;
        }

        if (string.Equals(failureReason, "character_dead", StringComparison.OrdinalIgnoreCase)
            || string.Equals(failureReason, "target_timeout", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(failureMessage)
            && (failureMessage.Contains("失去焦点", StringComparison.Ordinal)
                || failureMessage.Contains("已关闭", StringComparison.Ordinal)
                || failureMessage.Contains("取消", StringComparison.Ordinal)))
        {
            return false;
        }

        var dist = Math.Sqrt((targetX - anchorX.Value) * (targetX - anchorX.Value)
                             + (targetY - anchorY.Value) * (targetY - anchorY.Value));
        return dist <= maxVisualFallbackMeters;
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

    private async Task<(bool Teleported, bool DetectedFogOfWar, double? AnchorX, double? AnchorY)> TryTeleportNearTargetAsync(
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
            var tpTask = new TpTask(_runtime, _navConfig, ct);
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
                    _runtime.Input.Foreground.Keyboard.KeyPress(Vanara.PInvoke.User32.VK.VK_M);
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
                    TaskControl.Logger.LogDebug(switchEx, "自动开图：黑雾预检切换区域「{Country}」失败，继续常规锚点传送路径", target.Country);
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
                        return (true, false, null, null);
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
                    _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_M);
                    await _runtime.Delay(700, ct).ConfigureAwait(false);
                }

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

                if (areaReady)
                {
                    var bluePick = await TeleportNearObjectiveSkill
                        .TryTeleportNearestBlueToWorldTargetAsync(
                            _runtime, target.X, target.Y, nameof(MapTypes.Teyvat), _landmarkTpConfig, fogBluePickIndex, ct)
                        .ConfigureAwait(false);
                    if (bluePick.Teleported)
                    {
                        return (true, true, bluePick.AnchorX, bluePick.AnchorY);
                    }

                    TaskControl.Logger.LogDebug("自动开图：网络定位选蓝锚点未成功：{Reason}", bluePick.Reason);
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
                        return (true, detectedFog, null, null);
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

        return (false, detectedFog, null, null);
    }

    /// <summary>
    /// 将 A* 规划路径转化为黑雾区大地图安全标点停靠序列：剔除目标 45m 内的尾部碎点，
    /// 并保证最终停靠点距神像/锚点中心约 <paramref name="finalOffsetMeters"/> 米以避开图标遮挡框。
    /// </summary>
    internal static List<Point2d> BuildMarkerApproachStops(
        IReadOnlyList<Point2d> routeWaypoints,
        Point2d? anchor,
        MapUnlockTarget target,
        double finalOffsetMeters = 58.0)
    {
        var stops = new List<Point2d>();
        foreach (var wp in routeWaypoints)
        {
            var d = Math.Sqrt((wp.X - target.X) * (wp.X - target.X) + (wp.Y - target.Y) * (wp.Y - target.Y));
            if (d < 45.0)
            {
                continue;
            }

            stops.Add(wp);
        }

        if (stops.Count > 0)
        {
            var last = stops[^1];
            var lastDist = Math.Sqrt((last.X - target.X) * (last.X - target.X) + (last.Y - target.Y) * (last.Y - target.Y));
            if (lastDist <= 85.0)
            {
                return stops;
            }

            var finalStop = ComputeMarkerOffsetPoint(target.X, target.Y, last.X, last.Y, finalOffsetMeters);
            stops.Add(finalStop);
            return stops;
        }

        var fallbackStop = ComputeMarkerOffsetPoint(target.X, target.Y, anchor?.X, anchor?.Y, finalOffsetMeters);
        stops.Add(fallbackStop);
        return stops;
    }

    private static Point2d ComputeRotatedOffsetPoint(
        double targetX,
        double targetY,
        double? fromX,
        double? fromY,
        double offsetMeters,
        double angleDegrees)
    {
        var baseOffset = ComputeMarkerOffsetPoint(targetX, targetY, fromX, fromY, offsetMeters);
        var vx = baseOffset.X - targetX;
        var vy = baseOffset.Y - targetY;
        var rad = angleDegrees * Math.PI / 180.0;
        var cos = Math.Cos(rad);
        var sin = Math.Sin(rad);
        return new Point2d(targetX + vx * cos - vy * sin, targetY + vx * sin + vy * cos);
    }

    private async Task<SmartToolResult> TryUnlockByMarkerAsync(
        MapUnlockTarget target,
        SmartSkillSession session,
        int maxMinutes,
        double? anchorX,
        double? anchorY,
        CancellationToken ct)
    {
        using var targetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        targetCts.CancelAfter(TimeSpan.FromMinutes(maxMinutes));
        var token = targetCts.Token;

        var anchorPoint = anchorX.HasValue && anchorY.HasValue ? new Point2d(anchorX.Value, anchorY.Value) : (Point2d?)null;
        var targetPoint = new Point2d(target.X, target.Y);
        List<Point2d> markerStops;
        if (anchorPoint.HasValue)
        {
            var route = TeyvatRoadAStarPlanner.PlanRoute(anchorPoint.Value, targetPoint, maxLegMeters: 110.0);
            markerStops = BuildMarkerApproachStops(route.Waypoints, anchorPoint, target, finalOffsetMeters: 58.0);
            TaskControl.Logger.LogInformation(
                "自动开图 A* 规划（黑雾模式）：直线 {Direct:0}m，路径 {Len:0}m，停靠 {Stops} 段，复用实测路网 {Highway} 点，地形代价图={Terrain}",
                route.DirectDistanceMeters, route.RouteLengthMeters, markerStops.Count, route.HighwayPointCount, route.UsedTerrainCostmap);
        }
        else
        {
            markerStops = [ComputeMarkerOffsetPoint(target.X, target.Y, null, null, 58.0)];
        }

        try
        {
            using (var mainCheck = _runtime.CaptureToRectArea())
            {
                if (!GameObserver.IsPlayableMainUi(mainCheck))
                {
                    await new ReturnMainUiTask(_runtime).Start(token).ConfigureAwait(false);
                }
            }

            var tp = new TpTask(_runtime, _navConfig, token);
            var nav = new MapMarkerNavigation(_runtime, tp);
            var triggeredInteractEarly = false;
            Point2d? prevStop = anchorPoint;
            Point2d lastReachedStop = markerStops[^1];

            for (var i = 0; i < markerStops.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var isFinalHop = i == markerStops.Count - 1;
                var stopPoint = markerStops[i];
                var hopDist = prevStop.HasValue
                    ? Math.Sqrt((stopPoint.X - prevStop.Value.X) * (stopPoint.X - prevStop.Value.X)
                                + (stopPoint.Y - prevStop.Value.Y) * (stopPoint.Y - prevStop.Value.Y))
                    : 0;
                var leg = new MarkerMovement(MoveModeEnum.Dash.Code, isFinalHop, hopDist, MapTypes.Teyvat)
                {
                    PreferWideZoom = true
                };

                long? climbStartTick = null;
                Action<ImageRegion> onFrame = frame =>
                {
                    if (Bv.IsInRevivePrompt(frame))
                    {
                        throw new HandledException("marker_revive_prompt");
                    }

                    if (Bv.IsInTalkUi(frame))
                    {
                        throw new HandledException("marker_f_prompt");
                    }

                    // 末段停靠点距神像约 58m，途中出现的 F 提示多为路边花草/宝箱（由后台 AutoPick 处理），
                    // 神像交互统一交给到达后的 CloseInToTargetByCompassAsync 精准触发。
                    if (!Bv.IsInMainUi(frame))
                    {
                        climbStartTick = null;
                        return;
                    }

                    var motion = Bv.GetMotionStatus(frame);
                    if (motion == MotionStatus.Climb)
                    {
                        var nowTick = Environment.TickCount64;
                        climbStartTick ??= nowTick;
                        if (nowTick - climbStartTick.Value >= 8000)
                        {
                            throw new HandledException("marker_climb_stuck");
                        }
                    }
                    else
                    {
                        climbStartTick = null;
                    }
                };

                var hopReached = false;
                var hopCompletedWithStop = false;
                var activeDestination = stopPoint;
                double[] retryAngles = isFinalHop ? [0, 45, -45] : [0, 90, -90];
                Exception? lastNavEx = null;

                for (var retryIdx = 0; retryIdx < retryAngles.Length; retryIdx++)
                {
                    if (retryIdx > 0)
                    {
                        if (isFinalHop)
                        {
                            activeDestination = ComputeRotatedOffsetPoint(
                                target.X, target.Y, prevStop?.X, prevStop?.Y, 64.0, retryAngles[retryIdx]);
                        }
                        else
                        {
                            // 中继点改用相对于前进方向的横向垂线偏移，绝不向 prevStop 回退以免再次触发 TooClose
                            activeDestination = ComputeRotatedOffsetPoint(
                                stopPoint.X, stopPoint.Y, prevStop?.X, prevStop?.Y, 48.0, retryAngles[retryIdx]);
                        }

                        var retryDist = prevStop.HasValue
                            ? Math.Sqrt((activeDestination.X - prevStop.Value.X) * (activeDestination.X - prevStop.Value.X)
                                        + (activeDestination.Y - prevStop.Value.Y) * (activeDestination.Y - prevStop.Value.Y))
                            : 0;
                        leg = leg with { WorldLength = retryDist };
                        TaskControl.Logger.LogInformation(
                            "自动开图：「{Name}」第 {Hop}/{Total} 段标点受遮挡/过近，旋转 {Angle:+0;-0}° 改标 ({Ox:0.#}, {Oy:0.#}) 重试",
                            target.Name, i + 1, markerStops.Count, retryAngles[retryIdx], activeDestination.X, activeDestination.Y);
                        await CloseBigMapBestEffortAsync(token).ConfigureAwait(false);
                    }

                    climbStartTick = null;
                    try
                    {
                        await nav.MoveAsync(leg, activeDestination, token, onFrame).ConfigureAwait(false);
                        hopReached = true;
                        hopCompletedWithStop = true;
                        lastReachedStop = activeDestination;
                        break;
                    }
                    catch (HandledException hex) when (hex.Message == "marker_f_prompt")
                    {
                        triggeredInteractEarly = true;
                        hopReached = true;
                        lastReachedStop = activeDestination;
                        break;
                    }
                    catch (HandledException hex) when (hex.Message == "marker_revive_prompt")
                    {
                        return new SmartToolResult(false, "character_dead", "角色坠落或阵亡（检测到复活提示），中止本次标记导航");
                    }
                    catch (HandledException hex) when (hex.Message == "marker_climb_stuck")
                    {
                        return new SmartToolResult(false, "climb_stuck", "标记导航持续攀爬岩壁超过 8 秒，主动中止防坠落");
                    }
                    catch (InvalidOperationException ex) when (ex.Message.Contains("遮挡", StringComparison.Ordinal)
                                                               || ex.Message.Contains("无法追踪", StringComparison.Ordinal)
                                                               || ex.Message.Contains("过近", StringComparison.Ordinal))
                    {
                        if (!isFinalHop && ex.Message.Contains("过近", StringComparison.Ordinal))
                        {
                            TaskControl.Logger.LogInformation(
                                "自动开图：「{Name}」第 {Hop}/{Total} 中继点距当前位置已足够近，直接跳过进入下一段",
                                target.Name, i + 1, markerStops.Count);
                            hopReached = true;
                            lastReachedStop = stopPoint;
                            break;
                        }

                        lastNavEx = ex;
                    }
                }

                if (!hopReached)
                {
                    await CloseBigMapBestEffortAsync(token).ConfigureAwait(false);
                    return new SmartToolResult(false, "marker_nav_failed",
                        $"标记导航第 {i + 1}/{markerStops.Count} 段失败：{lastNavEx?.Message ?? "未知原因"}");
                }

                if (hopCompletedWithStop)
                {
                    try
                    {
                        await nav.StopTrackingAsync(leg, activeDestination, token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        TaskControl.Logger.LogDebug(ex, "自动开图：第 {Hop} 段到达后停追未完成，继续推进", i + 1);
                    }
                }

                if (triggeredInteractEarly)
                {
                    break;
                }

                prevStop = activeDestination;
            }

            // 抵达安全偏移停靠点且尚未见到 F 提示时，执行最后 ~58m 本地 10Hz 罗盘闭环贴近
            if (!triggeredInteractEarly)
            {
                var closeInRes = await CloseInToTargetByCompassAsync(lastReachedStop, targetPoint, session, token)
                    .ConfigureAwait(false);
                if (closeInRes == "dead")
                {
                    return new SmartToolResult(false, "character_dead", "最后贴近阶段角色坠落或阵亡，中止当前点位");
                }

                if (closeInRes == "climb_stuck")
                {
                    return new SmartToolResult(false, "climb_stuck", "最后贴近阶段持续攀爬岩壁超过 4 秒，主动中止防坠落");
                }
            }

            return await InteractAndVerifyTargetAsync(tp, target, session, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && targetCts.IsCancellationRequested)
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
            await CloseBigMapBestEffortAsync(closeCts.Token).ConfigureAwait(false);
            return new SmartToolResult(false, "target_timeout", $"达到单点最大运行时间 {maxMinutes} 分钟，安全跳过");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(TimeSpan.FromSeconds(2));
            await CloseBigMapBestEffortAsync(closeCts.Token).ConfigureAwait(false);
            return new SmartToolResult(false, "marker_nav_failed", $"标记导航失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 规范化小地图 ROI（4 通道 BGRA 转 3 通道 BGR，并缩放到 212×212），再读取镜头朝向与置信度。
    /// </summary>
    internal static (float Angle, float Confidence) ObserveMiniMapCamera(Mat miniRoi, MiniMapPreprocessor camera)
    {
        ArgumentNullException.ThrowIfNull(miniRoi);
        ArgumentNullException.ThrowIfNull(camera);

        using var bgr = new Mat();
        if (miniRoi.Channels() == 4)
        {
            Cv2.CvtColor(miniRoi, bgr, ColorConversionCodes.BGRA2BGR);
        }

        var source = bgr.Empty() ? miniRoi : bgr;
        if (source.Cols == 212 && source.Rows == 212)
        {
            return camera.PredictRotationWithConfidence(source);
        }

        using var normalized = new Mat();
        Cv2.Resize(source, normalized, new Size(212, 212));
        return camera.PredictRotationWithConfidence(normalized);
    }

    private async Task<string> CloseInToTargetByCompassAsync(
        Point2d fromPoint,
        Point2d targetPoint,
        SmartSkillSession session,
        CancellationToken ct)
    {
        using var camera = new MiniMapPreprocessor();
        var deadline = DateTime.UtcNow.AddSeconds(12);
        var targetCoord = new MapCoordinate(targetPoint.X, targetPoint.Y, nameof(MapTypes.Teyvat));
        var fallbackCoord = new MapCoordinate(fromPoint.X, fromPoint.Y, nameof(MapTypes.Teyvat));
        var wDown = false;
        var shiftDown = false;
        long? climbStartTick = null;

        try
        {
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                float? cameraAngle = null;
                MapCoordinate? playerPos = null;
                using (var frame = _runtime.CaptureToRectArea())
                {
                    if (Bv.IsInRevivePrompt(frame))
                    {
                        return "dead";
                    }

                    if (Bv.IsInTalkUi(frame) || Bv.FindF(frame))
                    {
                        return "f_prompt";
                    }

                    if (!Bv.IsInMainUi(frame))
                    {
                        ReleaseMovementKeys(ref wDown, ref shiftDown);
                        climbStartTick = null;
                        await _runtime.Delay(120, ct).ConfigureAwait(false);
                        continue;
                    }

                    var motion = Bv.GetMotionStatus(frame);
                    if (motion == MotionStatus.Climb)
                    {
                        climbStartTick ??= Environment.TickCount64;
                        if (Environment.TickCount64 - climbStartTick.Value >= 4000)
                        {
                            return "climb_stuck";
                        }
                    }
                    else
                    {
                        climbStartTick = null;
                    }

                    using var mini = new Mat(frame.SrcMat, MapAssets.Get(frame).MimiMapRect);
                    var (angle, confidence) = ObserveMiniMapCamera(mini, camera);
                    if (confidence >= 0.15f && float.IsFinite(angle))
                    {
                        cameraAngle = angle;
                    }
                }

                var live = session.PerceptionBus?.Latest;
                if (live != null && live.IsPlayerPositionFresh(TimeSpan.FromSeconds(2))
                    && live.PlayerPosition != null
                    && string.Equals(live.PlayerPosition.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
                {
                    playerPos = live.PlayerPosition;
                }

                var origin = playerPos ?? fallbackCoord;
                var turnDeg = WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(origin, targetCoord, cameraAngle);
                if (turnDeg is { } deg)
                {
                    var mouseDx = WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(deg, _runtime.SystemInfo.DpiScale);
                    if (mouseDx != 0)
                    {
                        _runtime.Input.Foreground.Mouse.MoveMouseBy(mouseDx, 0);
                    }

                    if (Math.Abs(deg) > 28.0)
                    {
                        ReleaseMovementKeys(ref wDown, ref shiftDown);
                        await _runtime.Delay(100, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!wDown)
                {
                    _runtime.Input.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                    wDown = true;
                }

                var dx = targetPoint.X - origin.X;
                var dy = targetPoint.Y - origin.Y;
                var dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist > 22.0 && !shiftDown)
                {
                    _runtime.Input.Foreground.Keyboard.KeyDown(User32.VK.VK_LSHIFT);
                    shiftDown = true;
                }
                else if (dist <= 22.0 && shiftDown)
                {
                    _runtime.Input.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                    shiftDown = false;
                }

                await _runtime.Delay(100, ct).ConfigureAwait(false);
            }

            return "timeout";
        }
        finally
        {
            ReleaseMovementKeys(ref wDown, ref shiftDown);
        }
    }

    private async Task<SmartToolResult> TryUnlockByAStarWalkAsync(
        MapUnlockTarget target,
        SmartSkillSession session,
        LivePerceptionBus perceptionBus,
        bool openChestsAlongWay,
        int maxMinutes,
        CancellationToken ct)
    {
        MapCoordinate? playerPos = null;
        if (perceptionBus.Latest.IsPlayerPositionFresh(TimeSpan.FromSeconds(2)) && perceptionBus.Latest.PlayerPosition != null)
        {
            playerPos = perceptionBus.Latest.PlayerPosition;
        }
        else
        {
            try
            {
                using var cap = _runtime.CaptureToRectArea();
                playerPos = GameObserver.TryLocatePlayer(cap, _config);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TaskControl.Logger.LogDebug(ex, "自动开图：A* 前置读取当前位置失败");
            }
        }

        if (playerPos == null || !string.Equals(playerPos.MapName, nameof(MapTypes.Teyvat), StringComparison.OrdinalIgnoreCase))
        {
            return new SmartToolResult(false, "no_position", "无法读取当前位置，无法启动 A* 导航");
        }

        var directDist = Math.Sqrt((target.X - playerPos.X) * (target.X - playerPos.X)
                                   + (target.Y - playerPos.Y) * (target.Y - playerPos.Y));
        if (directDist > 1800.0)
        {
            return new SmartToolResult(false, "too_far", $"距目标 {directDist:0}m 超出 A* 徒步上限");
        }

        var route = TeyvatRoadAStarPlanner.PlanRoute(
            new Point2d(playerPos.X, playerPos.Y),
            new Point2d(target.X, target.Y),
            maxLegMeters: 60.0);
        TaskControl.Logger.LogInformation(
            "自动开图 A* 规划（已开图 0-LLM 模式）：直线 {Direct:0}m，路径 {Len:0}m，路点 {Stops} 个，复用实测路网 {Highway} 点，地形代价图={Terrain}",
            route.DirectDistanceMeters, route.RouteLengthMeters, route.Waypoints.Count, route.HighwayPointCount, route.UsedTerrainCostmap);

        using var targetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        targetCts.CancelAfter(TimeSpan.FromMinutes(maxMinutes));
        var token = targetCts.Token;

        var walkSkill = new WalkToCoordinateSkill();
        var fightSkill = new AutoFightSkill();
        var dialogueSkill = new AutoDialogueSkill();
        var tp = new TpTask(_runtime, _navConfig, token);

        try
        {
            for (var i = 0; i < route.Waypoints.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var wp = route.Waypoints[i];
                var isFinalLeg = i == route.Waypoints.Count - 1;
                session.ObjectiveWorldPosition = new MapCoordinate(wp.X, wp.Y, nameof(MapTypes.Teyvat));

                var reachedLeg = false;
                var noProgressRounds = 0;
                for (var round = 0; round < 5; round++)
                {
                    token.ThrowIfCancellationRequested();
                    var revive = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(_runtime, _config, session, token)
                        .ConfigureAwait(false);
                    if (revive != null && !revive.Success)
                    {
                        return new SmartToolResult(false, "character_dead", revive.Message);
                    }

                    // 仅末段且实时距离已逼近目标 24m 内才启用 stop_on_f，避免被途中路边花草/宝箱打断
                    var curBeforeWalk = perceptionBus.Latest.IsPlayerPositionFresh(TimeSpan.FromSeconds(2))
                        ? perceptionBus.Latest.PlayerPosition
                        : null;
                    var distBeforeWalk = curBeforeWalk != null
                        ? Math.Sqrt((target.X - curBeforeWalk.X) * (target.X - curBeforeWalk.X)
                                    + (target.Y - curBeforeWalk.Y) * (target.Y - curBeforeWalk.Y))
                        : double.MaxValue;
                    var shouldStopOnF = isFinalLeg && distBeforeWalk <= 24.0;

                    var res = await walkSkill.ExecuteAsync(
                        _runtime,
                        _config,
                        session,
                        new JObject
                        {
                            ["seconds"] = 10,
                            ["sprint"] = true,
                            ["stop_on_f"] = shouldStopOnF,
                            ["stop_on_enemy"] = true
                        },
                        token).ConfigureAwait(false);

                    if (res.Code == "in_talk_ui")
                    {
                        await dialogueSkill.ExecuteAsync(_runtime, _config, session, new JObject { ["seconds"] = 25 }, token)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (res.Code == "enemy_nearby")
                    {
                        if (openChestsAlongWay)
                        {
                            await fightSkill.ExecuteAsync(_runtime, _config, session, new JObject(), token)
                                .ConfigureAwait(false);
                            continue;
                        }

                        return new SmartToolResult(false, "enemy_nearby", res.Message);
                    }

                    if (res.Code == "f_prompt")
                    {
                        var curPos = perceptionBus.Latest.IsPlayerPositionFresh(TimeSpan.FromSeconds(2))
                            ? perceptionBus.Latest.PlayerPosition
                            : null;
                        var distToTarget = curPos != null
                            ? Math.Sqrt((target.X - curPos.X) * (target.X - curPos.X) + (target.Y - curPos.Y) * (target.Y - curPos.Y))
                            : double.MaxValue;
                        if (distToTarget <= 24.0)
                        {
                            return await InteractAndVerifyTargetAsync(tp, target, session, token).ConfigureAwait(false);
                        }

                        if (openChestsAlongWay)
                        {
                            await new InteractSkill()
                                .ExecuteAsync(_runtime, _config, session, new JObject(), token)
                                .ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (res.Code == "arrived")
                    {
                        reachedLeg = true;
                        break;
                    }

                    if (res.Code == "progressed")
                    {
                        noProgressRounds = 0;
                        continue;
                    }

                    if (res.Code == "timeout")
                    {
                        noProgressRounds++;
                        if (noProgressRounds >= 2)
                        {
                            break;
                        }

                        continue;
                    }

                    if (res.Code == "terrain_blocked" || res.Code == "no_position")
                    {
                        return new SmartToolResult(false, res.Code, res.Message);
                    }
                }

                if (!reachedLeg && !isFinalLeg)
                {
                    return new SmartToolResult(false, "leg_timeout", $"A* 第 {i + 1}/{route.Waypoints.Count} 段连续推进未抵达");
                }
            }

            return await InteractAndVerifyTargetAsync(tp, target, session, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && targetCts.IsCancellationRequested)
        {
            return new SmartToolResult(false, "target_timeout", $"达到单点最大运行时间 {maxMinutes} 分钟，安全跳过");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return new SmartToolResult(false, "astar_walk_failed", $"A* 分段移动异常：{ex.Message}");
        }
    }

    private async Task<SmartToolResult> InteractAndVerifyTargetAsync(
        TpTask tp,
        MapUnlockTarget target,
        SmartSkillSession session,
        CancellationToken token)
    {
        var sawInteract = false;
        for (var step = 0; step < 8; step++)
        {
            token.ThrowIfCancellationRequested();
            using (var frame = _runtime.CaptureToRectArea())
            {
                if (Bv.IsInTalkUi(frame))
                {
                    sawInteract = true;
                    break;
                }

                if (Bv.FindF(frame))
                {
                    var interact = await new InteractSkill()
                        .ExecuteAsync(_runtime, _config, session, new JObject(), token).ConfigureAwait(false);
                    sawInteract = interact.Success;
                    break;
                }
            }

            _runtime.Input.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
            try
            {
                await _runtime.Delay(320, token).ConfigureAwait(false);
            }
            finally
            {
                _runtime.Input.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            }

            await _runtime.Delay(160, token).ConfigureAwait(false);
        }

        if (!sawInteract)
        {
            await CloseBigMapBestEffortAsync(token).ConfigureAwait(false);
            return new SmartToolResult(false, "no_f_prompt", "导航到达后未出现 F 交互提示，跳过以免误记完成");
        }

        await _runtime.Delay(1200, token).ConfigureAwait(false);
        var settled = false;
        var nonUiStreak = 0;
        var deadline = DateTime.UtcNow.AddSeconds(35);
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            using (var frame = _runtime.CaptureToRectArea())
            {
                if (GameObserver.IsPlayableMainUi(frame))
                {
                    settled = true;
                    break;
                }

                if (Bv.IsInTalkUi(frame))
                {
                    await new AutoDialogueSkill()
                        .ExecuteAsync(_runtime, _config, session, new JObject { ["seconds"] = 20 }, token)
                        .ConfigureAwait(false);
                    continue;
                }
            }

            nonUiStreak++;
            if (nonUiStreak >= 6 && nonUiStreak % 4 == 0)
            {
                _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            }

            await _runtime.Delay(700, token).ConfigureAwait(false);
        }

        if (!settled)
        {
            await CloseBigMapBestEffortAsync(token).ConfigureAwait(false);
            return new SmartToolResult(false, "post_ui_stuck", "点亮交互后 35 秒内未回到可操作主界面，暂不记为成功");
        }

        var verified = await VerifyTargetLitOnBigMapAsync(tp, target, token).ConfigureAwait(false);
        return verified
            ? new SmartToolResult(true, "unlocked_verified", $"已点亮并在地图上确认「{target.Name}」(ID={target.Id}) 图标状态")
            : new SmartToolResult(false, "verify_not_confirmed", "地图上未能确认该神像/锚点已解锁（未写入完成记录）");
    }

    private void ReleaseMovementKeys(ref bool wDown, ref bool shiftDown)
    {
        if (shiftDown)
        {
            try { _runtime.Input.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT); }
            catch (Exception ex) { TaskControl.Logger.LogDebug(ex, "自动开图：释放 Shift 键失败"); }
            shiftDown = false;
        }

        if (wDown)
        {
            try { _runtime.Input.Foreground.Keyboard.KeyUp(User32.VK.VK_W); }
            catch (Exception ex) { TaskControl.Logger.LogDebug(ex, "自动开图：释放 W 键失败"); }
            wDown = false;
        }
    }

    private async Task<bool> VerifyTargetLitOnBigMapAsync(TpTask tp, MapUnlockTarget target, CancellationToken ct)
    {
        _runtime.Input.Foreground.SimulateAction(GIActions.OpenMap);
        await _runtime.Delay(900, ct).ConfigureAwait(false);

        async Task<bool?> TryCurrentViewAsync()
        {
            for (var zr = 0; zr < 2; zr++)
            {
                ct.ThrowIfCancellationRequested();
                using var mapCapture = _runtime.CaptureToRectArea();
                if (!Bv.IsInBigMapUi(mapCapture))
                {
                    return null;
                }

                var pos = new BigMapPositioning(_landmarkTpConfig, TaskControl.Logger);
                if (pos.CheckMap(mapCapture, out var z) && z is double zoomVal)
                {
                    var grid = pos.GetGrid(mapCapture.CacheGreyMat, nameof(MapTypes.Teyvat), zoomVal);
                    if (grid != null)
                    {
                        var px = grid.OffsetX - grid.PixelsPerUnit * target.X;
                        var py = grid.OffsetY - grid.PixelsPerUnit * target.Y;
                        if (px >= 80 && px <= mapCapture.Width - 260 && py >= 160 && py <= mapCapture.Height - 120)
                        {
                            var hasBlue = HasBlueCoreAt(mapCapture.SrcMat, px, py);
                            TaskControl.Logger.LogInformation("自动开图：点亮校验「{Name}」(ID={Id}) 网格RMS={Rms:0.00}px，像素({Px:0.#},{Py:0.#})，含蓝芯={Blue}",
                                target.Name, target.Id, grid.ErrorPx, px, py, hasBlue);
                            return hasBlue;
                        }
                    }
                }

                if (zr == 0)
                {
                    _runtime.GameRegionMove((rect, _) => (rect.Width / 2.0, rect.Height / 2.0));
                    for (var notch = 0; notch < 4; notch++)
                    {
                        ct.ThrowIfCancellationRequested();
                        _runtime.Input.Foreground.Mouse.VerticalScroll(-1);
                        await _runtime.Delay(60, ct).ConfigureAwait(false);
                    }

                    await _runtime.Delay(400, ct).ConfigureAwait(false);
                }
            }

            return null;
        }

        var result = await TryCurrentViewAsync().ConfigureAwait(false);
        if (result == null)
        {
            try
            {
                await tp.MoveMapToMarker(target.X, target.Y, nameof(MapTypes.Teyvat), 4.0).ConfigureAwait(false);
                await _runtime.Delay(500, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogDebug(ex, "自动开图：校验前拖图到目标位置失败");
            }

            result = await TryCurrentViewAsync().ConfigureAwait(false);
        }

        if (result == null && !string.IsNullOrWhiteSpace(target.Country))
        {
            try
            {
                await tp.SwitchArea(target.Country).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogDebug(ex, "自动开图：校验回退切区失败");
            }

            result = await TryCurrentViewAsync().ConfigureAwait(false);
        }

        await CloseBigMapBestEffortAsync(ct).ConfigureAwait(false);
        return result == true;
    }

    internal static bool HasBlueCoreAt(Mat bgr, double px, double py)
    {
        var rect = new Rect((int)Math.Round(px) - 16, (int)Math.Round(py) - 16, 32, 32)
            .Intersect(new Rect(0, 0, bgr.Cols, bgr.Rows));
        if (rect.Width < 16 || rect.Height < 16)
        {
            return false;
        }

        using var roi = new Mat(bgr, rect);
        using var hsv = roi.CvtColor(ColorConversionCodes.BGR2HSV);
        using var blueMask = new Mat();
        Cv2.InRange(hsv, new Scalar(90, 90, 140), new Scalar(120, 255, 255), blueMask);
        var ratio = Cv2.CountNonZero(blueMask) / (double)(rect.Width * rect.Height);
        return ratio >= 0.04;
    }

    private async Task CloseBigMapBestEffortAsync(CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < 2; i++)
            {
                bool openMap;
                using (var frame = _runtime.CaptureToRectArea())
                {
                    openMap = Bv.IsInBigMapUi(frame);
                }

                if (!openMap)
                {
                    break;
                }

                _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await _runtime.Delay(500, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogDebug(ex, "自动开图：关闭大地图兜底异常");
        }
    }
}
