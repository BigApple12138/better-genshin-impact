using System;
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
/// 通用自然语言代理任务的运行参数。
/// </summary>
public sealed class SmartUniversalAgentParam
{
    /// <summary>
    /// 用户下发的自然语言任务目标（例如“帮我推进当前追踪的剧情任务，遇到解谜先查攻略”）。
    /// </summary>
    public string Goal { get; set; } = string.Empty;

    /// <summary>
    /// 本次运行允许执行的最大步数。
    /// </summary>
    public int MaxSteps { get; set; } = 60;

    /// <summary>
    /// 本次运行允许的最长分钟数。
    /// </summary>
    public int MaxMinutes { get; set; } = 0;
}

/// <summary>
/// AgentGI 通用自然语言代理任务：接收任意自然语言目标，使用统一的 <see cref="SmartAgentRuntime"/>，
/// 组合全部 Computer-Use 基础技能、BetterGI 原生独立任务桥接、联网攻略抓取与人工接管（HITL）闭环完成任务。
/// </summary>
[SoloTaskInfo(TaskId, "智能通用代理 (AgentGI)", Description = "输入任意自然语言目标，由 AgentGI 统一内核自动调度视觉操作、BetterGI 确定性任务与联网攻略完成", Group = "智能代理", Order = 505, WaitForMainUi = false)]
public sealed class SmartUniversalAgentTask : ISoloTask<SmartUniversalAgentParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "smart_universal_agent";

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;

    /// <summary>
    /// 创建通用自然语言代理任务。
    /// </summary>
    public SmartUniversalAgentTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <inheritdoc />
    public async Task<SoloTaskResult<NoData>> RunAsync(SmartUniversalAgentParam param, CancellationToken ct)
    {
        var goal = param?.Goal?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(goal))
        {
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, "请先在 Agent 控制台输入自然语言任务目标。");
        }

        var smartConfig = _config.SmartTaskConfig;
        var plannerModel = SmartLlmClient.ResolveModelName(_config, SmartModelTier.Planner);
        var configError = SmartLlmClient.ValidateConfiguration(_config, plannerModel);
        if (configError != null)
        {
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{configError}");
        }

        ct.ThrowIfCancellationRequested();

        var registry = App.GetService<SoloTaskRegistry>();
        var takeoverHub = App.GetService<SmartHumanTakeoverHub>() ?? SmartHumanTakeoverHub.Shared;
        var skills = SmartAgentToolkit.BuildSkills(
            new TeleportNearObjectiveSkill(),
            new WalkTowardObjectiveSkill(),
            new ScanForTargetSkill(),
            new MoveCharacterSkill(),
            new WalkToTrackedNpcSkill(),
            new AutoFightSkill(),
            new AttackSkill(),
            new SwitchPartySkill(),
            new PlayTcgDuelSkill(),
            new SetGameTimeSkill(),
            new FollowVideoRouteSkill(),
            new RunSoloTaskSkill(registry),
            new FetchQuestPlaybookSkill(),
            new RequestHumanTakeoverSkill(takeoverHub));

        var allowedTools = skills.Keys
            .Concat([SmartAgentToolkit.ToolUpdatePlan, SmartAgentRuntime.ToolFinishTask])
            .ToHashSet(StringComparer.Ordinal);

        var systemPrompt = BuildSystemPrompt(skills.Values, registry, smartConfig.EnableHumanTakeover);
        var maxSteps = Math.Clamp(param?.MaxSteps ?? 60, 5, 200);
        var maxMinutes = Math.Max(0, param?.MaxMinutes ?? 0);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(smartConfig.LlmTimeoutSeconds, 5, 120));

        SmartRunLogger? runLogger = null;
        try
        {
            runLogger = new SmartRunLogger(Global.Absolute(Path.Combine("log", "SmartAgent")));
        }
        catch (Exception ex)
        {
            TaskControl.Logger.LogWarning(ex, "AgentGI：创建决策日志目录失败，本次不保存日志与截图");
        }

        var skillSession = new SmartSkillSession
        {
            MarkerMode = QuestMarkerMode.All,
            UseCommissionPathMatcher = false
        };
        LivePerceptionBus? perceptionBus = null;
        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;

        try
        {
            perceptionBus = new LivePerceptionBus(_runtime, _config, skillSession, TaskControl.Logger);
            skillSession.PerceptionBus = perceptionBus;
            perceptionBus.Start(ct);

            try
            {
                autoPickLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoPick");
            }
            catch (Exception ex)
            {
                TaskControl.Logger.LogDebug(ex, "AgentGI：启用自动拾取触发器失败，继续执行");
            }

            if (smartConfig.EnableAutoEatInSmartTask)
            {
                try
                {
                    autoEatLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoEat");
                }
                catch (Exception ex)
                {
                    TaskControl.Logger.LogDebug(ex, "AgentGI：启用自动吃药触发器失败，继续执行");
                }
            }

            Notify.Event(NotificationEvent.SmartTaskStart).Success($"AgentGI 启动：{goal}");
            var profile = new SmartAgentProfile(
                ProfileId: TaskId,
                Goal: goal,
                SystemPrompt: systemPrompt,
                AllowedTools: allowedTools,
                MaxSteps: maxSteps,
                MaxMinutes: maxMinutes,
                MaxConsecutiveFailures: 5,
                MaxStepsWithoutProgress: 20,
                EnableDualModelRouting: smartConfig.EnableDualModelRouting && !string.IsNullOrWhiteSpace(smartConfig.FastVisionModelName),
                EnableHumanTakeover: smartConfig.EnableHumanTakeover,
                HumanTakeoverTimeoutMinutes: smartConfig.HumanTakeoverTimeoutMinutes,
                HumanTakeoverTimeoutAction: SmartTaskConfig.ResolveTakeoverTimeoutAction(smartConfig.HumanTakeoverTimeoutAction));

            var observer = new GameObserver(_runtime, _config, new TrackerReader());
            var startedAt = DateTime.Now;
            var llmCalls = 0;
            SmartToolResult? lastToolResult = null;
            var recentActions = new System.Collections.Generic.List<string>();
            var lastTier = SmartModelTier.Planner;
            var fastBreaker = new SmartFastModelCircuitBreaker();
            using var plannerSession = SmartLlmClient.CreateSession(
                _config,
                plannerModel,
                systemPrompt,
                TaskControl.Logger,
                maxHistoryTurns: 18,
                enableSemanticCompaction: true);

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

                    GameObservation? obs = null;
                    try
                    {
                        obs = observer.Observe(skillSession, lastToolResult, step, llmCalls, startedAt, token);
                    }
                    catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                    {
                        TaskControl.Logger.LogDebug(ex, "AgentGI：单步观察失败，继续以截图决策");
                    }

                    var enrichedPrompt = new StringBuilder(prompt)
                        .AppendLine()
                        .AppendLine(SmartStoryPrompt.FormatObservationSummary(obs, stageProgressed: false, skillSession.ActivePlaybookSummary));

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

                    SmartLlmResult llmResult;
                    SmartDecision? decision = null;
                    var actualTier = SmartModelTier.Planner;
                    if (tier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting && !fastBreaker.IsOpen)
                    {
                        // 单独拼接快模型 prompt，避免兜底时把轨迹段重复写入强模型长会话历史
                        var fastPromptBuilder = new StringBuilder(enrichedPrompt.ToString());
                        if (recentActions.Count > 0)
                        {
                            fastPromptBuilder.AppendLine();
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
                            _config, fastModel, systemPrompt, fastPromptBuilder.ToString(), jpeg, timeout, TaskControl.Logger, token).ConfigureAwait(false);
                        if (llmResult.Error == null)
                        {
                            decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                        }

                        if (decision != null)
                        {
                            actualTier = SmartModelTier.FastExecutor;
                            fastBreaker.RecordSuccess();
                        }
                        else
                        {
                            // 快模型失败或输出非法 JSON 时记录熔断，并立刻升级强规划模型兜底
                            var failureReason = llmResult.Error ?? "parse_failed";
                            if (fastBreaker.RecordFailure(failureReason))
                            {
                                TaskControl.Logger.LogWarning(
                                    "AgentGI：快模型「{Model}」触发本轮熔断，后续步骤自动切换为强规划模型：{Reason}",
                                    fastModel,
                                    fastBreaker.OpenReason);
                            }
                            else
                            {
                                TaskControl.Logger.LogInformation(
                                    "AgentGI：快模型本轮未产出有效决策（{Error}），升级强模型兜底",
                                    failureReason);
                            }

                            llmCalls++;
                            llmResult = await plannerSession.AskAsync(enrichedPrompt.ToString(), jpeg, timeout, token).ConfigureAwait(false);
                            if (llmResult.Error == null)
                            {
                                decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                            }
                        }
                    }
                    else
                    {
                        llmCalls++;
                        llmResult = await plannerSession.AskAsync(enrichedPrompt.ToString(), jpeg, timeout, token).ConfigureAwait(false);
                        if (llmResult.Error == null)
                        {
                            decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                        }
                    }

                    lastTier = actualTier;
                    if (llmResult.Error != null)
                    {
                        return (null, llmResult.Reply, llmResult.Error);
                    }

                    if (decision == null)
                    {
                        return (null, llmResult.Reply, "模型输出不是合法的 JSON 决策或工具名不在允许列表");
                    }

                    if (actualTier == SmartModelTier.FastExecutor && profile.EnableDualModelRouting)
                    {
                        plannerSession.RecordSystemEvent($"第 {step + 1} 步（快模型执行）{decision.Tool}({decision.Args})");
                    }

                    return (decision, llmResult.Reply, null);
                },
                execute: async (decision, token) =>
                {
                    if (!skills.TryGetValue(decision.Tool, out var skill))
                    {
                        return new SmartToolResult(false, "unknown_tool", $"未注册技能：{decision.Tool}");
                    }

                    // 操作游戏前先校验前台并检查阵亡复苏弹窗（自动传送七天神像自愈）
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
                    var toolResult = await skill.ExecuteAsync(_runtime, _config, skillSession, decision.Args, token).ConfigureAwait(false);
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
                Notify.Event(NotificationEvent.SmartTaskEnd).Success($"AgentGI 完成：{result.Message}");
                return SoloTaskResult.Success(result.Message);
            }

            if (result.Partial)
            {
                Notify.Event(NotificationEvent.SmartTaskEnd).Success($"AgentGI 部分完成：{result.Message}");
                return SoloTaskResult.Partial("agent_partial", $"[部分完成] {result.Message}");
            }

            Notify.Event(NotificationEvent.SmartTaskEnd).Fail($"AgentGI 失败：{result.Message}");
            return SoloTaskResult.Failed(
                result.TimedOut ? SoloTaskReasons.LimitReached : "agent_execution_failed",
                result.Message);
        }
        finally
        {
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

    private static string BuildSystemPrompt(
        System.Collections.Generic.IEnumerable<ISmartSkill> skills,
        SoloTaskRegistry? registry,
        bool enableHumanTakeover)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是 AgentGI——运行在 BetterGI 之上的原神通用桌面智能代理。");
        sb.AppendLine("每次只能输出一个合法 JSON 对象，禁止输出任何 Markdown 代码块或多余文字：");
        sb.AppendLine("{\"tool\":\"工具名\",\"args\":{...},\"reason\":\"简短中文理由\"}");
        sb.AppendLine();
        sb.AppendLine("【核心原则】");
        sb.AppendLine("1. 优先复用确定性能力：如果目标可由 run_solo_task 直接完成（如自动秘境/钓鱼/打牌/伐木/地脉花），优先调用 run_solo_task，不要手动逐帧点击。");
        sb.AppendLine("2. 【区域开荒与 B 站视频跟跑优先】当用户要求区域开荒、点亮全锚点/七天神像、宝箱/神瞳一条龙探索时，优先调用 follow_video_route(action=\"auto\", query=\"地区 开荒 全锚点 七天神像\" 或 \"地区 宝箱 神瞳 一条龙\") 自动搜 B 站攻略视频、打开攻略小窗并离线生成路线跟跑（真人路线更稳，避免高落差地形盲冲摔死；不要偏题只搜「隐藏锚点」）。仅当 follow_video_route 返回环境不可用或生成失败（如 guide_window_unavailable / no_minimap_detector / generate_failed）时，才停止换 BV 号重试并改用 run_solo_task(task_id=\"auto_map_unlock\") 或视觉推进。");
        sb.AppendLine("3. 推进剧情或世界任务前，可先调用 fetch_quest_playbook 获取精简流程与解谜要点，并用 update_plan 维护当前步骤笔记。");
        sb.AppendLine("4. 3D 场景寻找目标严格遵循“先原地扫描锁定→再直线靠近”：找不到目标 NPC/设施时，优先一步调用 scan_for_target(target_name=\"目标名\") 原地 360° 扫描并自动把视角对准目标正前方，命中后再调用 move_character(direction=\"forward\", turn_x=0, stop_on_target_f=\"目标名\") 直线走过去；严禁在 3D 场景用 click_point 走路。");
        sb.AppendLine("5. 界面按钮拿不准坐标时，先调用 ocr_screen 拿精确归一化坐标（0~1000）再 click_point。");
        if (enableHumanTakeover)
        {
            sb.AppendLine("6. 遇到复杂 3D 攀爬、多层地下卡死、限时 QTE 解谜或敏感抽卡/销毁操作时，立刻调用 request_human_takeover 请求玩家接管，不要硬磕死循环。");
        }

        sb.AppendLine("7. 确认目标已经完成后调用 finish_task（args: {\"status\":\"completed|partial|failed\",\"summary\":\"中文总结\"}）。");
        sb.AppendLine();
        sb.AppendLine("【可用技能工具】");
        foreach (var skill in skills)
        {
            sb.Append("- ").Append(skill.Name).Append("：").AppendLine(skill.Description);
        }

        sb.AppendLine("- update_plan：更新当前任务计划笔记（参数：plan 文本）。");
        sb.AppendLine("- finish_task：结束当前任务并汇报结果（参数：status=completed/partial/failed，summary 中文总结）。");
        sb.AppendLine();
        sb.AppendLine("【run_solo_task 可调用的 BetterGI 原生独立任务】");
        sb.AppendLine(RunSoloTaskSkill.FormatCatalogForPrompt(registry));
        return sb.ToString();
    }
}
