using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托状态机的运行预算与模式。
/// </summary>
/// <param name="MaxLlmCalls">单轮允许调用 LLM 的最大次数；小于 0 表示不限制，0 表示跳过 LLM 仅走回退，大于 0 达到后转回退。</param>
/// <param name="MaxMinutes">整轮允许运行的最长分钟数；小于等于 0 表示不限制。</param>
/// <param name="LlmTimeoutSeconds">单次 LLM 请求超时秒数；由调用方的 decide 委托自行处理，循环只计数不参与超时控制。</param>
/// <param name="PlanOnly">试运行模式：只读取委托页并调用一次 LLM 输出计划，不执行任何决策工具。</param>
public sealed record SmartAgentLimits(int MaxLlmCalls, int MaxMinutes, int LlmTimeoutSeconds, bool PlanOnly);

/// <summary>
/// 每次观察请求附带的上下文：上一步工具结果、已执行步数、已调用 LLM 次数与已运行时间。
/// 观察回调据此构造包含 LastTool/LlmCallsUsed/ElapsedSeconds 等字段的 <see cref="GameObservation"/>。
/// </summary>
/// <param name="LastToolResult">上一步工具执行结果；首步为 null。</param>
/// <param name="Steps">已执行的步骤数。</param>
/// <param name="LlmCalls">已调用 LLM 的次数。</param>
/// <param name="Elapsed">本轮已运行的时间。</param>
public sealed record SmartObservationRequest(
    SmartToolResult? LastToolResult,
    int Steps,
    int LlmCalls,
    TimeSpan Elapsed);

/// <summary>
/// 智能每日委托状态机的运行结果。
/// </summary>
/// <param name="Success">是否已确认完成 4/4 每日委托。</param>
/// <param name="Partial">是否部分完成（超时但至少完成 1 条，或 PlanOnly 试运行）；失败且无进度时为 false。</param>
/// <param name="Message">面向用户的结果说明（含卡住原因、进度与日志目录）。</param>
/// <param name="Steps">已执行的步骤数（含初始读取与自动校验读取）。</param>
/// <param name="LlmCalls">已调用 LLM 的次数。</param>
/// <param name="DoneCount">最近一次读取到的已完成委托数。</param>
/// <param name="LogDirectory">调用方传入的日志目录；未传入时为 null。</param>
/// <param name="TimedOut">是否因超过 MaxMinutes 上限而停止；用于区分超时与无法决策。</param>
public sealed record SmartAgentLoopResult(
    bool Success,
    bool Partial,
    string Message,
    int Steps,
    int LlmCalls,
    int DoneCount,
    string? LogDirectory,
    bool TimedOut = false);

/// <summary>
/// 智能每日委托状态机循环：确定性执行技能工具，仅在决策点调用稀疏 LLM，失败/超时/预算耗尽时走确定性回退。
/// 完成判定只信任重新读取的冒险之证委托页进度（4/4）。
/// </summary>
public sealed class SmartAgentLoop
{
    /// <summary>
    /// 每日委托完成总数。
    /// </summary>
    private const int RequiredCommissions = 4;

    /// <summary>
    /// 自动校验读取委托页的步数间隔。
    /// </summary>
    private const int VerificationIntervalSteps = 6;

    /// <summary>
    /// 读取委托页的工具名（确定性首步与自动校验使用）。
    /// </summary>
    private const string ReadCommissionsTool = "read_commissions";

    /// <summary>
    /// 连续无进展回退步数熔断阈值：防止回退策略在追踪/读页间无限死循环。
    /// </summary>
    private const int MaxConsecutiveFallbackStallSteps = 12;

    /// <summary>
    /// LLM 额度耗尽后的连续无进展回退熔断阈值：更早止损避免空耗时间。
    /// </summary>
    private const int MaxConsecutiveFallbackStallWhenBudgetExhausted = 6;

    /// <summary>
    /// 连续未推进委托完成数的最大步数熔断阈值：防止不限时长与不限 LLM 次数时陷入无限空转。
    /// </summary>
    private const int MaxStepsWithoutCommissionProgress = 45;

    /// <summary>
    /// 单个委托允许停留的最大步数上限：超过后标记为卡滞并切换下一条委托，防止单条任务拖死整条一条龙。
    /// </summary>
    internal const int MaxStepsPerCommission = 28;

    /// <summary>
    /// 运行预算与模式。
    /// </summary>
    private readonly SmartAgentLimits _limits;

    /// <summary>
    /// 日志。
    /// </summary>
    private readonly ILogger _logger;

    /// <summary>
    /// 创建状态机循环。
    /// </summary>
    /// <param name="limits">运行预算与模式。</param>
    /// <param name="logger">日志。</param>
    public SmartAgentLoop(SmartAgentLimits limits, ILogger logger)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 运行状态机循环直到完成 4/4、超时、无法决策或取消。
    /// </summary>
    /// <param name="observe">观察回调：接收带步数/LLM 次数/已用时间的请求，返回当前观察快照。</param>
    /// <param name="decide">
    /// 决策回调：仅在 LLM 预算内调用，由调用方绑定 LLM 请求与解析；
    /// 返回解析后的决策与模型原始回复（仅用于日志），无效/超时/失败时决策为 null（走回退策略）。
    /// </param>
    /// <param name="execute">执行回调：按决策调用对应技能工具，返回结构化结果；用户取消时应抛出 <see cref="OperationCanceledException"/>。</param>
    /// <param name="log">步骤日志回调（通常为 <see cref="SmartRunLogger.LogStep"/>）；可为 null。</param>
    /// <param name="ct">取消令牌；取消时抛出 <see cref="OperationCanceledException"/>。</param>
    /// <param name="elapsed">可选的已运行时间提供器（测试注入假时钟）；默认使用真实 Stopwatch。</param>
    /// <param name="logDirectory">可选的日志目录，仅带入结果供调用方展示与返回，循环本身不管理日志目录。</param>
    /// <returns>运行结果。</returns>
    public async Task<SmartAgentLoopResult> RunAsync(
        Func<SmartObservationRequest, GameObservation> observe,
        Func<GameObservation, Task<(SmartDecision? Decision, string? RawReply)>> decide,
        Func<SmartDecision, CancellationToken, Task<SmartToolResult>> execute,
        Action<SmartLogEntry>? log,
        CancellationToken ct,
        Func<TimeSpan>? elapsed = null,
        string? logDirectory = null,
        Action<string>? onSystemStep = null,
        Action<string>? onCommissionStuck = null,
        Func<string, bool, CancellationToken, Task>? onCommissionOutcome = null)
    {
        ArgumentNullException.ThrowIfNull(observe);
        ArgumentNullException.ThrowIfNull(decide);
        ArgumentNullException.ThrowIfNull(execute);

        // 时间预算（<=0 不限）与 LLM 预算（<0 不限，0 跳过 LLM，>0 按上限计）
        var clock = CreateClock(elapsed);
        var maxDuration = TimeSpan.FromMinutes(Math.Max(0, _limits.MaxMinutes));
        var maxLlmCalls = _limits.MaxLlmCalls;
        var llmCalls = 0;
        bool HasLlmBudget() => maxLlmCalls < 0 || llmCalls < maxLlmCalls;

        // 跨步骤累计状态
        var steps = 0;
        var doneCount = 0;
        var stepsSinceVerification = 0;
        var consecutiveFallbackStall = 0;
        var stepsSinceCommissionProgress = 0;
        SmartToolResult? lastResult = null;
        string? lastActionSignature = null;
        var consecutiveSameAction = 0;
        double? lastKnownDistance = null;
        var stepsWithoutDistanceProgress = 0;

        _logger.LogDebug("智能委托状态机开始：MaxLlmCalls={MaxLlmCalls}，MaxMinutes={MaxMinutes}，PlanOnly={PlanOnly}",
            maxLlmCalls, _limits.MaxMinutes, _limits.PlanOnly);

        // 读取最新观察，并把上一步结果、步数、LLM 次数与已用时间交给观察回调
        GameObservation ObserveCurrent()
        {
            var observed = observe(new SmartObservationRequest(lastResult, steps, llmCalls, clock()));
            return observed ?? new GameObservation();
        }

        // 追加一条步骤日志；ElapsedSeconds 取当前时钟
        void EmitLog(GameObservation observation, string? rawReply, string decisionText, string toolResult)
        {
            if (log == null)
            {
                return;
            }

            log(new SmartLogEntry(
                steps,
                SummarizeObservation(observation),
                rawReply,
                decisionText,
                toolResult,
                Math.Round(Math.Max(0d, clock().TotalSeconds), 3)));
        }

        // 更新卡滞计数并在检测到重复停滞时写入 StuckWarning，逼迫长会话中的 LLM 切换策略
        void UpdateStuckState(SmartDecision decision, SmartToolResult result, GameObservation observation)
        {
            // 1. 连续重复动作检测：walk_toward_objective 只有在失败（timeout/lost_marker）时才计入卡滞，正常推进（progressed/arrived）不误报
            var signature = $"{decision.Tool}:{decision.Args.ToString(Formatting.None)}";
            var repeatableStuckTool = !result.Success
                || decision.Tool is "wait" or "read_commissions" or "track_commission";
            if (repeatableStuckTool && signature == lastActionSignature)
            {
                consecutiveSameAction++;
            }
            else if (repeatableStuckTool)
            {
                lastActionSignature = signature;
                consecutiveSameAction = 1;
            }
            else
            {
                lastActionSignature = null;
                consecutiveSameAction = 0;
            }

            // 2. 距离停滞检测：切换委托、传送、进入/完成对话或战斗、或离开主界面时重置基准距离，避免跨委托误判
            if (decision.Tool is "track_commission" or "teleport_near_objective" or "auto_dialogue" or "auto_fight"
                || observation.UiState != SmartUiState.MainUi)
            {
                lastKnownDistance = null;
                stepsWithoutDistanceProgress = 0;
            }
            else
            {
                var currentDistance = observation.Tracker?.DistanceMeters;
                if (currentDistance != null && lastKnownDistance != null && currentDistance.Value >= lastKnownDistance.Value - 1.0)
                {
                    stepsWithoutDistanceProgress++;
                }
                else if (currentDistance != null)
                {
                    stepsWithoutDistanceProgress = 0;
                }

                if (currentDistance != null)
                {
                    lastKnownDistance = currentDistance;
                }
            }

            if (consecutiveSameAction >= 2)
            {
                observation.StuckWarning =
                    $"已连续 {consecutiveSameAction} 次执行相同操作 {decision.Tool}({decision.Args.ToString(Formatting.None)}) 且结果仍为 {result.Code}，请立刻切换策略（例如改用 click_point 直接点击画面按钮、press_key 脱困、return_main_ui 或切换其他委托）。";
            }
            else if (stepsWithoutDistanceProgress >= 3)
            {
                observation.StuckWarning =
                    $"追踪距离已连续 {stepsWithoutDistanceProgress} 步未缩短（当前 {lastKnownDistance:0.#}m），可能被地形阻挡或界面卡住，请结合截图改用 teleport_near_objective、press_key（如 Space/A/D 绕障）或 click_point。";
            }
        }

        // 执行一个步骤：调用工具（空结果兜底）→ 计步 → 观察 → 卡滞更新 → 记日志
        async Task<GameObservation> ExecuteStepAsync(
            SmartDecision decision,
            string? rawReply,
            string? tag)
        {
            ct.ThrowIfCancellationRequested();
            var result = await execute(decision, ct).ConfigureAwait(false)
                         ?? new SmartToolResult(false, "null_result", "工具执行返回空结果");
            lastResult = result;
            steps++;
            stepsSinceVerification++;
            var observation = ObserveCurrent();
            UpdateStuckState(decision, result, observation);
            var decisionText = FormatDecision(decision, tag);
            var toolResultText = FormatToolResult(result);
            EmitLog(observation, rawReply, decisionText, toolResultText);

            // 非 LLM 发起的确定性步骤（如初始读取、自动校验、回退策略）同步告知长会话，避免上下文断层
            if (!string.IsNullOrEmpty(tag) || rawReply == null)
            {
                onSystemStep?.Invoke($"第 {steps} 步 {decisionText} => {toolResultText}");
            }

            return observation;
        }

        // 超时结果：有完成进度时标记 Partial
        SmartAgentLoopResult TimeoutResult()
        {
            var partial = doneCount > 0;
            var message = partial
                ? $"运行超过 {_limits.MaxMinutes} 分钟上限已停止，已完成 {doneCount}/{RequiredCommissions} 条委托（部分完成），共 {steps} 步、调用 LLM {llmCalls} 次；日志目录：{logDirectory ?? "未记录"}"
                : $"运行超过 {_limits.MaxMinutes} 分钟上限已停止，尚未完成任何委托（{doneCount}/{RequiredCommissions}），共 {steps} 步、调用 LLM {llmCalls} 次；日志目录：{logDirectory ?? "未记录"}";
            _logger.LogWarning("智能委托状态机超时停止：{Message}", message);
            return new SmartAgentLoopResult(false, partial, message, steps, llmCalls, doneCount, logDirectory, TimedOut: true);
        }

        // 成功结果：提示运行「领取每日奖励」领奖
        SmartAgentLoopResult CompleteResult()
        {
            var message = $"今日每日委托已完成（{doneCount}/{RequiredCommissions}），共 {steps} 步、调用 LLM {llmCalls} 次；请运行「领取每日奖励」领取奖励；日志目录：{logDirectory ?? "未记录"}";
            _logger.LogInformation("智能委托状态机完成：{Message}", message);
            return new SmartAgentLoopResult(true, false, message, steps, llmCalls, doneCount, logDirectory);
        }

        // 1. 首步确定性执行 read_commissions 读取初始进度
        ct.ThrowIfCancellationRequested();
        var initialDecision = new SmartDecision(ReadCommissionsTool, new JObject(), "确定性读取每日委托进度");
        var observation = await ExecuteStepAsync(initialDecision, null, null).ConfigureAwait(false);
        stepsSinceVerification = 0;
        var initialComplete = UpdateDoneCount(observation, ref doneCount);

        // 2. PlanOnly 试运行：预算内调用一次 decide 输出计划日志，不执行任何决策工具
        // 无论是否已 4/4，试运行都返回 Success=false、Partial=true，并附带计划说明
        if (_limits.PlanOnly)
        {
            string? rawReply = null;
            SmartDecision? planned = null;
            var fromFallback = false;
            if (HasLlmBudget())
            {
                llmCalls++;
                (planned, rawReply) = await decide(observation).ConfigureAwait(false);
            }
            if (planned == null)
            {
                planned = SmartFallbackPolicy.Decide(observation);
                fromFallback = planned != null;
            }

            var planText = planned == null
                ? "无可用决策（LLM 未返回有效决策且无可用回退）"
                : FormatDecision(planned, fromFallback ? "[回退]" : null);
            var message = $"试运行（PlanOnly）：已读取委托进度 {doneCount}/{RequiredCommissions}，计划下一步：{planText}；未执行任何操作；日志目录：{logDirectory ?? "未记录"}";

            // 计划日志不对应实际执行的步骤，Step 沿用当前已执行步数
            if (log != null)
            {
                log(new SmartLogEntry(
                    steps,
                    SummarizeObservation(observation),
                    rawReply,
                    $"计划：{planText}",
                    "plan_only：未执行任何操作",
                    Math.Round(Math.Max(0d, clock().TotalSeconds), 3)));
            }
            _logger.LogInformation("智能委托状态机试运行：{Message}", message);
            return new SmartAgentLoopResult(false, true, message, steps, llmCalls, doneCount, logDirectory);
        }

        // 初始读取即已达 4/4（非试运行）直接成功
        if (initialComplete)
        {
            return CompleteResult();
        }

        // 2.5 开局若处于主界面但当前追踪不是今日任何每日委托（典型为刚做完主线/站在主线 NPC 面前），
        //     确定性直接追踪第 0 条每日委托，避免误把主线 NPC（如小杜林）当每日委托交互
        if (ShouldAutoTrackCommissionAtStart(observation))
        {
            var autoTrack = new SmartDecision(
                "track_commission",
                new JObject { ["index"] = 0 },
                "开局追踪非每日委托，确定性切换至首条每日委托");
            observation = await ExecuteStepAsync(autoTrack, null, "[快反射]").ConfigureAwait(false);
        }

        // 3. 主循环：稀疏 LLM 决策 + 确定性快反射/回退，直到完成、超时或无法决策
        var futileCombatWalk = 0;
        var stepsOnCurrentCommission = 0;
        var pingPongRejectCount = 0;
        var forceSwitchCommission = false;
        var forceSwitchCursor = 0;
        var stuckCommissions = new HashSet<string>(StringComparer.Ordinal);
        var consecutiveTalkReflexes = 0;
        var consecutiveDialogueFReflexes = 0;
        var verifyFailStreak = 0;
        var recentDistanceShrinking = false;
        double? prevObsDistance = observation.Tracker?.DistanceMeters;
        var prevTrackerText = observation.Tracker?.Text;
        var prevTrackerCore = NormalizeTrackerObjective(prevTrackerText);
        var seenTrackerCores = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(prevTrackerCore))
        {
            seenTrackerCores.Add(prevTrackerCore);
        }
        var prevBuiltinTitle = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, prevTrackerText)?.Title;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (maxDuration > TimeSpan.Zero && clock() >= maxDuration)
            {
                return TimeoutResult();
            }

            if (observation.StuckCommissions is { Count: > 0 })
            {
                foreach (var name in observation.StuckCommissions)
                {
                    var key = SmartSkillSession.NormalizeCommissionName(name);
                    if (!string.IsNullOrEmpty(key))
                    {
                        stuckCommissions.Add(key);
                    }
                }
            }

            List<CommissionEntry> GetAvailableEntries(params string?[] excludeTitles)
            {
                if (observation.Commissions is not { Entries.Count: > 0 })
                {
                    return [];
                }

                var untrackableNorms = (observation.UntrackableCommissions ?? Array.Empty<string>())
                    .Select(SmartSkillSession.NormalizeCommissionName)
                    .ToHashSet(StringComparer.Ordinal);
                return observation.Commissions.Entries
                    .Where(e =>
                    {
                        var norm = SmartSkillSession.NormalizeCommissionName(e.Name);
                        if (string.IsNullOrEmpty(norm))
                        {
                            return false;
                        }

                        if (untrackableNorms.Contains(norm) || stuckCommissions.Contains(norm))
                        {
                            return false;
                        }

                        foreach (var excludeTitle in excludeTitles)
                        {
                            if (!string.IsNullOrWhiteSpace(excludeTitle)
                                && (e.Name.Contains(excludeTitle, StringComparison.Ordinal)
                                    || excludeTitle.Contains(e.Name, StringComparison.Ordinal)))
                            {
                                return false;
                            }
                        }

                        return true;
                    })
                    .ToList();
            }

            SmartAgentLoopResult AllStuckResult()
            {
                var message = $"剩余未完成委托均已卡滞或不可追踪（已完成 {doneCount}/{RequiredCommissions}），已自动止损退出并将控制权交回后续任务，共 {steps} 步、调用 LLM {llmCalls} 次；日志目录：{logDirectory ?? "未记录"}";
                _logger.LogWarning("智能委托状态机自动止损：{Message}", message);
                return new SmartAgentLoopResult(false, doneCount > 0, message, steps, llmCalls, doneCount, logDirectory);
            }

            // 3.1 决策：对话界面优先走 0-LLM 快反射（最多连续 3 次），其余预算内调用 LLM，失败/耗尽时回退
            SmartDecision? decision = null;
            string? rawReply = null;
            string? tag = null;
            if (forceSwitchCommission && observation.Commissions is { Entries.Count: > 0 })
            {
                var pool = GetAvailableEntries(
                    observation.ActiveCommissionEntryName,
                    prevBuiltinTitle,
                    observation.ActiveCommission?.Title);
                if (pool.Count == 0)
                {
                    return AllStuckResult();
                }

                var nextEntry = pool[forceSwitchCursor++ % pool.Count];
                decision = new SmartDecision("track_commission",
                    new JObject { ["index"] = nextEntry.Index },
                    "回退：当前委托连续无进展，0-LLM 切换其它未完成候选委托");
                tag = "[回退]";
                forceSwitchCommission = false;
                consecutiveDialogueFReflexes = 0;
            }
            else if (observation.UiState == SmartUiState.MainUi
                && !string.IsNullOrWhiteSpace(observation.DialogueInteractTargetName)
                && consecutiveDialogueFReflexes < 2)
            {
                consecutiveDialogueFReflexes++;
                decision = new SmartDecision(
                    "interact",
                    new JObject { ["target_name"] = observation.DialogueInteractTargetName },
                    $"检测到目标 NPC「{observation.DialogueInteractTargetName}」的 F 提示，0-LLM 立即交互");
                tag = "[快反射]";
            }
            else if (observation.UiState == SmartUiState.Talk && consecutiveTalkReflexes < 3 && lastResult?.Code != "timeout")
            {
                consecutiveDialogueFReflexes = 0;
                consecutiveTalkReflexes++;
                decision = new SmartDecision(
                    "auto_dialogue",
                    new JObject { ["seconds"] = 15 },
                    "处于对话界面，0-LLM 快反射自动推进剧情");
                tag = "[快反射]";
            }
            else
            {
                consecutiveDialogueFReflexes = 0;
                if (observation.UiState != SmartUiState.Talk)
                {
                    consecutiveTalkReflexes = 0;
                }

                if (HasLlmBudget())
                {
                    llmCalls++;
                    (decision, rawReply) = await decide(observation).ConfigureAwait(false);
                }
            }

            // 拦截 LLM 试图切回已卡滞委托的乒乓行为
            var rejectedPingPong = false;
            if (decision is { Tool: "track_commission" }
                && observation.Commissions is { Entries.Count: > 0 }
                && decision.Args["index"]?.Value<int?>() is { } requestedIndex)
            {
                var requestedEntry = observation.Commissions.Entries.FirstOrDefault(e => e.Index == requestedIndex);
                var requestedNorm = SmartSkillSession.NormalizeCommissionName(requestedEntry?.Name);
                if (!string.IsNullOrEmpty(requestedNorm) && stuckCommissions.Contains(requestedNorm))
                {
                    var currentTitle = observation.ActiveCommissionEntryName
                                       ?? prevBuiltinTitle
                                       ?? observation.ActiveCommission?.Title;
                    var otherPool = GetAvailableEntries(
                        observation.ActiveCommissionEntryName,
                        prevBuiltinTitle,
                        observation.ActiveCommission?.Title);
                    if (otherPool.Count > 0)
                    {
                        var nextEntry = otherPool[forceSwitchCursor++ % otherPool.Count];
                        decision = new SmartDecision("track_commission",
                            new JObject { ["index"] = nextEntry.Index },
                            $"拦截切回已卡滞委托「{requestedEntry?.Name}」，改为尝试未卡滞候选");
                        tag = "[回退]";
                        pingPongRejectCount = 0;
                    }
                    else
                    {
                        var currentNorm = SmartSkillSession.NormalizeCommissionName(currentTitle);
                        var currentAlreadyStuck = !string.IsNullOrEmpty(currentNorm) && stuckCommissions.Contains(currentNorm);
                        if (currentAlreadyStuck || ++pingPongRejectCount >= 3)
                        {
                            if (!string.IsNullOrEmpty(currentNorm))
                            {
                                stuckCommissions.Add(currentNorm);
                                onCommissionStuck?.Invoke(currentTitle!);
                            }
                            return AllStuckResult();
                        }

                        rejectedPingPong = true;
                        decision = new SmartDecision("wait",
                            new JObject { ["seconds"] = 1 },
                            $"已拦截切回卡滞委托「{requestedEntry?.Name}」，保留当前未卡滞委托继续尝试");
                        onSystemStep?.Invoke($"「{requestedEntry?.Name}」本轮已卡滞跳过，严禁再切回；请先调用 teleport_near_objective 检查本地路径或继续推进当前委托「{currentTitle}」。");
                    }
                }
                else
                {
                    pingPongRejectCount = 0;
                }
            }
            else if (decision != null && decision.Tool != "wait")
            {
                pingPongRejectCount = 0;
            }

            if (decision == null && !rejectedPingPong)
            {
                decision = SmartFallbackPolicy.Decide(observation);
                if (decision == null)
                {
                    var reason = HasLlmBudget()
                        ? "LLM 未返回有效决策"
                        : "LLM 调用次数已达上限";
                    var message = $"无法继续决策（第 {steps + 1} 步，界面 {observation.UiState}，委托 {doneCount}/{RequiredCommissions}）：{reason}且无可用回退；日志目录：{logDirectory ?? "未记录"}";
                    _logger.LogWarning("智能委托状态机停止：{Message}", message);
                    return new SmartAgentLoopResult(false, false, message, steps, llmCalls, doneCount, logDirectory);
                }
                tag = "[回退]";
            }

            // 3.2 执行决策并观察；若本步是决策选择的 read_commissions 则按进度判定完成，
            //     并重置自动校验计数，避免下一步立刻重复读取委托页
            var prevDoneCount = doneCount;
            var prevCommissionEntryName = observation.ActiveCommissionEntryName
                                          ?? prevBuiltinTitle
                                          ?? observation.ActiveCommission?.Title;
            observation = await ExecuteStepAsync(decision, rawReply, tag).ConfigureAwait(false);
            if (decision.Tool == ReadCommissionsTool)
            {
                stepsSinceVerification = 0;
                if (UpdateDoneCount(observation, ref doneCount))
                {
                    if (doneCount > prevDoneCount && onCommissionOutcome != null && !string.IsNullOrWhiteSpace(prevCommissionEntryName))
                    {
                        await onCommissionOutcome(prevCommissionEntryName, true, ct).ConfigureAwait(false);
                    }
                    return CompleteResult();
                }
            }

            if (doneCount > prevDoneCount)
            {
                if (onCommissionOutcome != null && !string.IsNullOrWhiteSpace(prevCommissionEntryName))
                {
                    await onCommissionOutcome(prevCommissionEntryName, true, ct).ConfigureAwait(false);
                }
                stepsSinceCommissionProgress = 0;
                stepsOnCurrentCommission = 0;
            }
            else
            {
                stepsSinceCommissionProgress++;
                stepsOnCurrentCommission++;
            }

            // 多阶段委托（鲁道夫→玛乔丽→鲁道夫）doneCount 只在结尾增长；
            // 仅当去除距离数字后的目标文案变化（真正进入新子目标）时才视为进展，防止距离 10m↔9m 抖动使 45 步熔断失效
            var trackerText = observation.Tracker?.Text;
            var trackerCore = NormalizeTrackerObjective(trackerText);
            var currentBuiltinTitle = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, trackerText)?.Title;
            var switchedToDifferentCommission = !string.IsNullOrEmpty(prevBuiltinTitle)
                                                && !string.IsNullOrEmpty(currentBuiltinTitle)
                                                && !string.Equals(prevBuiltinTitle, currentBuiltinTitle, StringComparison.Ordinal);
            if (switchedToDifferentCommission || (decision.Tool == "track_commission" && lastResult?.Success == true))
            {
                stepsOnCurrentCommission = 0;
            }
            if (!string.IsNullOrWhiteSpace(trackerCore)
                && (switchedToDifferentCommission || HasMeaningfulTrackerChange(prevTrackerCore, trackerCore))
                && !seenTrackerCores.Contains(trackerCore))
            {
                stepsSinceCommissionProgress = 0;
            }

            if (!string.IsNullOrWhiteSpace(trackerCore))
            {
                seenTrackerCores.Add(trackerCore);
            }
            var curObsDistance = observation.Tracker?.DistanceMeters;
            recentDistanceShrinking = !switchedToDifferentCommission
                                      && curObsDistance is { } cd
                                      && prevObsDistance is { } pd
                                      && cd < pd - 1.0;
            prevObsDistance = curObsDistance;
            prevTrackerText = trackerText;
            prevTrackerCore = trackerCore;
            prevBuiltinTitle = currentBuiltinTitle;

            // 连续无进展回退熔断：避免回退策略在 track_commission / read_commissions 间无限死循环
            // 只有真实推进（到达/进圈/距离缩短/见敌/完成数增长/对话交互成功）才算进展，
            // 避免 walk↔fight 反射循环把三种卡滞检测交替清零、烧尽预算
            var realStepProgress = lastResult?.Success == true
                && lastResult.Code is "arrived" or "arrived_target" or "in_area" or "progressed" or "enemy_visible";
            var madeProgress = tag != "[回退]"
                || doneCount > prevDoneCount
                || (lastResult?.Success == true
                    && (decision.Tool is "auto_dialogue" or "interact" || decision.Tool == "auto_fight" && lastResult.Code == "ok"))
                || realStepProgress;
            if (madeProgress)
            {
                consecutiveFallbackStall = 0;
            }
            else
            {
                consecutiveFallbackStall++;
            }

            // walk↔fight 往返无进展计数：连续 10 步无真实推进则下一步强制切换委托
            var helpfulNonWalk = lastResult?.Success == true && decision.Tool is "auto_dialogue" or "interact";
            if (tag != "[回退]" && !helpfulNonWalk
                && decision.Tool is "walk_toward_objective" or "auto_fight" or "walk_to_tracked_npc" or "move_character" or "press_key" or "interact"
                && !realStepProgress && doneCount == prevDoneCount)
            {
                futileCombatWalk++;
            }
            else
            {
                futileCombatWalk = 0;
            }
            var candidateStuckName = observation.ActiveCommissionEntryName;
            if (string.IsNullOrWhiteSpace(candidateStuckName))
            {
                candidateStuckName = observation.ActiveCommission?.Title;
            }
            if (string.IsNullOrWhiteSpace(candidateStuckName))
            {
                candidateStuckName = prevBuiltinTitle;
            }
            if (string.IsNullOrWhiteSpace(candidateStuckName))
            {
                candidateStuckName = prevTrackerCore;
            }

            var hasOtherCandidateOrPriorStuck = !string.IsNullOrWhiteSpace(candidateStuckName)
                                                && (GetAvailableEntries(
                                                        observation.ActiveCommissionEntryName,
                                                        prevBuiltinTitle,
                                                        observation.ActiveCommission?.Title,
                                                        candidateStuckName).Count > 0
                                                    || stuckCommissions.Count > 0);
            if (futileCombatWalk >= 10
                || (stepsOnCurrentCommission >= MaxStepsPerCommission && hasOtherCandidateOrPriorStuck))
            {
                foreach (var nameToMark in new[]
                         {
                             observation.ActiveCommissionEntryName,
                             observation.ActiveCommission?.Title,
                             prevBuiltinTitle,
                             candidateStuckName
                         })
                {
                    var markKey = SmartSkillSession.NormalizeCommissionName(nameToMark);
                    if (!string.IsNullOrEmpty(markKey) && stuckCommissions.Add(markKey))
                    {
                        onCommissionStuck?.Invoke(nameToMark!);
                    }
                }
                if (observation.ActiveCommission?.Aliases is { Length: > 0 } aliases)
                {
                    foreach (var alias in aliases)
                    {
                        var aliasKey = SmartSkillSession.NormalizeCommissionName(alias);
                        if (!string.IsNullOrEmpty(aliasKey) && stuckCommissions.Add(aliasKey))
                        {
                            onCommissionStuck?.Invoke(alias);
                        }
                    }
                }
                if (onCommissionOutcome != null && !string.IsNullOrWhiteSpace(candidateStuckName))
                {
                    await onCommissionOutcome(candidateStuckName, false, ct).ConfigureAwait(false);
                }

                forceSwitchCommission = true;
                futileCombatWalk = 0;
                stepsOnCurrentCommission = 0;
            }
            else if (decision.Tool == "track_commission"
                     && lastResult?.Code == "already_completed"
                     && new[] { observation.ActiveCommissionEntryName, observation.ActiveCommission?.Title, prevBuiltinTitle }
                         .Select(SmartSkillSession.NormalizeCommissionName)
                         .Any(k => !string.IsNullOrEmpty(k) && stuckCommissions.Contains(k)))
            {
                // 当前委托已卡滞且切换目标被判定已完成时，保持强制切换以便当步立刻筛完剩余候选并触发 AllStuckResult 止损
                forceSwitchCommission = true;
            }

            // 3.3 自动校验先于 45 步熔断执行：确保刚打完最后一场战斗/结束对话的步先刷新 doneCount，再判断无进展熔断
            var keyToolFinished = lastResult?.Success == true
                && (decision.Tool == "auto_dialogue"
                    || (decision.Tool == "auto_fight" && lastResult.Code != "progressed"));
            var activelyTraveling = lastResult?.Success == true
                && decision.Tool is "walk_toward_objective" or "walk_to_tracked_npc" or "move_character" or "teleport_near_objective" or "press_key"
                && observation.Tracker?.DistanceMeters is > 10.0
                && stepsSinceVerification < VerificationIntervalSteps * 2;
            var activelyProgressingNonCombat = lastResult?.Success == true
                                               && decision.Tool is "walk_toward_objective" or "walk_to_tracked_npc" or "move_character" or "teleport_near_objective" or "press_key"
                                               && observation.TaskIntent != CommissionIntent.Combat
                                               && recentDistanceShrinking
                                               && (trackerText == null || !trackerText.Contains("任务完成", StringComparison.Ordinal))
                                               && stepsSinceVerification < VerificationIntervalSteps * 2;
            var activelyApproachingDialogue = lastResult?.Success == true
                && decision.Tool is "walk_toward_objective" or "walk_to_tracked_npc" or "move_character" or "press_key"
                && observation.TaskIntent is CommissionIntent.Dialogue or CommissionIntent.Interact
                && observation.Tracker?.DistanceMeters is > 0 and <= 10.0
                && stepsSinceVerification < VerificationIntervalSteps * 2;
            var fightingUnfinished = (TrackerReader.IsCombatProgressIncomplete(observation.Tracker)
                                      || TrackerReader.IsChallengeActive(observation.Tracker?.Text))
                                     && stepsSinceVerification < VerificationIntervalSteps * 3;
            var deferVerification = (!keyToolFinished && !switchedToDifferentCommission
                                     && (activelyTraveling || activelyProgressingNonCombat || activelyApproachingDialogue || stepsSinceVerification < VerificationIntervalSteps))
                                    || (fightingUnfinished && !keyToolFinished && !switchedToDifferentCommission)
                                    || observation.UiState != SmartUiState.MainUi
                                    || CommissionIntentClassifier.IsActiveTimedChallenge(observation.Tracker?.Text);

            var verificationJustRan = false;
            var verifyFailedThisStep = false;
            if (!deferVerification)
            {
                verificationJustRan = true;
                ct.ThrowIfCancellationRequested();
                if (maxDuration > TimeSpan.Zero && clock() >= maxDuration)
                {
                    return TimeoutResult();
                }
                var verifyPrevDone = doneCount;
                var verifyDecision = new SmartDecision(ReadCommissionsTool, new JObject(), "自动校验委托进度");
                observation = await ExecuteStepAsync(verifyDecision, null, "[校验]").ConfigureAwait(false);
                var verifySucceeded = lastResult?.Success == true;
                if (verifySucceeded)
                {
                    verifyFailStreak = 0;
                    stepsSinceVerification = 0;
                    if (UpdateDoneCount(observation, ref doneCount))
                    {
                        if (doneCount > verifyPrevDone && onCommissionOutcome != null && !string.IsNullOrWhiteSpace(prevCommissionEntryName))
                        {
                            await onCommissionOutcome(prevCommissionEntryName, true, ct).ConfigureAwait(false);
                        }
                        return CompleteResult();
                    }
                    if (doneCount > verifyPrevDone)
                    {
                        if (onCommissionOutcome != null && !string.IsNullOrWhiteSpace(prevCommissionEntryName))
                        {
                            await onCommissionOutcome(prevCommissionEntryName, true, ct).ConfigureAwait(false);
                        }
                        consecutiveFallbackStall = 0;
                        stepsSinceCommissionProgress = 0;
                        stepsOnCurrentCommission = 0;
                    }
                }
                else
                {
                    verifyFailedThisStep = true;
                    verifyFailStreak++;
                }
            }

            var fallbackStallLimit = HasLlmBudget()
                ? MaxConsecutiveFallbackStallSteps
                : MaxConsecutiveFallbackStallWhenBudgetExhausted;
            if (consecutiveFallbackStall >= fallbackStallLimit && !(keyToolFinished && !verificationJustRan))
            {
                var stallMessage = $"连续 {consecutiveFallbackStall} 步回退仍无委托进展，已熔断停止（已完成 {doneCount}/{RequiredCommissions}），共 {steps} 步、调用 LLM {llmCalls} 次；日志目录：{logDirectory ?? "未记录"}";
                _logger.LogWarning("智能委托状态机熔断停止：{Message}", stallMessage);
                return new SmartAgentLoopResult(false, doneCount > 0, stallMessage, steps, llmCalls, doneCount, logDirectory);
            }

            // 全局无进展熔断：即使 LLM 持续返回合法 JSON，连续 45 步未推进完成数也强制止损（放在校验后避免抢先误杀已完成的最后一步）
            var deferBreakerForFailedVerify = keyToolFinished && (!verificationJustRan || (verifyFailedThisStep && verifyFailStreak <= 2));
            if (stepsSinceCommissionProgress >= MaxStepsWithoutCommissionProgress && !deferBreakerForFailedVerify)
            {
                var message = $"连续 {stepsSinceCommissionProgress} 步未推进每日委托完成进度，已触发无进展熔断（已完成 {doneCount}/{RequiredCommissions}），共 {steps} 步、调用 LLM {llmCalls} 次；日志目录：{logDirectory ?? "未记录"}";
                _logger.LogWarning("智能委托状态机无进展熔断：{Message}", message);
                return new SmartAgentLoopResult(false, doneCount > 0, message, steps, llmCalls, doneCount, logDirectory);
            }
        }
    }

    /// <summary>
    /// 判断开局主界面当前追踪文本是否明显不属于任何每日委托（无紫色追踪标且不匹配今日候选与内置知识库），
    /// 典型场景为刚做完主线站在主线 NPC（如小杜林）面前启动每日委托。
    /// </summary>
    internal static bool ShouldAutoTrackCommissionAtStart(GameObservation observation)
    {
        if (observation.UiState != SmartUiState.MainUi
            || observation.Commissions is not { Entries.Count: > 0 } commissions
            || observation.Tracker == null
            || observation.Tracker.MarkerXNormalized != null)
        {
            return false;
        }

        var text = observation.Tracker.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var entry in commissions.Entries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Name)
                && text.Contains(entry.Name.Trim(), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, text) == null;
    }

    /// <summary>
    /// 去除追踪文本中的距离数字（含全角数字/m/米/km 及紧邻的“高处/低处/地上/地下”后缀）与多余空白，
    /// 用于判定是否真正切换到了新子目标，避免仅因移动 1m 就误报阶段推进。
    /// </summary>
    internal static string NormalizeTrackerObjective(string? trackerText)
    {
        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return string.Empty;
        }

        var normalized = trackerText.Normalize(System.Text.NormalizationForm.FormKC);
        var cleaned = Regex.Replace(
            normalized,
            @"(?:高处|低处|地上|地下)?\s*\d+(?:\.\d+)?\s*(?:km|m|米)\b",
            string.Empty,
            RegexOptions.IgnoreCase);
        // 处理中文“米”后直接跟标点或行尾等 \b 不一定命中的场景
        cleaned = Regex.Replace(cleaned, @"(?:高处|低处|地上|地下)?\s*\d+(?:\.\d+)?\s*米", string.Empty);
        cleaned = Regex.Replace(cleaned, @"(?:高处|低处|地上|地下)\s*$", string.Empty);
        cleaned = cleaned.Replace("已到达任务区域", string.Empty, StringComparison.Ordinal)
                         .Replace("到达任务区域", string.Empty, StringComparison.Ordinal);
        // 剥离 OCR 偶发在追踪行首混入的单个孤立杂字（如 "白 清剿烽火台上的魔物"）
        cleaned = Regex.Replace(cleaned, @"^\s*[\u4e00-\u9fa5]\s+(?=[\u4e00-\u9fa5]{2,})", string.Empty);
        return string.Join(' ', cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    internal static bool HasMeaningfulTrackerChange(string? prevCore, string? curCore)
    {
        if (string.IsNullOrWhiteSpace(prevCore) || string.IsNullOrWhiteSpace(curCore))
        {
            return false;
        }

        if (string.Equals(prevCore, curCore, StringComparison.Ordinal))
        {
            return false;
        }

        var a = Regex.Replace(prevCore, @"\s+", "");
        var b = Regex.Replace(curCore, @"\s+", "");
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return false;
        }

        var n = a.Length;
        var m = b.Length;
        if (Math.Abs(n - m) > 12)
        {
            return true;
        }

        var prevRow = new int[m + 1];
        var curRow = new int[m + 1];
        for (var j = 0; j <= m; j++) prevRow[j] = j;
        for (var i = 1; i <= n; i++)
        {
            curRow[0] = i;
            var minRow = curRow[0];
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curRow[j] = Math.Min(Math.Min(curRow[j - 1] + 1, prevRow[j] + 1), prevRow[j - 1] + cost);
                if (curRow[j] < minRow) minRow = curRow[j];
            }

            if (minRow > 12)
            {
                return true;
            }

            (prevRow, curRow) = (curRow, prevRow);
        }

        return prevRow[m] >= 3;
    }

    /// <summary>
    /// 用最近一次委托页读取结果更新完成数；返回是否已达 4/4。
    /// 只认 <see cref="CommissionList.Recognized"/> 为 true 的结果，未识别时保持原完成数。
    /// </summary>
    /// <param name="observation">最新观察快照。</param>
    /// <param name="doneCount">已完成委托数（就地更新）。</param>
    /// <returns>完成数是否达到 4。</returns>
    private static bool UpdateDoneCount(GameObservation observation, ref int doneCount)
    {
        if (observation.Commissions is { Recognized: true } commissions)
        {
            doneCount = commissions.DoneCount;
            return commissions.DoneCount >= RequiredCommissions;
        }

        return false;
    }

    /// <summary>
    /// 创建时间提供器：未注入时使用 Stopwatch 从当前时刻计时。
    /// </summary>
    /// <param name="elapsed">可选的外部时间提供器。</param>
    /// <returns>返回已运行时间的委托。</returns>
    private static Func<TimeSpan> CreateClock(Func<TimeSpan>? elapsed)
    {
        if (elapsed != null)
        {
            return elapsed;
        }

        var stopwatch = Stopwatch.StartNew();
        return () => stopwatch.Elapsed;
    }

    /// <summary>
    /// 构造观察摘要文本（写入日志，便于事后回放排查）。
    /// </summary>
    /// <param name="observation">观察快照。</param>
    /// <returns>单行摘要。</returns>
    private static string SummarizeObservation(GameObservation observation)
    {
        var sb = new StringBuilder();
        sb.Append("界面=").Append(observation.UiState);

        // 委托进度
        if (observation.Commissions is { } commissions)
        {
            sb.Append("；委托=").Append(commissions.DoneCount).Append('/').Append(commissions.Total);
            if (!commissions.Recognized)
            {
                sb.Append("（未识别）");
            }
        }

        // 追踪文本、距离与标记位置
        if (observation.Tracker is { } tracker)
        {
            sb.Append("；追踪=").Append(string.IsNullOrWhiteSpace(tracker.Text) ? "-" : tracker.Text.Trim());
            if (tracker.DistanceMeters != null)
            {
                sb.Append(' ').Append(tracker.DistanceMeters.Value.ToString("0.#", CultureInfo.InvariantCulture)).Append('m');
            }
            if (tracker.MarkerXNormalized != null)
            {
                sb.Append(" 标记x=").Append(tracker.MarkerXNormalized.Value.ToString("0.00", CultureInfo.InvariantCulture));
            }
        }

        // 任务意图、F 交互提示与上一步动作
        if (observation.TaskIntent != CommissionIntent.Unknown)
        {
            sb.Append("；意图=").Append(observation.TaskIntent);
        }
        sb.Append("；F提示=").Append(observation.InteractionPromptVisible ? "是" : "否");
        if (!string.IsNullOrEmpty(observation.LastTool))
        {
            sb.Append("；上步=").Append(observation.LastTool).Append('/').Append(observation.LastToolCode ?? "-");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 构造决策摘要文本：工具名、参数 JSON 与理由，可附带回退/校验标记。
    /// </summary>
    /// <param name="decision">决策。</param>
    /// <param name="tag">可选的标记（如 [回退]、[校验]）。</param>
    /// <returns>单行摘要。</returns>
    private static string FormatDecision(SmartDecision decision, string? tag)
    {
        var argsText = decision.Args.Count == 0 ? "{}" : decision.Args.ToString(Formatting.None);
        var text = $"{decision.Tool}({argsText})：{decision.Reason}";
        if (!string.IsNullOrWhiteSpace(decision.TaskType))
        {
            text = $"{text} [type={decision.TaskType}]";
        }
        return string.IsNullOrEmpty(tag) ? text : $"{text} {tag}";
    }

    /// <summary>
    /// 构造工具结果摘要文本。
    /// </summary>
    /// <param name="result">工具结果。</param>
    /// <returns>单行摘要。</returns>
    private static string FormatToolResult(SmartToolResult result)
        => $"{(result.Success ? "成功" : "失败")} {result.Code}：{result.Message}";
}
