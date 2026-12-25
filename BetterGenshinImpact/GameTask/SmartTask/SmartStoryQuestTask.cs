using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能主线/世界任务的运行参数。
/// </summary>
public sealed class SmartStoryQuestParam
{
    /// <summary>
    /// 可选的补充目标说明（例如“推进当前追踪的魔神任务直到本章结束”）。
    /// </summary>
    public string GoalHint { get; set; } = string.Empty;

    /// <summary>
    /// 本次运行允许的最大步数。
    /// </summary>
    public int MaxSteps { get; set; } = 120;

    /// <summary>
    /// 本次运行允许的最长分钟数（0 表示不限）。
    /// </summary>
    public int MaxMinutes { get; set; } = 60;
}

/// <summary>
/// 智能主线/世界任务全托管代理：去掉每日委托 F1 页依赖，全量复用 10Hz 感知总线、金蓝三色追踪标、
/// 多地图精准传送、罗盘与水域安全门、小地图室内防卡死、B 站离线视频路线跟跑、过场等待、
/// 自动调时间、试用/5人队战斗兜底、自动吃药/阵亡神像自愈、双模型路由与带图手机推送接管。
/// </summary>
[SoloTaskInfo(TaskId, "智能主线/世界任务",
    Description = "全托管推进当前追踪的魔神/传说/世界任务：支持金蓝标导航、自动调时间、过场等待、剧情对话、试玩战斗兜底、攻略检索、B站离线视频跟跑与人工接管推送",
    Group = "智能代理", Order = 504, WaitForMainUi = false)]
public sealed class SmartStoryQuestTask : ISoloTask<SmartStoryQuestParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "smart_story_quest";

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;

    /// <summary>
    /// 创建智能主线/世界任务。
    /// </summary>
    /// <param name="runtime">本次运行环境。</param>
    /// <param name="config">全局配置根。</param>
    public SmartStoryQuestTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// 构建智能主线/世界任务挂载的技能集合（供任务运行与单元测试复用）。
    /// </summary>
    /// <param name="registry">独立任务注册表。</param>
    /// <param name="takeoverHub">人工接管协调中心。</param>
    /// <returns>按工具名索引的技能字典。</returns>
    public static Dictionary<string, ISmartSkill> BuildStorySkills(
        SoloTaskRegistry? registry,
        SmartHumanTakeoverHub takeoverHub)
    {
        return SmartAgentToolkit.BuildSkills(
            new TeleportNearObjectiveSkill(),
            new WalkTowardObjectiveSkill(),
            new WalkToTrackedNpcSkill(),
            new ScanForTargetSkill(),
            new MoveCharacterSkill(),
            new AutoFightSkill(),
            new AttackSkill(),
            new SwitchPartySkill(),
            new SetGameTimeSkill(),
            new FetchQuestPlaybookSkill(),
            new FollowVideoRouteSkill(),
            new RunSoloTaskSkill(registry),
            new RequestHumanTakeoverSkill(takeoverHub));
    }

    /// <inheritdoc />
    public async Task<SoloTaskResult<NoData>> RunAsync(SmartStoryQuestParam param, CancellationToken ct)
    {
        var smartConfig = _config.SmartTaskConfig;
        var plannerModel = SmartLlmClient.ResolveModelName(_config, SmartModelTier.Planner);
        var configError = SmartLlmClient.ValidateConfiguration(_config, plannerModel);
        if (configError != null)
        {
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{configError}");
        }

        ct.ThrowIfCancellationRequested();

        var goal = string.IsNullOrWhiteSpace(param?.GoalHint)
            ? "全托管推进当前左侧追踪的魔神/传说/世界任务（自动跑图、调时间、过场等待、对话与战斗）"
            : param.GoalHint.Trim();
        var maxSteps = Math.Clamp(param?.MaxSteps ?? 120, 10, 300);
        var maxMinutes = Math.Max(0, param?.MaxMinutes ?? 60);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(smartConfig.LlmTimeoutSeconds, 5, 120));

        var skillSession = new SmartSkillSession
        {
            MarkerMode = QuestMarkerMode.StoryGoldAndBlue,
            UseCommissionPathMatcher = false
        };
        LivePerceptionBus? perceptionBus = null;
        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;
        SmartRunLogger? runLogger = null;
        SmartLlmSession? plannerSession = null;

        try
        {
            var registry = App.GetService<SoloTaskRegistry>();
            var takeoverHub = App.GetService<SmartHumanTakeoverHub>() ?? SmartHumanTakeoverHub.Shared;
            var skills = BuildStorySkills(registry, takeoverHub);
            var allowedTools = skills.Keys
                .Concat([SmartAgentToolkit.ToolUpdatePlan, SmartAgentRuntime.ToolFinishTask])
                .ToHashSet(StringComparer.Ordinal);
            var systemPrompt = SmartStoryPrompt.BuildSystemPrompt(skills.Values, registry, smartConfig.EnableHumanTakeover);

            perceptionBus = new LivePerceptionBus(_runtime, _config, skillSession, TaskControl.Logger);
            skillSession.PerceptionBus = perceptionBus;
            perceptionBus.Start(ct);

            try
            {
                autoPickLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoPick");
            }
            catch (Exception ex)
            {
                TaskControl.Logger.LogDebug(ex, "智能主线：启用实时自动拾取触发器失败，继续执行");
            }

            if (smartConfig.EnableAutoEatInSmartTask)
            {
                try
                {
                    autoEatLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoEat");
                }
                catch (Exception ex)
                {
                    TaskControl.Logger.LogDebug(ex, "智能主线：启用实时自动吃药触发器失败，继续执行");
                }
            }

            try
            {
                runLogger = new SmartRunLogger(Global.Absolute(Path.Combine("log", "SmartStory")));
            }
            catch (Exception ex)
            {
                TaskControl.Logger.LogWarning(ex, "智能主线：创建决策日志目录失败，本次不保存日志与截图");
            }

            var observer = new GameObserver(_runtime, _config, new TrackerReader());
            var profile = new SmartAgentProfile(
                ProfileId: TaskId,
                Goal: goal,
                SystemPrompt: systemPrompt,
                AllowedTools: allowedTools,
                MaxSteps: maxSteps,
                MaxMinutes: maxMinutes,
                MaxConsecutiveFailures: 6,
                MaxStepsWithoutProgress: 24,
                EnableDualModelRouting: smartConfig.EnableDualModelRouting && !string.IsNullOrWhiteSpace(smartConfig.FastVisionModelName),
                EnableHumanTakeover: smartConfig.EnableHumanTakeover,
                HumanTakeoverTimeoutMinutes: smartConfig.HumanTakeoverTimeoutMinutes,
                HumanTakeoverTimeoutAction: SmartTaskConfig.ResolveTakeoverTimeoutAction(smartConfig.HumanTakeoverTimeoutAction));

            var startedAt = DateTime.Now;
            var llmCalls = 0;
            var recentActions = new List<string>();
            var lastTier = SmartModelTier.Planner;
            SmartToolResult? lastToolResult = null;
            plannerSession = SmartLlmClient.CreateSession(
                _config,
                plannerModel,
                systemPrompt,
                TaskControl.Logger,
                maxHistoryTurns: 20,
                enableSemanticCompaction: true);

            Notify.Event(NotificationEvent.SmartTaskStart).Success($"智能主线启动：{goal}");
            var runtimeLoop = new SmartAgentRuntime(profile, TaskControl.Logger, takeoverHub);
            var result = await runtimeLoop.RunAsync(
                decide: async (step, prompt, tier, token) =>
                {
                    skillSession.CurrentStep = step + 1;
                    lastTier = tier;

                    // 观察当前游戏状态并检测左侧追踪阶段是否推进
                    GameObservation? obs = null;
                    var stageProgressed = false;
                    try
                    {
                        obs = observer.Observe(skillSession, lastToolResult, step, llmCalls, startedAt, token);
                        var currentText = obs.Tracker?.Text?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(currentText))
                        {
                            if (!string.IsNullOrEmpty(skillSession.ActiveStoryObjective)
                                && !string.Equals(skillSession.ActiveStoryObjective, currentText, StringComparison.Ordinal))
                            {
                                stageProgressed = true;
                            }

                            skillSession.ActiveStoryObjective = currentText;
                        }
                    }
                    catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                    {
                        TaskControl.Logger.LogDebug(ex, "智能主线：单步观察失败，继续以截图决策");
                    }

                    byte[]? jpeg = null;
                    if (smartConfig.SendScreenshots)
                    {
                        using var frame = _runtime.CaptureToRectArea();
                        jpeg = SmartScreenshot.ToJpeg(frame);
                        if (jpeg != null)
                        {
                            runLogger?.SaveScreenshot(step + 1, jpeg);
                        }
                    }

                    var enrichedPrompt = new StringBuilder(prompt)
                        .AppendLine()
                        .AppendLine(SmartStoryPrompt.FormatObservationSummary(obs, stageProgressed, skillSession.ActivePlaybookSummary));

                    SmartLlmResult llmResult;
                    if (tier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting)
                    {
                        if (recentActions.Count > 0)
                        {
                            enrichedPrompt.AppendLine("【最近执行轨迹】");
                            var startIdx = Math.Max(0, recentActions.Count - 4);
                            for (var i = startIdx; i < recentActions.Count; i++)
                            {
                                enrichedPrompt.Append("- ").AppendLine(recentActions[i]);
                            }
                        }

                        var fastModel = SmartLlmClient.ResolveModelName(_config, SmartModelTier.FastExecutor);
                        llmCalls++;
                        llmResult = await SmartLlmClient.AskAsync(
                            _config, fastModel, systemPrompt, enrichedPrompt.ToString(), jpeg, timeout, TaskControl.Logger, token)
                            .ConfigureAwait(false);
                        // 快模型失败时立刻升回强规划模型兜底
                        if (llmResult.Error != null)
                        {
                            lastTier = SmartModelTier.Planner;
                            llmCalls++;
                            llmResult = await plannerSession.AskAsync(enrichedPrompt.ToString(), jpeg, timeout, token)
                                .ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        llmCalls++;
                        llmResult = await plannerSession.AskAsync(enrichedPrompt.ToString(), jpeg, timeout, token)
                            .ConfigureAwait(false);
                    }

                    if (llmResult.Error != null)
                    {
                        return (null, llmResult.Reply, llmResult.Error);
                    }

                    var decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                    if (decision == null)
                    {
                        return (null, llmResult.Reply, "模型输出不是合法的 JSON 决策或工具名不在允许列表");
                    }

                    if (lastTier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting)
                    {
                        plannerSession.RecordSystemEvent($"第 {step + 1} 步（快模型）{decision.Tool}({decision.Args})");
                    }

                    return (decision, llmResult.Reply, null);
                },
                execute: async (decision, token) =>
                {
                    if (!skills.TryGetValue(decision.Tool, out var skill))
                    {
                        return new SmartToolResult(false, "unknown_tool", $"未注册技能：{decision.Tool}");
                    }

                    // 除等待、查攻略、接管与列视频外，操作游戏前均先检查前台与阵亡复苏自愈
                    var requiresGameInput = decision.Tool is not ("wait" or "fetch_quest_playbook" or "request_human_takeover");
                    if (requiresGameInput)
                    {
                        if (_runtime.Window.RequiresForeground && !_runtime.IsOperable())
                        {
                            try { _runtime.Window.Activate(); } catch { }
                            await Task.Delay(200, token).ConfigureAwait(false);
                            if (!_runtime.IsOperable())
                            {
                                return new SmartToolResult(false, "not_foreground", "游戏窗口不在前台，已暂缓本次操作。");
                            }
                        }

                        var revive = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(_runtime, _config, skillSession, token)
                            .ConfigureAwait(false);
                        if (revive != null)
                        {
                            lastToolResult = revive;
                            recentActions.Add($"#{skillSession.CurrentStep} revive_recover => {revive.Code}");
                            if (lastTier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting)
                            {
                                plannerSession.RecordSystemEvent($"工具结果：revive_recover => {revive.Code} {revive.Message}");
                            }

                            return revive;
                        }
                    }

                    skillSession.LastTool = decision.Tool;
                    var toolResult = await skill.ExecuteAsync(_runtime, _config, skillSession, decision.Args, token)
                        .ConfigureAwait(false);
                    lastToolResult = toolResult;
                    recentActions.Add($"#{skillSession.CurrentStep} {decision.Tool} => {(toolResult.Success ? "OK" : "FAIL")}:{toolResult.Code}");
                    if (lastTier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting)
                    {
                        plannerSession.RecordSystemEvent($"工具结果：{decision.Tool} => {(toolResult.Success ? "OK" : "FAIL")}:{toolResult.Code} {toolResult.Message}");
                    }

                    return toolResult;
                },
                log: entry => runLogger?.LogStep(entry),
                ct: ct,
                logDirectory: runLogger?.RunDirectory).ConfigureAwait(false);

            if (result.Success)
            {
                Notify.Event(NotificationEvent.SmartTaskEnd).Success($"智能主线完成：{result.Message}");
                return SoloTaskResult.Success(result.Message);
            }

            if (result.Partial)
            {
                Notify.Event(NotificationEvent.SmartTaskEnd).Success($"智能主线部分完成：{result.Message}");
                return SoloTaskResult.Partial("story_partial", $"[部分完成] {result.Message}");
            }

            Notify.Event(NotificationEvent.SmartTaskEnd).Fail($"智能主线失败：{result.Message}");
            return SoloTaskResult.Failed(
                result.TimedOut ? SoloTaskReasons.LimitReached : "story_execution_failed",
                result.Message);
        }
        finally
        {
            plannerSession?.Dispose();
            autoEatLease?.Dispose();
            autoPickLease?.Dispose();
            skillSession.PerceptionBus = null;
            if (perceptionBus != null)
            {
                await perceptionBus.DisposeAsync().ConfigureAwait(false);
            }
            runLogger?.Dispose();
        }
    }
}
