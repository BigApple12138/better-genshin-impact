using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能酒馆挑战的结束状态。
/// </summary>
public enum SmartTavernLoopOutcome
{
    /// <summary>
    /// 所有可见酒馆挑战已完成，或已无未满星可挑战关卡。
    /// </summary>
    Completed,

    /// <summary>
    /// 达到本轮设定的最大对局场数上限。
    /// </summary>
    MaxMatchesReached,

    /// <summary>
    /// 达到总步数、LLM 次数或运行时间上限。
    /// </summary>
    LimitReached,

    /// <summary>
    /// 连续无法解析/获取有效决策，或模型判定卡死无法继续。
    /// </summary>
    NoDecision,
}

/// <summary>
/// 智能酒馆挑战循环的运行限制配置。
/// </summary>
/// <param name="MaxMatches">单轮最多自动打牌场数。</param>
/// <param name="MaxLlmCalls">单轮最大 LLM 调用次数；小于等于 0 表示不限制（依赖长会话自动压缩与场数/超时/熔断兜底）。</param>
/// <param name="MaxMinutes">单轮最长运行分钟数。</param>
/// <param name="IncludeSeriousShowdown">是否允许在友好对局外挑战认真胜负。</param>
/// <param name="StrategyName">当前配置的七圣召唤策略名。</param>
public sealed record SmartTavernLimits(
    int MaxMatches,
    int MaxLlmCalls,
    int MaxMinutes,
    bool IncludeSeriousShowdown,
    string StrategyName);

/// <summary>
/// 发送给 LLM 的当前酒馆挑战状态快照。
/// </summary>
public sealed class SmartTavernStateSnapshot
{
    /// <summary>
    /// 当前使用的卡组策略名。
    /// </summary>
    [JsonProperty("strategy_name")]
    public string StrategyName { get; init; } = string.Empty;

    /// <summary>
    /// 是否包含高难度的「认真胜负」。
    /// </summary>
    [JsonProperty("include_serious_showdown")]
    public bool IncludeSeriousShowdown { get; init; }

    /// <summary>
    /// 本轮已启动自动打牌的场数。
    /// </summary>
    [JsonProperty("matches_played")]
    public int MatchesPlayed { get; init; }

    /// <summary>
    /// 本轮允许的最大自动打牌场数。
    /// </summary>
    [JsonProperty("max_matches")]
    public int MaxMatches { get; init; }

    /// <summary>
    /// 本轮自动打牌正常结束的场数。
    /// </summary>
    [JsonProperty("matches_succeeded")]
    public int MatchesSucceeded { get; init; }

    /// <summary>
    /// 已记录完成的 Boss 名称列表。
    /// </summary>
    [JsonProperty("completed_bosses")]
    public List<string> CompletedBosses { get; init; } = [];

    /// <summary>
    /// 已记录跳过的 Boss 名称列表。
    /// </summary>
    [JsonProperty("skipped_bosses")]
    public List<string> SkippedBosses { get; init; } = [];

    /// <summary>
    /// 已执行的决策步数。
    /// </summary>
    [JsonProperty("steps_used")]
    public int StepsUsed { get; init; }

    /// <summary>
    /// 已消耗的 LLM 决策次数。
    /// </summary>
    [JsonProperty("llm_calls_used")]
    public int LlmCallsUsed { get; init; }

    /// <summary>
    /// 本轮允许的最大 LLM 调用次数；为 null 表示不限制。
    /// </summary>
    [JsonProperty("max_llm_calls", NullValueHandling = NullValueHandling.Ignore)]
    public int? MaxLlmCalls { get; init; }

    /// <summary>
    /// 已运行秒数。
    /// </summary>
    [JsonProperty("elapsed_seconds")]
    public double ElapsedSeconds { get; init; }

    /// <summary>
    /// 本轮最长允许分钟数。
    /// </summary>
    [JsonProperty("max_minutes")]
    public int MaxMinutes { get; init; }

    /// <summary>
    /// 上一步执行的工具名。
    /// </summary>
    [JsonProperty("last_tool")]
    public string? LastTool { get; init; }

    /// <summary>
    /// 上一步工具的执行结果。
    /// </summary>
    [JsonProperty("last_tool_result")]
    public SmartToolResult? LastToolResult { get; init; }

    /// <summary>
    /// 最近执行的动作摘要（最多 10 条）。
    /// </summary>
    [JsonProperty("recent_actions")]
    public List<string> RecentActions { get; init; } = [];

    /// <summary>
    /// Agent 自己维护的当前工作计划与观察笔记。
    /// </summary>
    [JsonProperty("current_plan", NullValueHandling = NullValueHandling.Ignore)]
    public string? CurrentPlan { get; init; }
}

/// <summary>
/// 智能酒馆挑战循环的最终运行结果。
/// </summary>
/// <param name="Outcome">结束状态。</param>
/// <param name="Summary">面向用户的中文总结。</param>
/// <param name="MatchesPlayed">本轮自动打牌场数。</param>
/// <param name="MatchesSucceeded">本轮自动打牌正常结束场数。</param>
/// <param name="StepsUsed">已执行总步数。</param>
/// <param name="LlmCallsUsed">已调用 LLM 次数。</param>
/// <param name="CompletedBosses">已记录完成的 Boss 列表。</param>
/// <param name="SkippedBosses">已记录跳过的 Boss 列表。</param>
public sealed record SmartTavernLoopResult(
    SmartTavernLoopOutcome Outcome,
    string Summary,
    int MatchesPlayed,
    int MatchesSucceeded,
    int StepsUsed,
    int LlmCallsUsed,
    IReadOnlyList<string> CompletedBosses,
    IReadOnlyList<string> SkippedBosses);

/// <summary>
/// 智能酒馆挑战的核心决策与执行循环（纯逻辑，不直接依赖截图/输入设备，便于单元测试）。
/// </summary>
public sealed class SmartTavernChallengeLoop
{
    /// <summary>
    /// 记录 Boss 战果/跳过名单的内置控制工具名。
    /// </summary>
    public const string ToolRecordBossResult = "record_boss_result";

    /// <summary>
    /// 结束智能酒馆挑战任务的内置控制工具名。
    /// </summary>
    public const string ToolFinishTask = "finish_task";

    /// <summary>
    /// 自动打牌工具名。
    /// </summary>
    public const string ToolPlayTcgDuel = "play_tcg_duel";

    /// <summary>
    /// 连续决策解析/请求失败达到该次数时停止循环，避免空转。
    /// </summary>
    private const int MaxConsecutiveDecisionFailures = 3;

    /// <summary>
    /// 状态快照中保留的最近动作最大条数。
    /// </summary>
    private const int MaxRecentActions = 10;

    /// <summary>
    /// 达到最大场数后，最多允许额外执行的战后结算清理步数。
    /// </summary>
    private const int MaxPostLimitCleanupSteps = 2;

    /// <summary>
    /// 决策请求或解析失败后的重试退避时间，避免接口瞬时抖动立即耗尽连续失败预算。
    /// </summary>
    private static readonly TimeSpan DecisionFailureBackoff = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 默认无实质进展（既未启动新对局也未记录 Boss 进度）的最大连续步数，超过后熔断防空转烧费。
    /// </summary>
    public const int DefaultMaxStepsWithoutProgress = 25;

    /// <summary>
    /// 运行限制配置。
    /// </summary>
    private readonly SmartTavernLimits _limits;

    /// <summary>
    /// 日志器。
    /// </summary>
    private readonly ILogger _logger;

    /// <summary>
    /// 日志与总结中显示的任务名（如「智能酒馆挑战」或「智能七日历练」）。
    /// </summary>
    private readonly string _taskDisplayName;

    /// <summary>
    /// 记录目标战果的内置工具名（如 record_boss_result 或 record_guest_result）。
    /// </summary>
    private readonly string _recordToolName;

    /// <summary>
    /// 记录目标战果工具的目标参数名（如 boss 或 guest）。
    /// </summary>
    private readonly string _recordTargetArgName;

    /// <summary>
    /// 日志与提示中显示的目标类别名（如 Boss 或 来客）。
    /// </summary>
    private readonly string _targetDisplayName;

    /// <summary>
    /// 创建智能七圣召唤挑战循环。
    /// </summary>
    /// <param name="limits">运行限制配置。</param>
    /// <param name="logger">日志器。</param>
    /// <param name="taskDisplayName">任务显示名称，默认「智能酒馆挑战」。</param>
    /// <param name="recordToolName">记录目标结果的工具名，默认 record_boss_result。</param>
    /// <param name="recordTargetArgName">记录目标结果的参数名，默认 boss。</param>
    /// <param name="targetDisplayName">目标类别显示名，默认 Boss。</param>
    public SmartTavernChallengeLoop(
        SmartTavernLimits limits,
        ILogger logger,
        string taskDisplayName = "智能酒馆挑战",
        string recordToolName = ToolRecordBossResult,
        string recordTargetArgName = "boss",
        string targetDisplayName = "Boss")
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _taskDisplayName = string.IsNullOrWhiteSpace(taskDisplayName) ? "智能酒馆挑战" : taskDisplayName;
        _recordToolName = string.IsNullOrWhiteSpace(recordToolName) ? ToolRecordBossResult : recordToolName;
        _recordTargetArgName = string.IsNullOrWhiteSpace(recordTargetArgName) ? "boss" : recordTargetArgName;
        _targetDisplayName = string.IsNullOrWhiteSpace(targetDisplayName) ? "Boss" : targetDisplayName;
    }

    /// <summary>
    /// 运行智能酒馆挑战决策循环。
    /// </summary>
    /// <param name="decideAsync">根据当前状态快照获取 LLM 决策的回调。</param>
    /// <param name="executeSkillAsync">执行游戏技能的回调（不包含内置控制工具）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="recordSystemEvent">可选的系统事件回调，用于在关键里程碑提醒长会话。</param>
    /// <param name="logStep">可选的单步日志落盘回调。</param>
    /// <param name="elapsedProvider">可选的耗时提供器（测试注入）。</param>
    /// <returns>循环最终运行结果。</returns>
    public async Task<SmartTavernLoopResult> RunAsync(
        Func<SmartTavernStateSnapshot, CancellationToken, Task<(SmartDecision? Decision, string? RawReply)>> decideAsync,
        Func<SmartDecision, CancellationToken, Task<SmartToolResult>> executeSkillAsync,
        CancellationToken ct,
        Action<string>? recordSystemEvent = null,
        Action<SmartLogEntry>? logStep = null,
        Func<TimeSpan>? elapsedProvider = null,
        Func<TimeSpan, CancellationToken, Task>? retryDelayAsync = null,
        int maxStepsWithoutProgress = DefaultMaxStepsWithoutProgress)
    {
        ArgumentNullException.ThrowIfNull(decideAsync);
        ArgumentNullException.ThrowIfNull(executeSkillAsync);

        var maxMatches = Math.Max(1, _limits.MaxMatches);
        var maxLlmCalls = _limits.MaxLlmCalls;
        var maxMinutes = Math.Max(0, _limits.MaxMinutes);
        var stopwatch = Stopwatch.StartNew();
        TimeSpan GetElapsed() => elapsedProvider?.Invoke() ?? stopwatch.Elapsed;

        var completedBosses = new List<string>();
        var skippedBosses = new List<string>();
        var recordedBossHistory = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recentActions = new List<string>();
        var matchesPlayed = 0;
        var matchesSucceeded = 0;
        var stepsUsed = 0;
        var llmCallsUsed = 0;
        var consecutiveFailures = 0;
        var consecutiveDuelFailures = 0;
        var postLimitCleanupSteps = 0;
        var stepsWithoutProgress = 0;
        var duplicateGuard = new SmartDuplicateActionGuard();
        string? currentPlan = null;
        string? lastTool = null;
        SmartToolResult? lastResult = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var elapsed = GetElapsed();
            if (maxMinutes > 0 && elapsed >= TimeSpan.FromMinutes(maxMinutes))
            {
                var summary = $"已达到最长运行时间上限（{maxMinutes} 分钟），本轮共打牌 {matchesPlayed} 场（正常结束 {matchesSucceeded} 场）";
                _logger.LogInformation("{Task}：{Summary}", _taskDisplayName, summary);
                return BuildResult(SmartTavernLoopOutcome.LimitReached, summary, matchesPlayed, matchesSucceeded,
                    stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
            }

            if (maxLlmCalls > 0 && llmCallsUsed >= maxLlmCalls)
            {
                var summary = $"已达到 LLM 决策次数上限（{maxLlmCalls} 次），本轮共打牌 {matchesPlayed} 场（正常结束 {matchesSucceeded} 场）";
                _logger.LogInformation("{Task}：{Summary}", _taskDisplayName, summary);
                return BuildResult(SmartTavernLoopOutcome.LimitReached, summary, matchesPlayed, matchesSucceeded,
                    stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
            }

            if (matchesPlayed >= maxMatches && postLimitCleanupSteps >= MaxPostLimitCleanupSteps)
            {
                var summary = $"已达到本轮最大挑战场数上限（{matchesPlayed}/{maxMatches} 场，正常结束 {matchesSucceeded} 场）";
                _logger.LogInformation("{Task}：{Summary}", _taskDisplayName, summary);
                return BuildResult(SmartTavernLoopOutcome.MaxMatchesReached, summary, matchesPlayed, matchesSucceeded,
                    stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
            }

            if (maxStepsWithoutProgress > 0 && stepsWithoutProgress >= maxStepsWithoutProgress)
            {
                var summary = $"连续 {stepsWithoutProgress} 步未进入新牌局或推进 {_targetDisplayName} 进度，判定界面卡死并停止（已完成 {matchesSucceeded}/{matchesPlayed} 场）";
                _logger.LogWarning("{Task}：{Summary}", _taskDisplayName, summary);
                return BuildResult(SmartTavernLoopOutcome.NoDecision, summary, matchesPlayed, matchesSucceeded,
                    stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
            }

            var snapshot = new SmartTavernStateSnapshot
            {
                StrategyName = _limits.StrategyName,
                IncludeSeriousShowdown = _limits.IncludeSeriousShowdown,
                MatchesPlayed = matchesPlayed,
                MaxMatches = maxMatches,
                MatchesSucceeded = matchesSucceeded,
                CompletedBosses = [.. completedBosses],
                SkippedBosses = [.. skippedBosses],
                StepsUsed = stepsUsed,
                LlmCallsUsed = llmCallsUsed,
                MaxLlmCalls = maxLlmCalls > 0 ? maxLlmCalls : null,
                ElapsedSeconds = Math.Round(Math.Max(0d, elapsed.TotalSeconds), 2),
                MaxMinutes = maxMinutes,
                LastTool = lastTool,
                LastToolResult = lastResult,
                RecentActions = [.. recentActions],
                CurrentPlan = currentPlan,
            };

            llmCallsUsed++;
            var (decision, rawReply) = await decideAsync(snapshot, ct).ConfigureAwait(false);
            if (decision == null)
            {
                consecutiveFailures++;
                logStep?.Invoke(new SmartLogEntry(
                    stepsUsed + 1,
                    $"matches={matchesPlayed}/{maxMatches}, completed={completedBosses.Count}, skipped={skippedBosses.Count}",
                    rawReply,
                    null,
                    $"decision_failed({consecutiveFailures}/{MaxConsecutiveDecisionFailures})",
                    snapshot.ElapsedSeconds));

                if (consecutiveFailures >= MaxConsecutiveDecisionFailures)
                {
                    var summary = $"连续 {consecutiveFailures} 次未能获得有效 LLM 决策，任务停止（已完成 {matchesSucceeded}/{matchesPlayed} 场）";
                    _logger.LogWarning("{Task}：{Summary}", _taskDisplayName, summary);
                    return BuildResult(SmartTavernLoopOutcome.NoDecision, summary, matchesPlayed, matchesSucceeded,
                        stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
                }

                var delayAsync = retryDelayAsync ?? Task.Delay;
                await delayAsync(DecisionFailureBackoff, ct).ConfigureAwait(false);
                continue;
            }

            consecutiveFailures = 0;
            stepsUsed++;

            // 1. 显式结束工具
            if (string.Equals(decision.Tool, ToolFinishTask, StringComparison.Ordinal))
            {
                var reasonCode = SmartArgumentReader.String(decision.Args, "reason") ?? "all_completed";
                var modelSummary = SmartArgumentReader.String(decision.Args, "summary");
                var summary = string.IsNullOrWhiteSpace(modelSummary)
                    ? $"{_taskDisplayName}结束（{reasonCode}）：本轮共打牌 {matchesPlayed} 场（正常结束 {matchesSucceeded} 场），完成 {completedBosses.Count} 个{_targetDisplayName}，跳过 {skippedBosses.Count} 个{_targetDisplayName}"
                    : modelSummary;

                logStep?.Invoke(new SmartLogEntry(
                    stepsUsed,
                    $"matches={matchesPlayed}/{maxMatches}, completed={completedBosses.Count}, skipped={skippedBosses.Count}",
                    rawReply,
                    FormatDecision(decision),
                    $"finish_task:{reasonCode}",
                    Math.Round(Math.Max(0d, GetElapsed().TotalSeconds), 2)));

                var outcome = string.Equals(reasonCode, "stuck", StringComparison.OrdinalIgnoreCase)
                    ? SmartTavernLoopOutcome.NoDecision
                    : (matchesPlayed >= maxMatches
                        ? SmartTavernLoopOutcome.MaxMatchesReached
                        : SmartTavernLoopOutcome.Completed);

                _logger.LogInformation("{Task}：{Summary}", _taskDisplayName, summary);
                return BuildResult(outcome, summary, matchesPlayed, matchesSucceeded,
                    stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
            }

            // 1.5 更新 Agent 自我维护的工作计划（长会话压缩时可保留关键计划）
            if (string.Equals(decision.Tool, SmartAgentToolkit.ToolUpdatePlan, StringComparison.Ordinal))
            {
                var planText = SmartArgumentReader.String(decision.Args, "plan");
                if (string.IsNullOrWhiteSpace(planText))
                {
                    lastResult = new SmartToolResult(false, "invalid_args", "update_plan 缺少 plan 文本");
                }
                else
                {
                    currentPlan = planText.Length <= 400 ? planText : planText[..400] + "...";
                    lastResult = new SmartToolResult(true, "plan_updated", "已更新工作计划");
                    _logger.LogInformation("{Task}：更新计划 -> {Plan}", _taskDisplayName, currentPlan);
                }

                lastTool = decision.Tool;
                stepsWithoutProgress++;
                if (matchesPlayed >= maxMatches)
                {
                    postLimitCleanupSteps++;
                }

                AppendRecentAction(recentActions, $"update_plan -> {lastResult.Code}");
                logStep?.Invoke(new SmartLogEntry(
                    stepsUsed,
                    $"matches={matchesPlayed}/{maxMatches}, completed={completedBosses.Count}, skipped={skippedBosses.Count}",
                    rawReply,
                    FormatDecision(decision),
                    $"{lastResult.Code}: {lastResult.Message}",
                    Math.Round(Math.Max(0d, GetElapsed().TotalSeconds), 2)));
                continue;
            }

            // 2. 记录目标（Boss / 来客）战果或跳过名单
            if (string.Equals(decision.Tool, _recordToolName, StringComparison.Ordinal))
            {
                var boss = SmartArgumentReader.String(decision.Args, _recordTargetArgName)
                    ?? SmartArgumentReader.String(decision.Args, "boss")
                    ?? SmartArgumentReader.String(decision.Args, "guest");
                var bossOutcome = SmartArgumentReader.String(decision.Args, "outcome") ?? "completed";
                var note = SmartArgumentReader.String(decision.Args, "note") ?? string.Empty;

                if (string.IsNullOrWhiteSpace(boss))
                {
                    lastResult = new SmartToolResult(false, "invalid_args", $"{_recordToolName} 缺少 {_recordTargetArgName} 名称");
                    stepsWithoutProgress++;
                    var invalidNudge = duplicateGuard.Observe(decision);
                    if (invalidNudge != null)
                    {
                        recordSystemEvent?.Invoke(invalidNudge);
                    }
                }
                else
                {
                    var trimmedBoss = boss.Trim();
                    var isFirstRecord = recordedBossHistory.Add(trimmedBoss);
                    bool changed;
                    if (string.Equals(bossOutcome, "skipped", StringComparison.OrdinalIgnoreCase))
                    {
                        var removed = RemoveMatching(completedBosses, trimmedBoss);
                        var added = AddUnique(skippedBosses, trimmedBoss);
                        changed = removed || added;
                        lastResult = changed
                            ? new SmartToolResult(true, "target_skipped", $"已将「{trimmedBoss}」加入跳过名单{(string.IsNullOrWhiteSpace(note) ? "" : "：" + note)}")
                            : new SmartToolResult(true, "already_recorded", $"「{trimmedBoss}」已在跳过名单中，无需重复记录");
                    }
                    else
                    {
                        var removed = RemoveMatching(skippedBosses, trimmedBoss);
                        var added = AddUnique(completedBosses, trimmedBoss);
                        changed = removed || added;
                        lastResult = changed
                            ? new SmartToolResult(true, "target_completed", $"已记录完成「{trimmedBoss}」{(string.IsNullOrWhiteSpace(note) ? "" : "：" + note)}")
                            : new SmartToolResult(true, "already_recorded", $"「{trimmedBoss}」已在完成名单中，无需重复记录");
                    }

                    if (changed)
                    {
                        _logger.LogInformation("{Task}：{Detail}", _taskDisplayName, lastResult.Message);
                    }

                    // 仅首次记录某 Boss 时重置无进展计数；重复记录或反复在 completed/skipped 之间切换不重置，防止绕过卡死熔断
                    if (isFirstRecord)
                    {
                        consecutiveDuelFailures = 0;
                        stepsWithoutProgress = 0;
                        duplicateGuard.Reset();
                    }
                    else
                    {
                        stepsWithoutProgress++;
                        var repeatNudge = duplicateGuard.Observe(decision);
                        if (repeatNudge != null)
                        {
                            recordSystemEvent?.Invoke(repeatNudge);
                        }
                    }
                }

                lastTool = decision.Tool;
                AppendRecentAction(recentActions, $"{decision.Tool}({boss ?? "?"}:{bossOutcome}) -> {lastResult.Code}");
                logStep?.Invoke(new SmartLogEntry(
                    stepsUsed,
                    $"matches={matchesPlayed}/{maxMatches}, completed={completedBosses.Count}, skipped={skippedBosses.Count}",
                    rawReply,
                    FormatDecision(decision),
                    $"{lastResult.Code}: {lastResult.Message}",
                    Math.Round(Math.Max(0d, GetElapsed().TotalSeconds), 2)));

                if (matchesPlayed >= maxMatches)
                {
                    postLimitCleanupSteps++;
                }

                continue;
            }

            // 3. 达到最大场数上限时，禁止继续开启新牌局，直接正常收尾
            if (matchesPlayed >= maxMatches && string.Equals(decision.Tool, ToolPlayTcgDuel, StringComparison.Ordinal))
            {
                var summary = $"已达到本轮最大挑战场数上限（{matchesPlayed}/{maxMatches} 场，正常结束 {matchesSucceeded} 场）";
                _logger.LogInformation("{Task}：{Summary}", _taskDisplayName, summary);
                return BuildResult(SmartTavernLoopOutcome.MaxMatchesReached, summary, matchesPlayed, matchesSucceeded,
                    stepsUsed, llmCallsUsed, completedBosses, skippedBosses);
            }

            // 4. 执行普通游戏技能
            _logger.LogInformation("{Task}：第 {Step} 步 -> {Tool}（{Reason}）",
                _taskDisplayName, stepsUsed, decision.Tool, decision.Reason ?? "无说明");

            lastTool = decision.Tool;
            lastResult = await executeSkillAsync(decision, ct).ConfigureAwait(false);

            var duplicateNudge = duplicateGuard.Observe(decision);
            if (duplicateNudge != null)
            {
                _logger.LogWarning("{Task}：检测到连续重复或往返死循环动作，已向长会话注入自纠偏提示", _taskDisplayName);
                recordSystemEvent?.Invoke(duplicateNudge);
            }

            if (string.Equals(decision.Tool, ToolPlayTcgDuel, StringComparison.Ordinal))
            {
                matchesPlayed++;
                stepsWithoutProgress = 0;
                duplicateGuard.Reset();
                if (lastResult.Success)
                {
                    matchesSucceeded++;
                    consecutiveDuelFailures = 0;
                }
                else
                {
                    consecutiveDuelFailures++;
                    if (consecutiveDuelFailures >= 2)
                    {
                        recordSystemEvent?.Invoke($"自动打牌已连续失败或超时 2 次，建议退出当前对局并用 {_recordToolName}(outcome=\"skipped\") 跳过当前{_targetDisplayName}，切换到下一个目标。");
                    }
                }

                if (matchesPlayed >= maxMatches)
                {
                    recordSystemEvent?.Invoke($"本轮已达到最大挑战场数上限（{matchesPlayed}/{maxMatches} 场），请处理完当前结算画面后调用 finish_task 结束任务。");
                }
            }
            else
            {
                stepsWithoutProgress++;
                if (matchesPlayed >= maxMatches)
                {
                    postLimitCleanupSteps++;
                }
            }

            AppendRecentAction(recentActions, $"{decision.Tool} -> {(lastResult.Success ? "ok" : "fail")}:{lastResult.Code}");
            logStep?.Invoke(new SmartLogEntry(
                stepsUsed,
                $"matches={matchesPlayed}/{maxMatches}, completed={completedBosses.Count}, skipped={skippedBosses.Count}",
                rawReply,
                FormatDecision(decision),
                $"{(lastResult.Success ? "ok" : "fail")}({lastResult.Code}): {lastResult.Message}",
                Math.Round(Math.Max(0d, GetElapsed().TotalSeconds), 2)));
        }
    }

    /// <summary>
    /// 向列表追加去重后的条目。
    /// </summary>
    /// <param name="list">目标列表。</param>
    /// <param name="item">条目文本。</param>
    /// <returns>若实际新增了条目则返回 true，否则返回 false。</returns>
    private static bool AddUnique(List<string> list, string item)
    {
        var trimmed = item.Trim();
        if (!list.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(trimmed);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 从列表中移除指定名称（忽略首尾空白与大小写），保持完成与跳过名单互斥。
    /// </summary>
    /// <param name="list">目标列表。</param>
    /// <param name="item">要移除的条目文本。</param>
    /// <returns>若实际移除了至少一条则返回 true，否则返回 false。</returns>
    private static bool RemoveMatching(List<string> list, string item)
    {
        var trimmed = item.Trim();
        return list.RemoveAll(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)) > 0;
    }

    /// <summary>
    /// 追加一条最近动作摘要并保持固定窗口上限。
    /// </summary>
    /// <param name="recentActions">最近动作列表。</param>
    /// <param name="entry">单行动作摘要。</param>
    private static void AppendRecentAction(List<string> recentActions, string entry)
    {
        recentActions.Add(entry);
        if (recentActions.Count > MaxRecentActions)
        {
            recentActions.RemoveRange(0, recentActions.Count - MaxRecentActions);
        }
    }

    /// <summary>
    /// 格式化决策摘要用于日志落盘。
    /// </summary>
    /// <param name="decision">模型决策。</param>
    /// <returns>单行决策摘要。</returns>
    private static string FormatDecision(SmartDecision decision)
    {
        var argsText = decision.Args.Count > 0 ? decision.Args.ToString(Formatting.None) : "{}";
        return string.IsNullOrWhiteSpace(decision.Reason)
            ? $"{decision.Tool}({argsText})"
            : $"{decision.Tool}({argsText}) | {decision.Reason}";
    }

    /// <summary>
    /// 组装循环最终结果对象。
    /// </summary>
    private static SmartTavernLoopResult BuildResult(
        SmartTavernLoopOutcome outcome,
        string summary,
        int matchesPlayed,
        int matchesSucceeded,
        int stepsUsed,
        int llmCallsUsed,
        List<string> completedBosses,
        List<string> skippedBosses)
    {
        return new SmartTavernLoopResult(
            outcome,
            summary,
            matchesPlayed,
            matchesSucceeded,
            stepsUsed,
            llmCallsUsed,
            completedBosses.AsReadOnly(),
            skippedBosses.AsReadOnly());
    }
}
