using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 通用 AgentGI 运行时任务配置（Profile）：通过参数化配置驱动任意智能任务，
/// 不再为每个新场景复制粘贴独立的 Loop 代码。
/// </summary>
public sealed record SmartAgentProfile(
    string ProfileId,
    string Goal,
    string SystemPrompt,
    IReadOnlyCollection<string> AllowedTools,
    int MaxSteps = 60,
    int MaxMinutes = 0,
    int MaxConsecutiveFailures = 5,
    int MaxStepsWithoutProgress = 20,
    bool EnableDualModelRouting = false,
    bool EnableHumanTakeover = true,
    int HumanTakeoverTimeoutMinutes = 0,
    SmartTakeoverResolution HumanTakeoverTimeoutAction = SmartTakeoverResolution.SkipStep);

/// <summary>
/// 通用 Agent 运行时单轮路由决策上下文，用于决定本次请求走强规划模型还是快视觉执行模型。
/// </summary>
/// <param name="Step">当前步数（0 表示首步）。</param>
/// <param name="LastToolFailed">上一步工具是否执行失败。</param>
/// <param name="StallWarningActive">当前是否命中了重复点击/往返死循环警告。</param>
/// <param name="JustResumedFromHuman">是否刚刚结束人工接管恢复运行。</param>
/// <param name="StepsSinceLastPlanner">距离上次强模型规划已过去多少步。</param>
public sealed record SmartModelRoutingContext(
    int Step,
    bool LastToolFailed,
    bool StallWarningActive,
    bool JustResumedFromHuman,
    int StepsSinceLastPlanner);

/// <summary>
/// 双模型确定性路由策略：在常规推进步骤使用快视觉模型降本提速，
/// 仅在首步规划、工具失败、死循环卡滞、人工接管恢复或周期性防漂移检查时升级到强模型。
/// </summary>
public static class SmartModelRoutingPolicy
{
    /// <summary>
    /// 最多连续走多少步快模型后强制用强模型做一次防漂移校准。
    /// </summary>
    public const int MaxFastStepsBeforeAudit = 8;

    /// <summary>
    /// 决定本轮决策应调用的 LLM 层级。
    /// </summary>
    public static SmartModelTier SelectTier(bool dualModelEnabled, SmartModelRoutingContext ctx)
    {
        if (!dualModelEnabled)
        {
            return SmartModelTier.Planner;
        }

        if (ctx.Step == 0
            || ctx.LastToolFailed
            || ctx.StallWarningActive
            || ctx.JustResumedFromHuman
            || ctx.StepsSinceLastPlanner >= MaxFastStepsBeforeAudit)
        {
            return SmartModelTier.Planner;
        }

        return SmartModelTier.FastExecutor;
    }
}

/// <summary>
/// 通用 Agent 运行时的执行结果。
/// </summary>
public sealed record SmartAgentRunResult(
    bool Success,
    bool Partial,
    string Message,
    int Steps,
    int LlmCalls,
    int EscalationCalls,
    string? LogDirectory,
    bool TimedOut = false);

/// <summary>
/// AgentGI 统一 Profile 驱动运行时：
/// 收口观察-双模型路由-决策解析-技能执行-往返死循环守卫-人工接管（HITL）-轨迹日志闭环，
/// 供自由自然语言指令与各类新智能任务统一复用。
/// </summary>
public sealed class SmartAgentRuntime
{
    /// <summary>
    /// 内置完成任务工具名。
    /// </summary>
    public const string ToolFinishTask = "finish_task";

    private readonly SmartAgentProfile _profile;
    private readonly ILogger _logger;
    private readonly SmartHumanTakeoverHub _hub;

    /// <summary>
    /// 创建通用 Agent 运行时。
    /// </summary>
    public SmartAgentRuntime(
        SmartAgentProfile profile,
        ILogger logger,
        SmartHumanTakeoverHub? hub = null)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hub = hub ?? SmartHumanTakeoverHub.Shared;
    }

    /// <summary>
    /// 运行通用 Agent 闭环直到调用 <c>finish_task</c>、超时、步数耗尽或取消。
    /// </summary>
    public async Task<SmartAgentRunResult> RunAsync(
        Func<int, string, SmartModelTier, CancellationToken, Task<(SmartDecision? Decision, string? RawReply, string? Error)>> decide,
        Func<SmartDecision, CancellationToken, Task<SmartToolResult>> execute,
        Action<SmartLogEntry>? log,
        CancellationToken ct,
        Func<TimeSpan>? elapsed = null,
        string? logDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(decide);
        ArgumentNullException.ThrowIfNull(execute);

        var stopwatch = elapsed == null ? Stopwatch.StartNew() : null;
        TimeSpan Elapsed() => elapsed?.Invoke() ?? stopwatch!.Elapsed;

        var maxDuration = _profile.MaxMinutes > 0 ? TimeSpan.FromMinutes(_profile.MaxMinutes) : TimeSpan.Zero;
        var maxSteps = Math.Max(1, _profile.MaxSteps);
        var guard = new SmartDuplicateActionGuard(repeatThreshold: 3);

        var steps = 0;
        var llmCalls = 0;
        var escalationCalls = 0;
        var consecutiveFailures = 0;
        var stepsWithoutProgress = 0;
        var stepsSinceLastPlanner = 0;
        var lastToolFailed = false;
        var justResumedFromHuman = false;
        string? currentPlan = null;
        string? pendingHint = null;
        SmartToolResult? lastResult = null;

        _hub.BeginRun(_profile.Goal);
        try
        {
            while (steps < maxSteps)
            {
                ct.ThrowIfCancellationRequested();

                if (maxDuration > TimeSpan.Zero && Elapsed() >= maxDuration)
                {
                    var msg = $"已达到最大运行时间 {_profile.MaxMinutes} 分钟，安全停止。";
                    _hub.EndRun(msg);
                    return new SmartAgentRunResult(false, steps > 0, msg, steps, llmCalls, escalationCalls, logDirectory, TimedOut: true);
                }

                var routingCtx = new SmartModelRoutingContext(
                    steps,
                    lastToolFailed,
                    !string.IsNullOrEmpty(pendingHint),
                    justResumedFromHuman,
                    stepsSinceLastPlanner);
                var tier = SmartModelRoutingPolicy.SelectTier(_profile.EnableDualModelRouting, routingCtx);
                if (tier == SmartModelTier.Planner)
                {
                    escalationCalls++;
                    stepsSinceLastPlanner = 0;
                }
                else
                {
                    stepsSinceLastPlanner++;
                }

                var prompt = BuildStepPrompt(steps, maxSteps, Elapsed(), currentPlan, lastResult, pendingHint, tier);
                pendingHint = null;
                justResumedFromHuman = false;

                llmCalls++;
                var (decision, rawReply, error) = await decide(steps, prompt, tier, ct).ConfigureAwait(false);
                if (decision == null)
                {
                    consecutiveFailures++;
                    lastToolFailed = true;
                    var errText = error ?? "模型未返回合法决策 JSON";
                    var replyPreview = (rawReply ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
                    if (replyPreview.Length > 500)
                    {
                        replyPreview = replyPreview[..500];
                    }

                    _logger.LogWarning("智能任务决策失败（{Count}/{Max}）：{Error}，原始回复：{Reply}",
                        consecutiveFailures, _profile.MaxConsecutiveFailures, errText, replyPreview);
                    _hub.PublishTrace(steps, "WARN", $"决策失败（{consecutiveFailures}/{_profile.MaxConsecutiveFailures}）：{errText}");
                    log?.Invoke(new SmartLogEntry(steps, $"tier={tier}", rawReply, "invalid_decision", errText, Math.Round(Elapsed().TotalSeconds, 3)));

                    if (consecutiveFailures >= _profile.MaxConsecutiveFailures)
                    {
                        var msg = $"连续 {consecutiveFailures} 次模型决策失败：{errText}";
                        _hub.EndRun(msg);
                        return new SmartAgentRunResult(false, steps > 0, msg, steps, llmCalls, escalationCalls, logDirectory);
                    }

                    pendingHint = $"上一轮回复解析失败（{errText}），请严格输出单个合法 JSON 对象。";
                    continue;
                }

                consecutiveFailures = 0;
                steps++;

                // 1. 内置完成工具
                if (string.Equals(decision.Tool, ToolFinishTask, StringComparison.Ordinal))
                {
                    var status = SmartArgumentReader.String(decision.Args, "status", "completed");
                    var summary = SmartArgumentReader.String(decision.Args, "summary", "任务已完成。");
                    var ok = !string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);
                    var partial = string.Equals(status, "partial", StringComparison.OrdinalIgnoreCase);
                    log?.Invoke(new SmartLogEntry(steps, $"tier={tier}", rawReply, $"{decision.Tool}({status})", summary, Math.Round(Elapsed().TotalSeconds, 3)));
                    _hub.EndRun(summary);
                    return new SmartAgentRunResult(ok && !partial, partial, summary, steps, llmCalls, escalationCalls, logDirectory);
                }

                // 2. 内置计划笔记更新工具
                if (string.Equals(decision.Tool, SmartAgentToolkit.ToolUpdatePlan, StringComparison.Ordinal))
                {
                    var nextPlan = SmartArgumentReader.String(decision.Args, "plan");
                    if (!string.IsNullOrWhiteSpace(nextPlan))
                    {
                        currentPlan = nextPlan;
                    }
                    lastResult = new SmartToolResult(true, "plan_updated", "计划笔记已更新。");
                    lastToolFailed = false;
                    _hub.PublishTrace(steps, "INFO", $"更新计划：{currentPlan}");
                    log?.Invoke(new SmartLogEntry(steps, $"tier={tier}", rawReply, decision.Tool, currentPlan ?? string.Empty, Math.Round(Elapsed().TotalSeconds, 3)));
                    continue;
                }

                // 3. 重复点击/往返死循环检测（命中时直接拦截执行并升级强模型纠偏）
                var argsPreview = decision.Args.Count > 0 ? decision.Args.ToString(Formatting.None) : "{}";
                var guardHint = guard.Observe(decision);
                if (!string.IsNullOrEmpty(guardHint))
                {
                    pendingHint = guardHint;
                    stepsWithoutProgress++;
                    lastToolFailed = true;
                    lastResult = new SmartToolResult(false, "suppressed_duplicate", "重复动作已被防循环守卫拦截，未实际执行。");
                    _hub.PublishTrace(steps, "WARN", $"[SUPPRESSED] 拦截重复动作 {decision.Tool}({argsPreview})，下步将升级强模型纠偏。");
                    log?.Invoke(new SmartLogEntry(
                        steps,
                        $"tier={tier}",
                        rawReply,
                        $"[SUPPRESSED] {decision.Tool}({argsPreview})",
                        "FAIL:suppressed_duplicate 重复动作已拦截",
                        Math.Round(Elapsed().TotalSeconds, 3)));
                }
                else
                {
                    // 4. 执行外部技能
                    _hub.PublishTrace(steps, "TOOL", $"[{tier}] {decision.Tool}({argsPreview})");
                    var result = await execute(decision, ct).ConfigureAwait(false)
                                 ?? new SmartToolResult(false, "null_result", "工具返回空结果");
                    lastResult = result;
                    lastToolFailed = !result.Success;

                    if (string.Equals(result.Code, "resumed_by_human", StringComparison.Ordinal)
                        || string.Equals(result.Code, "skipped_by_human", StringComparison.Ordinal))
                    {
                        justResumedFromHuman = true;
                        stepsWithoutProgress = 0;
                        guard.Reset();
                    }
                    else if (CountsAsProgress(decision.Tool, result))
                    {
                        stepsWithoutProgress = 0;
                        // 仅对导航赶路（walk_toward_objective）的 progressed 重置重复拦截，避免削弱战斗/其他工具的死循环保护
                        if (string.Equals(decision.Tool, "walk_toward_objective", StringComparison.Ordinal)
                            && string.Equals(result.Code, "progressed", StringComparison.Ordinal))
                        {
                            guard.Reset();
                        }
                    }
                    else
                    {
                        stepsWithoutProgress++;
                    }

                    log?.Invoke(new SmartLogEntry(
                        steps,
                        $"tier={tier}",
                        rawReply,
                        $"{decision.Tool}({argsPreview})",
                        $"{(result.Success ? "OK" : "FAIL")}:{result.Code} {result.Message}",
                        Math.Round(Elapsed().TotalSeconds, 3)));
                }

                // 5. 长期无进展熔断：开启 HITL 时优先请求人工接管脱困，否则直接停止
                if (stepsWithoutProgress >= _profile.MaxStepsWithoutProgress)
                {
                    if (_profile.EnableHumanTakeover)
                    {
                        _logger.LogWarning("智能任务连续 {Stalls} 步无进展，准备请求人工接管（超时 {Minutes} 分钟），最近动作：{Tool}",
                            stepsWithoutProgress, _profile.HumanTakeoverTimeoutMinutes, decision.Tool);
                        var resolution = await _hub.RequestTakeoverAsync(
                            SmartTakeoverReason.MaxStallsReached,
                            $"连续 {stepsWithoutProgress} 步未取得明显进展（最近动作：{decision.Tool}），请手动脱困后点击“继续”。",
                            steps,
                            currentPlan ?? _profile.Goal,
                            ct,
                            timeout: _profile.HumanTakeoverTimeoutMinutes > 0
                                ? TimeSpan.FromMinutes(_profile.HumanTakeoverTimeoutMinutes)
                                : null,
                            timeoutResolution: _profile.HumanTakeoverTimeoutAction).ConfigureAwait(false);

                        if (resolution == SmartTakeoverResolution.Abort)
                        {
                            var abortMsg = "用户在卡滞接管面板终止了本次任务。";
                            _hub.EndRun(abortMsg);
                            return new SmartAgentRunResult(false, steps > 0, abortMsg, steps, llmCalls, escalationCalls, logDirectory);
                        }

                        stepsWithoutProgress = 0;
                        justResumedFromHuman = true;
                        guard.Reset();
                        pendingHint = "USER_TAKEOVER_COMPLETED：玩家已手动脱困，请严格依据最新截图重新判断界面状态并继续推进。";
                    }
                    else
                    {
                        var stallMsg = $"连续 {stepsWithoutProgress} 步无进展，已触发防卡死熔断停止。";
                        _hub.EndRun(stallMsg);
                        return new SmartAgentRunResult(false, steps > 0, stallMsg, steps, llmCalls, escalationCalls, logDirectory);
                    }
                }
            }

            var limitMsg = $"已达到最大步数上限 {maxSteps} 步，安全停止。";
            _hub.EndRun(limitMsg);
            return new SmartAgentRunResult(false, steps > 0, limitMsg, steps, llmCalls, escalationCalls, logDirectory);
        }
        catch (OperationCanceledException)
        {
            _hub.EndRun("任务已取消。");
            throw;
        }
        catch (NormalEndException)
        {
            _hub.EndRun("运行环境已停止。");
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SmartAgentRuntime 执行异常");
            _hub.EndRun($"运行异常：{ex.Message}");
            return new SmartAgentRunResult(false, steps > 0, $"运行异常：{ex.Message}", steps, llmCalls, escalationCalls, logDirectory);
        }
    }

    /// <summary>
    /// 判断一次工具执行结果是否代表实质性任务进展；低层试探动作（盲移、按键、识屏、环视）或已在主界面的空返回
    /// 不清零 <c>stepsWithoutProgress</c>，防止代理陷入长时原地打转而绕过防卡死接管守卫。
    /// </summary>
    /// <param name="tool">工具名。</param>
    /// <param name="result">工具执行结果。</param>
    /// <returns>视为有效进展返回 true。</returns>
    internal static bool CountsAsProgress(string tool, SmartToolResult result)
    {
        if (!result.Success)
        {
            return false;
        }

        if (tool is "press_key" or "ocr_screen" or "scan_for_target" or "fetch_quest_playbook")
        {
            return false;
        }

        if (string.Equals(tool, "move_character", StringComparison.Ordinal))
        {
            return result.Code is "arrived_target" or "arrived" or "progressed";
        }

        if (string.Equals(tool, "wait", StringComparison.Ordinal))
        {
            return string.Equals(result.Code, "cutscene_ended", StringComparison.Ordinal);
        }

        if (string.Equals(tool, "return_main_ui", StringComparison.Ordinal))
        {
            return !string.Equals(result.Code, "already_main_ui", StringComparison.Ordinal);
        }

        return true;
    }

    private string BuildStepPrompt(
        int steps,
        int maxSteps,
        TimeSpan elapsed,
        string? currentPlan,
        SmartToolResult? lastResult,
        string? pendingHint,
        SmartModelTier tier)
    {
        var lines = new List<string>
        {
            $"任务目标：{_profile.Goal}",
            $"进度：第 {steps + 1}/{maxSteps} 步 | 已耗时 {elapsed.TotalSeconds:0}s | 路由层级：{tier}"
        };

        if (!string.IsNullOrWhiteSpace(currentPlan))
        {
            lines.Add($"当前计划笔记：{currentPlan}");
        }

        if (lastResult != null)
        {
            lines.Add($"上一步结果：{(lastResult.Success ? "成功" : "失败")} [{lastResult.Code}] {lastResult.Message}");
        }

        if (!string.IsNullOrWhiteSpace(pendingHint))
        {
            lines.Add($"【系统纠偏提示】{pendingHint}");
        }

        lines.Add("请结合附带的最新游戏截图，输出下一步单个 JSON 决策对象：{\"tool\":\"...\",\"args\":{...},\"reason\":\"...\"}。");
        return string.Join("\n", lines);
    }
}
