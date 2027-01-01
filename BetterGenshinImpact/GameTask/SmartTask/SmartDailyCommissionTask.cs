using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using BetterGenshinImpact.View.Pages.SoloTaskSettings;
using BetterGenshinImpact.ViewModel.SoloTaskSettings;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托：读取冒险之证委托页进度，由状态机以技能级工具 + 稀疏 LLM 决策自动完成今日 4 条每日委托，
/// 完成后提示运行「领取每日奖励」领奖。服务商、地址与密钥复用“自动连招”的 LLM 配置。
/// </summary>
[SoloTaskInfo(TaskId, "智能每日委托", Description = "自动读取冒险之证委托页，由 LLM 稀疏决策与确定性技能工具完成今日 4 条每日委托（需在自动连招卡片配置 LLM）", Group = "日常奖励", Order = 101, OneDragonOrder = 1)]
[SoloTaskSettingsView(typeof(SmartDailyCommissionSettingsView), typeof(SmartDailyCommissionSettingsViewModel))]
public class SmartDailyCommissionTask : ISoloTask<NoParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "smart_daily_commission";

    /// <summary>
    /// 无法继续决策且无可用回退策略时的失败原因码。
    /// </summary>
    public const string ReasonNoDecision = "no_decision";

    /// <summary>
    /// 智能每日委托默认绝对运行时长上限（分钟）。
    /// </summary>
    public const int DefaultMaxMinutes = 45;

    /// <summary>
    /// 智能每日委托默认绝对 LLM 调用次数上限。
    /// </summary>
    public const int DefaultMaxLlmCalls = 80;

    /// <summary>
    /// 日志中模型原始回复（或请求错误说明）的最大保留长度（容纳前置 thought 与 task_type，避免截断 tool/args）。
    /// </summary>
    private const int MaxLoggedReplyLength = 1000;

    /// <summary>
    /// 观察快照中保留的最近动作摘要最大条数，避免上下文 JSON 随步骤无限增长。
    /// </summary>
    private const int MaxRecentActions = 10;

    /// <summary>
    /// 本次运行使用的运行环境。
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根。
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>
    /// 创建智能每日委托任务。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根。</param>
    public SmartDailyCommissionTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// 将智能任务配置解析为本次运行的绝对预算：正数直接采用；0 或负数回退到任务默认上限，
    /// 保证每日委托永远存在总时长与 LLM 调用次数上限，不会无限运行或无限消耗 API。
    /// </summary>
    /// <param name="config">智能任务配置。</param>
    /// <returns>总时长分钟数与 LLM 调用次数上限。</returns>
    public static (int MaxMinutes, int MaxLlmCalls) ResolveBudget(SmartTaskConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var maxMinutes = config.MaxMinutes > 0 ? config.MaxMinutes : DefaultMaxMinutes;
        var maxLlmCalls = config.MaxLlmCalls > 0 ? config.MaxLlmCalls : DefaultMaxLlmCalls;
        return (maxMinutes, maxLlmCalls);
    }

    /// <summary>
    /// 运行智能每日委托：校验 LLM 配置 → 等待主界面 → 构建感知/技能/日志组件 → 运行状态机循环 → 映射结果。
    /// 取消时抛出 <see cref="OperationCanceledException"/>，运行环境停止时抛出 <see cref="NormalEndException"/>。
    /// </summary>
    /// <param name="param">空参数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>
    /// LLM 配置不可用返回 Failed(invalid_parameter)；
    /// 确认 4/4 完成返回 Success；试运行（PlanOnly）返回 Unverified；
    /// 超时但已完成部分委托返回 Partial(limit_reached)，超时且无进度返回 Failed(limit_reached)；
    /// 无法决策返回 Failed(no_decision)。
    /// </returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        var smartConfig = _config.SmartTaskConfig;

        // 运行开始即固化智能委托配置快照，避免运行期间界面修改配置导致前后行为不一致
        var modelName = SmartLlmClient.ResolveModelName(_config, SmartModelTier.Planner);
        var enableDualModel = smartConfig.EnableDualModelRouting && !string.IsNullOrWhiteSpace(smartConfig.FastVisionModelName);
        var fastModelName = enableDualModel
            ? SmartLlmClient.ResolveModelName(_config, SmartModelTier.FastExecutor)
            : modelName;
        var fastBreaker = new SmartFastModelCircuitBreaker();
        var enableAutoEat = smartConfig.EnableAutoEatInSmartTask;
        var sendScreenshots = smartConfig.SendScreenshots;
        var planOnly = smartConfig.PlanOnly;
        var (maxMinutes, maxLlmCalls) = ResolveBudget(smartConfig);
        var llmTimeoutSeconds = smartConfig.LlmTimeoutSeconds;

        // 0. 配置校验：服务商、服务地址、密钥或模型名不完整时无法请求 LLM 决策，直接返回失败
        var configError = SmartLlmClient.ValidateConfiguration(_config, modelName);
        if (configError != null)
        {
            TaskControl.Logger.LogWarning("智能每日委托：LLM 配置不可用：{Error}", configError);
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{configError}");
        }

        ct.ThrowIfCancellationRequested();
        TaskControl.Logger.LogInformation("→ {Text}", "智能每日委托，启动！");
        if (planOnly)
        {
            TaskControl.Logger.LogInformation("智能每日委托：当前为试运行（PlanOnly），只读取委托页并生成一次计划，不执行任何游戏操作");
        }

        // 1. 确保进入主界面后再开始观察与操作；超时仍继续，首步读取委托页会先尝试返回主界面
        if (!await Bv.WaitForMainUi(_runtime, ct).ConfigureAwait(false))
        {
            TaskControl.Logger.LogWarning("智能每日委托：等待主界面超时，按当前界面继续尝试");
        }

        // 2. 在 try/finally 内创建并启动会话状态、后台实时感知总线、触发器租约、控制台状态与日志器，
        //    防止初始化阶段任意异常造成后台任务泄漏、租约未释放或控制台永久显示“运行中”
        var session = new SmartSkillSession();
        LivePerceptionBus? perceptionBus = null;
        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;
        SmartHumanTakeoverHub? takeoverHub = null;
        SmartRunLogger? runLogger = null;
        var finalSummary = "智能每日委托已结束。";
        var stepsSinceLastPlanner = 0;
        var lastObservedDoneCount = 0;
        var lastDecisionTier = SmartModelTier.Planner;
        var lastStepFailed = false;

        try
        {
            if (!planOnly)
            {
                perceptionBus = new LivePerceptionBus(_runtime, _config, session, TaskControl.Logger);
                session.PerceptionBus = perceptionBus;
                perceptionBus.Start(ct);

                try
                {
                    autoPickLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoPick");
                }
                catch (Exception e)
                {
                    TaskControl.Logger.LogDebug(e, "智能每日委托：启用实时自动拾取触发器失败，继续执行");
                }

                if (enableAutoEat)
                {
                    try
                    {
                        autoEatLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoEat");
                    }
                    catch (Exception e)
                    {
                        TaskControl.Logger.LogDebug(e, "智能每日委托：启用实时自动吃药触发器失败，继续执行");
                    }
                }
            }

            var observer = new GameObserver(_runtime, _config, new TrackerReader());
            var registry = new SmartSkillRegistry();
            var allowedTools = registry.Names.ToHashSet(StringComparer.Ordinal);
            var limits = new SmartAgentLimits(maxLlmCalls, maxMinutes, llmTimeoutSeconds, planOnly);
            var loop = new SmartAgentLoop(limits, TaskControl.Logger);
            takeoverHub = App.GetService<SmartHumanTakeoverHub>() ?? SmartHumanTakeoverHub.Shared;
            takeoverHub.BeginRun(planOnly ? "智能每日委托（试运行 PlanOnly）" : "智能每日委托");
            Notify.Event(NotificationEvent.SmartTaskStart).Success(planOnly ? "智能每日委托启动（试运行）" : "智能每日委托启动");

            // 日志属于诊断信息：创建失败时降级为不记录，不中断任务
            try
            {
                runLogger = new SmartRunLogger();
            }
            catch (Exception e)
            {
                TaskControl.Logger.LogWarning(e, "智能每日委托：创建运行日志目录失败，本次运行不记录决策日志与截图");
            }

            // 创建多轮长会话
            SmartLlmSession llmSession;
            try
            {
                llmSession = SmartLlmClient.CreateSession(_config, modelName, SmartPrompt.SystemPrompt, TaskControl.Logger);
            }
            catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
            {
                finalSummary = $"LLM 配置不可用：{e.Message}";
                TaskControl.Logger.LogWarning(e, "智能每日委托：初始化 LLM 长会话失败");
                return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, finalSummary);
            }
            using var sessionScope = llmSession;
            // 观察回调：按请求中的已运行时间反推开始时刻，供 GameObserver 换算耗时；再用请求耗时覆盖保证与循环一致
            GameObservation Observe(SmartObservationRequest request)
            {
                session.CurrentStep = request.Steps;
                lastStepFailed = request.LastToolResult is { Success: false };
                var startedAt = DateTime.Now - request.Elapsed;
                var observation = observer.Observe(session, request.LastToolResult, request.Steps, request.LlmCalls,
                    startedAt, ct);
                observation.ElapsedSeconds = Math.Round(Math.Max(0d, request.Elapsed.TotalSeconds), 3);
                return observation;
            }

            // 决策回调：仅在循环预算内调用；截取当前画面通过多轮长会话发给 LLM，解析失败或请求失败返回 null 决策走回退
            async Task<(SmartDecision? Decision, string? RawReply)> DecideAsync(GameObservation observation)
            {
                // 调 LLM 前 0-LLM 前台守卫（仅实际操控游戏时生效）
                if (!planOnly && !await SmartForegroundGuard.WaitUntilOperableAsync(_runtime, TaskControl.Logger, ct).ConfigureAwait(false))
                {
                    return (null, "[FOREGROUND_GUARD] 游戏窗口持续不在前台，跳过本轮 LLM 调用");
                }

                // a. 开启截图时截取当前画面并压缩为 JPEG（普通异常时降级为纯文本观察，取消与停止向上抛出）
                byte[]? jpeg = null;
                if (sendScreenshots)
                {
                    try
                    {
                        using var ra = _runtime.CaptureToRectArea();
                        jpeg = SmartScreenshot.ToJpeg(ra);
                    }
                    catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                    {
                        TaskControl.Logger.LogWarning(e, "智能每日委托：截取决策截图失败，降级为纯文本请求");
                    }
                }

                // b. 有截图时按“即将执行的步骤序号”落盘，供事后回放
                if (jpeg != null && runLogger != null)
                {
                    runLogger.SaveScreenshot(observation.StepsUsed + 1, jpeg);
                }

                // c. 按双模型路由策略选择本轮模型（常规主界面步骤走快视觉模型，规划/卡滞/非主界面/完成切新委托走强模型）
                var tier = SelectCommissionModelTier(enableDualModel, planOnly, observation, stepsSinceLastPlanner, lastObservedDoneCount, lastStepFailed);
                if (observation.Commissions is { } progress && progress.DoneCount > lastObservedDoneCount)
                {
                    lastObservedDoneCount = progress.DoneCount;
                }

                var userPrompt = SmartPrompt.BuildUserPrompt(observation, registry.Names,
                    sendScreenshots && jpeg != null);
                var timeout = TimeSpan.FromSeconds(Math.Max(0, llmTimeoutSeconds));
                SmartLlmResult llmResult;
                SmartDecision? decision = null;

                if (tier == SmartModelTier.FastExecutor && !fastBreaker.IsOpen)
                {
                    // 快模型为无状态单轮请求，附加最近 4 条轨迹帮助衔接上下文
                    var fastPrompt = AppendRecentActionsForFastModel(userPrompt, session.RecentActions);
                    llmResult = await SmartLlmClient.AskAsync(
                        _config, fastModelName, SmartPrompt.SystemPrompt, fastPrompt, jpeg, timeout, TaskControl.Logger, ct)
                        .ConfigureAwait(false);
                    if (llmResult.Error == null)
                    {
                        decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                    }

                    if (decision != null)
                    {
                        fastBreaker.RecordSuccess();
                        stepsSinceLastPlanner++;
                        lastDecisionTier = SmartModelTier.FastExecutor;
                        llmSession.RecordSystemEvent($"第 {observation.StepsUsed + 1} 步（快模型）{decision.Tool}({decision.Args})");
                        return (decision, Truncate(llmResult.Reply, MaxLoggedReplyLength));
                    }

                    // 快模型失败或输出非法 JSON 时记录熔断，并立刻升级强规划模型兜底，不直接浪费机会
                    var failureReason = llmResult.Error ?? "parse_failed";
                    if (fastBreaker.RecordFailure(failureReason))
                    {
                        TaskControl.Logger.LogWarning(
                            "智能每日委托：快模型「{Model}」触发本轮熔断，后续步骤自动切换为强规划模型：{Reason}",
                            fastModelName,
                            fastBreaker.OpenReason);
                    }
                    else
                    {
                        TaskControl.Logger.LogInformation("智能每日委托：快模型本轮未产出有效决策（{Error}），升级强模型兜底",
                            failureReason);
                    }
                }

                lastDecisionTier = SmartModelTier.Planner;
                stepsSinceLastPlanner = 0;
                llmResult = await llmSession.AskAsync(userPrompt, jpeg, timeout, ct).ConfigureAwait(false);
                if (llmResult.Error != null)
                {
                    TaskControl.Logger.LogWarning("智能每日委托：LLM 请求失败（{Error}），转用确定性回退", llmResult.Error);
                    return (null, Truncate(llmResult.Error, MaxLoggedReplyLength));
                }

                // d. 解析模型回复为白名单内的单个工具决策；无法解析时记录纠偏提示并走回退
                decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                if (decision == null)
                {
                    TaskControl.Logger.LogWarning("智能每日委托：LLM 回复不是有效的工具决策，转用确定性回退");
                    llmSession.RecordSystemEvent("上一轮回复未能解析为合法 JSON 工具调用，请严格只输出白名单内的单个 JSON 对象，不要包含额外文字。");
                }

                return (decision, Truncate(llmResult.Reply, MaxLoggedReplyLength));
            }

            // 执行回调：按决策查找技能并执行；业务异常转为结构化结果，取消与运行环境停止向上抛出
            async Task<SmartToolResult> ExecuteAsync(SmartDecision decision, CancellationToken token)
            {
                var skill = registry.Find(decision.Tool);
                if (skill == null)
                {
                    TaskControl.Logger.LogWarning("智能委托：未知工具 {Tool}", decision.Tool);
                    return new SmartToolResult(false, "unknown_tool", $"未注册的工具：{decision.Tool}");
                }

                // 调用工具前写入最近工具名与 LLM 定性的任务类型，供后续技能与观察快照使用
                session.LastTool = decision.Tool;
                if (!string.IsNullOrWhiteSpace(decision.TaskType))
                {
                    session.LlmAssessedTaskType = decision.TaskType;
                }
                if (!string.IsNullOrWhiteSpace(decision.Thought))
                {
                    TaskControl.Logger.LogDebug("智能委托思考[{Type}]：{Thought}", decision.TaskType ?? "-", decision.Thought);
                }

                // 除纯等待与联网攻略外，其余技能都会向游戏发送输入；先确认游戏窗口在前台，避免失焦时把按键/点击发到其他程序
                var requiresGameInput = decision.Tool is not ("wait" or "fetch_quest_playbook");
                if (requiresGameInput)
                {
                    if (_runtime.Window.RequiresForeground && !_runtime.IsOperable())
                    {
                        TaskControl.Logger.LogWarning("智能每日委托：游戏窗口不在前台，尝试恢复焦点后再执行 {Tool}", decision.Tool);
                        try
                        {
                            _runtime.Window.Activate();
                        }
                        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                        {
                            TaskControl.Logger.LogDebug(e, "智能每日委托：激活游戏窗口失败");
                        }

                        await Task.Delay(200, token).ConfigureAwait(false);
                        if (!_runtime.IsOperable())
                        {
                            return new SmartToolResult(false, "not_foreground",
                                "当前游戏窗口不在前台，已暂缓本次输入操作；请保持原神窗口可交互。");
                        }
                    }

                    // 无论窗口原本是否失焦，执行游戏输入前均检测角色是否处于复苏/阵亡界面，命中时自动前往七天神像复活恢复
                    var reviveResult = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(_runtime, _config, session, token)
                        .ConfigureAwait(false);
                    if (reviveResult != null)
                    {
                        session.RecentActions.Add($"revive_recover -> {reviveResult.Code}: {Truncate(reviveResult.Message, 80)}");
                        if (session.RecentActions.Count > MaxRecentActions)
                        {
                            session.RecentActions.RemoveRange(0, session.RecentActions.Count - MaxRecentActions);
                        }

                        if (lastDecisionTier == SmartModelTier.FastExecutor)
                        {
                            llmSession.RecordSystemEvent($"工具结果：revive_recover => {reviveResult.Code} {Truncate(reviveResult.Message, 120)}");
                        }

                        return reviveResult;
                    }
                }

                SmartToolResult result;
                try
                {
                    result = await skill.ExecuteAsync(_runtime, _config, session, decision.Args, token).ConfigureAwait(false)
                             ?? new SmartToolResult(false, "null_result", $"{decision.Tool} 返回空结果");
                }
                catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(e, "智能每日委托：{Tool} 执行异常", decision.Tool);
                    result = new SmartToolResult(false, "exception", $"{decision.Tool} 执行异常：{e.Message}");
                }

                // 记录最近动作摘要（含参数与简短结果说明），只保留最近若干条避免上下文过大
                var argsText = decision.Args.Count == 0
                    ? string.Empty
                    : decision.Args.ToString(Formatting.None);
                var actionSummary = string.IsNullOrEmpty(argsText)
                    ? $"{decision.Tool} -> {result.Code}: {Truncate(result.Message, 80)}"
                    : $"{decision.Tool}({argsText}) -> {result.Code}: {Truncate(result.Message, 80)}";
                session.RecentActions.Add(actionSummary);
                if (session.RecentActions.Count > MaxRecentActions)
                {
                    session.RecentActions.RemoveRange(0, session.RecentActions.Count - MaxRecentActions);
                }

                if (lastDecisionTier == SmartModelTier.FastExecutor)
                {
                    llmSession.RecordSystemEvent($"工具结果：{decision.Tool} => {(result.Success ? "OK" : "FAIL")}:{result.Code} {Truncate(result.Message, 120)}");
                }

                return result;
            }

            // 步骤日志回调：同时落盘并推送到 Agent 控制台实时轨迹流；日志写入失败不影响任务推进
            Action<SmartLogEntry> log = entry =>
            {
                takeoverHub.PublishTrace(entry.Step, "TOOL", $"{entry.Decision} => {entry.ToolResult}");
                if (runLogger != null)
                {
                    try
                    {
                        runLogger.LogStep(entry);
                    }
                    catch (Exception)
                    {
                        // 日志仅用于诊断，忽略写入异常
                    }
                }
            };

            // 3. 运行状态机循环（完成 4/4、超时、无法决策或取消时结束），并把系统自动步骤同步进长会话
            var result = await loop.RunAsync(Observe, DecideAsync, ExecuteAsync, log, ct,
                logDirectory: runLogger?.RunDirectory,
                onSystemStep: llmSession.RecordSystemEvent,
                onCommissionStuck: name =>
                {
                    var key = SmartSkillSession.NormalizeCommissionName(name);
                    if (!string.IsNullOrEmpty(key))
                    {
                        session.StuckCommissionNames.Add(key);
                    }
                },
                onCommissionOutcome: async (name, succeeded, token) =>
                {
                    SmartAgentMemoryStore.RecordCommissionOutcome(name, succeeded, session.LlmAssessedTaskType);
                    await SmartAgentMemoryReflector.TryReflectAndSaveAsync(
                        _config,
                        modelName,
                        name,
                        succeeded,
                        [.. session.RecentActions],
                        session.LlmAssessedTaskType,
                        TaskControl.Logger,
                        token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            finalSummary = result.Message;
            TaskControl.Logger.LogInformation("智能每日委托结束：{Message}", result.Message);

            // 4. 映射循环结果并推送多渠道结束通知：消息已包含完成数、步数、LLM 次数与日志目录
            var mapped = MapLoopResult(result, planOnly);
            if (mapped.Kind == SoloTaskResultKind.Failed)
            {
                Notify.Event(NotificationEvent.SmartTaskEnd).Fail($"智能每日委托失败：{mapped.Message}");
            }
            else
            {
                Notify.Event(NotificationEvent.SmartTaskEnd).Success($"智能每日委托结束：{mapped.Message}");
            }

            return mapped;
        }
        catch (OperationCanceledException)
        {
            finalSummary = "智能每日委托已取消。";
            throw;
        }
        catch (NormalEndException)
        {
            finalSummary = "运行环境已停止。";
            throw;
        }
        finally
        {
            autoEatLease?.Dispose();
            autoPickLease?.Dispose();
            session.PerceptionBus = null;
            if (perceptionBus != null)
            {
                await perceptionBus.DisposeAsync().ConfigureAwait(false);
            }
            takeoverHub?.EndRun(finalSummary);
            runLogger?.Dispose();
        }
    }

    /// <summary>
    /// 决定每日委托本轮应调用的模型层级：未开启双模型/试运行、刚完成新委托、处于非主界面或命中失败/卡滞/定期校准时走强模型。
    /// </summary>
    /// <param name="dualModelEnabled">是否启用双模型路由且已配置快视觉模型。</param>
    /// <param name="planOnly">是否为试运行模式。</param>
    /// <param name="observation">当前观察快照。</param>
    /// <param name="stepsSinceLastPlanner">距上次强模型规划已连续执行的快模型步数。</param>
    /// <param name="lastObservedDoneCount">此前已观察到的已完成委托数。</param>
    /// <param name="lastToolFailed">上一步工具是否执行失败。</param>
    /// <returns>本轮应调用的模型层级。</returns>
    internal static SmartModelTier SelectCommissionModelTier(
        bool dualModelEnabled,
        bool planOnly,
        GameObservation observation,
        int stepsSinceLastPlanner,
        int lastObservedDoneCount,
        bool lastToolFailed = false)
    {
        if (!dualModelEnabled || planOnly || observation == null)
        {
            return SmartModelTier.Planner;
        }

        if ((observation.Commissions?.DoneCount ?? 0) > lastObservedDoneCount
            || observation.UiState != SmartUiState.MainUi)
        {
            return SmartModelTier.Planner;
        }

        var ctx = new SmartModelRoutingContext(
            observation.StepsUsed,
            lastToolFailed,
            !string.IsNullOrEmpty(observation.StuckWarning),
            JustResumedFromHuman: false,
            stepsSinceLastPlanner);
        return SmartModelRoutingPolicy.SelectTier(true, ctx);
    }

    /// <summary>
    /// 为无状态的快视觉模型单轮请求追加最近若干条动作摘要，避免丢失跨步上下文。
    /// </summary>
    private static string AppendRecentActionsForFastModel(string userPrompt, System.Collections.Generic.IReadOnlyList<string> recentActions)
    {
        if (recentActions == null || recentActions.Count == 0)
        {
            return userPrompt;
        }

        var start = Math.Max(0, recentActions.Count - 4);
        var tail = string.Join("\n", System.Linq.Enumerable.Skip(recentActions, start).Select(a => $"- {a}"));
        return $"{userPrompt}\n\n【最近执行轨迹】\n{tail}";
    }

    /// <summary>
    /// 将状态机循环结果映射为任务结果：成功、试运行未验证、超时部分完成、超时无进度与无法决策分别对应不同种类与原因码。
    /// </summary>
    /// <param name="result">状态机循环结果。</param>
    /// <param name="planOnly">本次运行是否为试运行（PlanOnly 快照）。</param>
    /// <returns>任务结果。</returns>
    internal static SoloTaskResult MapLoopResult(SmartAgentLoopResult result, bool planOnly)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Success)
        {
            return SoloTaskResult.Success(result.Message);
        }

        if (result.Partial)
        {
            // 试运行（PlanOnly）正常结束且未执行操作；其他 Partial 为超时但有完成进度
            return planOnly
                ? SoloTaskResult.Unverified(result.Message)
                : SoloTaskResult.Partial(SoloTaskReasons.LimitReached, result.Message);
        }

        if (result.TimedOut)
        {
            // 超时且尚无完成进度：与部分完成使用同一原因码，避免误报为无法决策
            return SoloTaskResult.Failed(SoloTaskReasons.LimitReached, result.Message);
        }

        return SoloTaskResult.Failed(ReasonNoDecision, result.Message);
    }

    /// <summary>
    /// 截断过长的日志文本，避免 JSONL 单行被异常长的回复撑大。
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <param name="maxLength">最大保留长度。</param>
    /// <returns>截断后的文本（超出时追加省略号）；输入为空时返回空字符串。</returns>
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text ?? string.Empty;
        }

        return text[..maxLength] + "…";
    }
}
