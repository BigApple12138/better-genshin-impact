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
using Newtonsoft.Json.Linq;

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
    public int MaxSteps { get; set; } = 200;

    /// <summary>
    /// 本次运行允许的最长分钟数（0 表示不限）。
    /// </summary>
    public int MaxMinutes { get; set; } = 120;

    /// <summary>
    /// 一章/一幕完成后是否自动按 J 切换下一章继续全托管推进（留 null 沿用全局配置）。
    /// </summary>
    public bool? ContinueNextChapter { get; set; }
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

        var continueNextChapter = param?.ContinueNextChapter ?? smartConfig.ContinueNextStoryChapter;
        var goal = string.IsNullOrWhiteSpace(param?.GoalHint)
            ? (continueNextChapter
                ? "全托管连续推进主线/世界任务：当前章完成后自动按 J 切换并继续推进下一章/下一幕，直到无可推进章节"
                : "全托管推进当前左侧追踪的魔神/传说/世界任务（自动跑图、调时间、过场等待、对话与战斗）")
            : param.GoalHint.Trim();
        var maxSteps = Math.Clamp(param?.MaxSteps ?? 200, 10, 400);
        var maxMinutes = Math.Max(0, param?.MaxMinutes ?? 120);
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
            var systemPrompt = SmartStoryPrompt.BuildSystemPrompt(skills.Values, registry, smartConfig.EnableHumanTakeover, continueNextChapter);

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
            var consecutiveCutsceneWaits = 0;
            var consecutiveDialogueReflexes = 0;
            var consecutiveInteractReflexes = 0;
            string? lastReflexAdjustedKey = null;
            string? lastExecutedTool = null;
            string? lastExecutedKey = null;
            var recentActions = new List<string>();
            var lastTier = SmartModelTier.Planner;
            var fastBreaker = new SmartFastModelCircuitBreaker();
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

                    // 调 LLM 前 0-LLM 前台守卫：窗口失焦时静默等待，超时仍失焦则通知接管或安全暂停，杜绝空烧额度
                    var pauseDecision = await SmartForegroundGuard.EnsureOperableOrPauseDecisionAsync(
                        _runtime, profile, takeoverHub, step + 1, goal, TaskControl.Logger, token).ConfigureAwait(false);
                    if (pauseDecision != null)
                    {
                        return (pauseDecision, "[FOREGROUND_GUARD] " + pauseDecision.Reason, null);
                    }

                    // 观察当前游戏状态、解析阶段语义并检测左侧追踪阶段是否推进
                    GameObservation? obs = null;
                    var stageProgressed = false;
                    StoryStageAnalysis stageAnalysis = new(StoryStageKind.Unknown, null, null, null, string.Empty);
                    try
                    {
                        obs = observer.Observe(skillSession, lastToolResult, step, llmCalls, startedAt, token);
                        var currentText = obs.Tracker?.Text?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(currentText))
                        {
                            // 仅在主界面下比较并更新阶段文本，避免大地图/菜单 OCR 碎片误报阶段推进
                            if (obs.UiState == SmartUiState.MainUi)
                            {
                                var normalizedObjective = SmartAgentLoop.NormalizeTrackerObjective(currentText);
                                if (!string.IsNullOrEmpty(normalizedObjective))
                                {
                                    if (!string.IsNullOrEmpty(skillSession.ActiveStoryObjective)
                                        && !string.Equals(skillSession.ActiveStoryObjective, normalizedObjective, StringComparison.Ordinal))
                                    {
                                        stageProgressed = true;
                                        // 真实进入新阶段/新章节时仅清空目标坐标与旧候选点，保留全局未激活锚点黑名单 FailedTeleportIds
                                        skillSession.ObjectiveWorldPosition = null;
                                        skillSession.CandidateTeleports.Clear();
                                        skillSession.LastTeleportId = null;
                                    }

                                    skillSession.ActiveStoryObjective = normalizedObjective;
                                }
                            }

                            stageAnalysis = StoryStageAnalyzer.Analyze(currentText);
                        }
                    }
                    catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                    {
                        TaskControl.Logger.LogDebug(ex, "智能主线：单步观察失败，继续以截图决策");
                    }

                    // 仅在界面状态离开对应状态时重置连续快反射计数器，避免让出给 LLM 后下一步立刻归零造成假上限
                    if (obs?.UiState != SmartUiState.Unknown)
                    {
                        consecutiveCutsceneWaits = 0;
                    }
                    if (obs?.UiState != SmartUiState.Talk)
                    {
                        consecutiveDialogueReflexes = 0;
                    }
                    if (stageProgressed)
                    {
                        consecutiveInteractReflexes = 0;
                    }

                    // 确定性快反射：对话/过场黑屏/调时间/近距对话 F 提示直接执行，省掉冗余 LLM 调用与延迟
                    if (TryBuildReflexDecision(
                            obs,
                            stageAnalysis,
                            lastReflexAdjustedKey,
                            lastToolResult is { Success: false },
                            consecutiveCutsceneWaits,
                            out var reflexDecision,
                            out var reflexReason,
                            consecutiveDialogueReflexes,
                            consecutiveInteractReflexes,
                            lastExecutedTool,
                            lastExecutedKey)
                        && reflexDecision != null)
                    {
                        if (string.Equals(reflexDecision.Tool, "wait", StringComparison.Ordinal))
                        {
                            consecutiveCutsceneWaits++;
                        }
                        else if (string.Equals(reflexDecision.Tool, "auto_dialogue", StringComparison.Ordinal))
                        {
                            consecutiveDialogueReflexes++;
                        }
                        else if (string.Equals(reflexDecision.Tool, "interact", StringComparison.Ordinal))
                        {
                            consecutiveInteractReflexes++;
                        }
                        else if (string.Equals(reflexDecision.Tool, "set_game_time", StringComparison.Ordinal))
                        {
                            lastReflexAdjustedKey = NormalizeTimeReflexKey(obs?.Tracker?.Text);
                        }

                        lastTier = SmartModelTier.Planner;
                        plannerSession.RecordSystemEvent($"第 {step + 1} 步（快反射 0 LLM）{reflexDecision.Tool}({reflexDecision.Args})：{reflexReason}");
                        TaskControl.Logger.LogInformation("智能主线：命中快反射 {Tool}（{Reason}）", reflexDecision.Tool, reflexReason);
                        return (reflexDecision, $"[REFLEX] {reflexReason}", null);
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
                        .AppendLine(SmartStoryPrompt.FormatObservationSummary(obs, stageProgressed, skillSession.ActivePlaybookSummary, stageAnalysis));

                    SmartLlmResult llmResult;
                    SmartDecision? decision = null;
                    if (tier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting && !fastBreaker.IsOpen)
                    {
                        // 单独拼接快模型 prompt，避免兜底时把轨迹段重复写入强模型长会话历史
                        var fastPromptBuilder = new StringBuilder(enrichedPrompt.ToString());
                        if (recentActions.Count > 0)
                        {
                            fastPromptBuilder.AppendLine("【最近执行轨迹】");
                            var startIdx = Math.Max(0, recentActions.Count - 4);
                            for (var i = startIdx; i < recentActions.Count; i++)
                            {
                                fastPromptBuilder.Append("- ").AppendLine(recentActions[i]);
                            }
                        }

                        var fastModel = SmartLlmClient.ResolveModelName(_config, SmartModelTier.FastExecutor);
                        llmCalls++;
                        llmResult = await SmartLlmClient.AskAsync(
                            _config, fastModel, systemPrompt, fastPromptBuilder.ToString(), jpeg, timeout, TaskControl.Logger, token)
                            .ConfigureAwait(false);
                        if (llmResult.Error == null)
                        {
                            decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                        }

                        if (decision != null)
                        {
                            fastBreaker.RecordSuccess();
                        }
                        else
                        {
                            // 快模型失败或输出非法 JSON 时记录熔断，并立刻升级强规划模型兜底
                            var failureReason = llmResult.Error ?? "parse_failed";
                            if (fastBreaker.RecordFailure(failureReason))
                            {
                                TaskControl.Logger.LogWarning(
                                    "智能主线：快模型「{Model}」触发本轮熔断，后续步骤自动切换为强规划模型：{Reason}",
                                    fastModel,
                                    fastBreaker.OpenReason);
                            }
                            else
                            {
                                TaskControl.Logger.LogInformation(
                                    "智能主线：快模型本轮未产出有效决策（{Error}），升级强模型兜底",
                                    failureReason);
                            }

                            lastTier = SmartModelTier.Planner;
                            llmCalls++;
                            llmResult = await plannerSession.AskAsync(enrichedPrompt.ToString(), jpeg, timeout, token)
                                .ConfigureAwait(false);
                            if (llmResult.Error == null)
                            {
                                decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                            }
                        }
                    }
                    else
                    {
                        lastTier = SmartModelTier.Planner;
                        llmCalls++;
                        llmResult = await plannerSession.AskAsync(enrichedPrompt.ToString(), jpeg, timeout, token)
                            .ConfigureAwait(false);
                        if (llmResult.Error == null)
                        {
                            decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                        }
                    }

                    if (llmResult.Error != null)
                    {
                        return (null, llmResult.Reply, llmResult.Error);
                    }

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
                    lastExecutedTool = decision.Tool;
                    lastExecutedKey = string.Equals(decision.Tool, "press_key", StringComparison.Ordinal)
                        ? SmartArgumentReader.String(decision.Args, "key")
                        : null;
                    if (!skills.TryGetValue(decision.Tool, out var skill))
                    {
                        return new SmartToolResult(false, "unknown_tool", $"未注册技能：{decision.Tool}");
                    }

                    // 除等待、查攻略与请求人工接管外，操作游戏前均先检查前台与阵亡复苏自愈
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
                    // 若 LLM 自身成功调过时间，同样标记当前阶段已调时间，避免快反射下一步重复覆盖
                    if (toolResult.Success && string.Equals(decision.Tool, "set_game_time", StringComparison.Ordinal))
                    {
                        lastReflexAdjustedKey = NormalizeTimeReflexKey(skillSession.ActiveStoryObjective);
                    }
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
            if (perceptionBus != null)
            {
                try { await perceptionBus.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { TaskControl.Logger.LogDebug(ex, "智能主线：释放感知总线异常"); }
            }
            skillSession.PerceptionBus = null;
            TryDispose(plannerSession, "LLM 会话");
            TryDispose(autoEatLease, "自动吃药租约");
            TryDispose(autoPickLease, "自动拾取租约");
            TryDispose(runLogger, "日志记录器");
        }
    }

    private static void TryDispose(IDisposable? disposable, string label)
    {
        if (disposable == null)
        {
            return;
        }

        try
        {
            disposable.Dispose();
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogDebug(ex, "智能主线：释放 {Label} 异常", label);
        }
    }

    /// <summary>
    /// 归一化调时间阶段的追踪栏文本（去除数字与空白），防止距离数值变化导致快反射反复调时间。
    /// </summary>
    internal static string NormalizeTimeReflexKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return new string(text.Where(c => !char.IsDigit(c) && !char.IsWhiteSpace(c) && c != '.' && c != '/' && c != 'm' && c != 'M').ToArray());
    }

    /// <summary>
    /// 判断上一步工具是否属于打开/操作菜单或页面类动作（此类操作后短暂 Unknown 是菜单加载，不应触发过场等待快反射）。
    /// </summary>
    internal static bool IsMenuActionTool(string? toolName, string? key)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return false;
        }

        if (toolName is "click_point" or "scroll" or "drag_point")
        {
            return true;
        }

        if (string.Equals(toolName, "press_key", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(key))
        {
            // 与 PressKeySkill 白名单对齐，避免把菜单/界面快捷键后的 Unknown 误判为过场动画
            return key.Trim().ToUpperInvariant() is "J" or "M" or "ESCAPE" or "ESC" or "V" or "T";
        }

        return false;
    }

    /// <summary>
    /// 确定性快反射决策：上步成功时直接处理高确定性的对话、过场等待、调时间与近距 NPC 对话交互，减少冗余 LLM 调用。
    /// </summary>
    internal static bool TryBuildReflexDecision(
        GameObservation? obs,
        StoryStageAnalysis stage,
        string? lastReflexAdjustedTrackerText,
        bool lastToolFailed,
        int consecutiveCutsceneWaits,
        out SmartDecision? decision,
        out string reason,
        int consecutiveDialogueReflexes = 0,
        int consecutiveInteractReflexes = 0,
        string? lastToolName = null,
        string? lastToolKey = null)
    {
        decision = null;
        reason = string.Empty;

        // 上步失败立即交回强规划 LLM 纠偏，杜绝反射死循环
        if (obs == null || lastToolFailed)
        {
            return false;
        }

        // 1. 对话界面：最多连续快反射推进 3 次
        if (obs.UiState == SmartUiState.Talk && consecutiveDialogueReflexes < 3)
        {
            var seconds = consecutiveDialogueReflexes == 0 ? 90 : 45;
            decision = new SmartDecision("auto_dialogue", new JObject { ["seconds"] = seconds }, "处于对话界面，快反射自动推进剧情");
            reason = "处于对话界面，自动推进剧情";
            return true;
        }

        // 2. 过场/黑屏转场：最多连续耐心等待 3 次（每次 20s）；上一步刚操作菜单/按键开页面时豁免，直接交回大脑看图
        if (obs.UiState == SmartUiState.Unknown
            && consecutiveCutsceneWaits < 3
            && !IsMenuActionTool(lastToolName, lastToolKey))
        {
            decision = new SmartDecision("wait", new JObject { ["wait_cutscene"] = true, ["seconds"] = 20 }, "疑似过场或黑屏转场，耐心等待恢复");
            reason = $"疑似过场或黑屏转场（第 {consecutiveCutsceneWaits + 1}/3 次）";
            return true;
        }

        // 3. 主界面显式调时间阶段（规范化判重，同一阶段只自动触发一次）
        var currentKey = NormalizeTimeReflexKey(obs.Tracker?.Text);
        var lastKey = NormalizeTimeReflexKey(lastReflexAdjustedTrackerText);
        if (obs.UiState == SmartUiState.MainUi
            && stage.Kind == StoryStageKind.AdjustTime
            && stage.TargetHour is { } hour
            && !string.IsNullOrEmpty(currentKey)
            && !string.Equals(currentKey, lastKey, StringComparison.Ordinal))
        {
            var minute = stage.TargetMinute ?? 0;
            decision = new SmartDecision(
                "set_game_time",
                new JObject { ["hour"] = hour, ["minute"] = minute, ["skip_animation"] = true },
                $"追踪要求调整时间至 {hour:00}:{minute:00}");
            reason = $"自动调整时间至 {hour:00}:{minute:00}";
            return true;
        }

        // 4. 主界面近距对话目标出现 F 提示（要求明确 NPC 名防误按路边交互物，最多连续 3 次）
        if (obs.UiState == SmartUiState.MainUi
            && obs.InteractionPromptVisible
            && stage.Kind == StoryStageKind.Talk
            && !string.IsNullOrWhiteSpace(stage.TargetName)
            && consecutiveInteractReflexes < 3
            && obs.Tracker?.DistanceMeters is <= 6.0)
        {
            var args = new JObject { ["target_name"] = stage.TargetName };
            decision = new SmartDecision("interact", args, "近距对话目标已出现 F 提示");
            reason = $"与「{stage.TargetName}」交互";
            return true;
        }

        return false;
    }
}
