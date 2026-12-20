using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能酒馆挑战：在猫尾酒馆小王子处，由多模态 LLM 长会话视觉选关（优先未满 3/3 的友好对局），
/// 进入对局后调用内置「自动七圣召唤」打完牌局，并自动处理结算、战后对话与切关。
/// 服务商、地址与密钥复用“自动连招”里的 LLM 配置。
/// </summary>
[SoloTaskInfo(TaskId, "智能酒馆挑战", Description = "在猫尾酒馆由 LLM 自动挑选未满 3/3 的酒馆挑战并调用自动七圣召唤完成对战（需在自动连招卡片配置 LLM）", Group = "小游戏", Order = 515, WaitForMainUi = false)]
public class SmartTavernChallengeTask : ISoloTask<NoParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "smart_tavern_challenge";

    /// <summary>
    /// 无法继续决策时的失败原因码。
    /// </summary>
    public const string ReasonNoDecision = "no_decision";

    /// <summary>
    /// 日志中模型原始回复的最大保留长度。
    /// </summary>
    private const int MaxLoggedReplyLength = 500;

    /// <summary>
    /// 酒馆内寻路靠近小王子 + 对话选关需要一定步数，单目标无进展熔断阈值放宽至 45 步。
    /// </summary>
    private const int TavernMaxStepsWithoutProgress = 45;


    /// <summary>
    /// 本次运行使用的运行环境。
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根。
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>
    /// 创建智能酒馆挑战任务。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根。</param>
    public SmartTavernChallengeTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// 运行智能酒馆挑战：校验 LLM 与卡组策略配置 → 构建多模态长会话与技能集 → 运行选关与自动打牌循环 → 映射任务结果。
    /// 支持从猫尾酒馆主界面、小王子对话页或「酒馆挑战」面板直接启动。
    /// </summary>
    /// <param name="param">空参数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>任务执行结果。</returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        var smartConfig = _config.SmartTaskConfig;
        var tcgConfig = _config.AutoGeniusInvokationConfig;

        var modelName = smartConfig.ModelName;
        var maxMinutes = Math.Max(5, smartConfig.MaxMinutes);
        // 长会话已具备旧图剥离与滑动窗口自动压缩，酒馆挑战不硬性限制 LLM 步数，由最大场数/超时/连续失败熔断兜底
        const int maxLlmCalls = 0;
        var llmTimeoutSeconds = smartConfig.LlmTimeoutSeconds;
        var maxMatches = Math.Clamp(tcgConfig.TavernMaxMatches, 1, 50);
        var includeSerious = tcgConfig.TavernIncludeSeriousShowdown;

        // 0. 前置校验：LLM 配置与七圣召唤卡组策略均须有效，避免进场后才发现缺失
        var configError = SmartLlmClient.ValidateConfiguration(_config, modelName);
        if (configError != null)
        {
            TaskControl.Logger.LogWarning("智能酒馆挑战：LLM 配置不可用：{Error}", configError);
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{configError}");
        }

        if (!PlayTcgDuelSkill.TryResolveStrategyContent(_config, null, out var strategyName, out _, out var strategyError))
        {
            TaskControl.Logger.LogWarning("智能酒馆挑战：{Error}", strategyError);
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, strategyError);
        }

        ct.ThrowIfCancellationRequested();
        TaskControl.Logger.LogInformation(
            "→ 智能酒馆挑战，启动！（策略：{Strategy}，最多 {MaxMatches} 场，包含认真胜负：{IncludeSerious}）",
            strategyName,
            maxMatches,
            includeSerious ? "是" : "否");

        // 1. 组装通用 Computer-Use 技能集 + 原地360°扫描锁定 + 3D 走动/室内寻路 + 七圣召唤打牌技能
        var skills = SmartAgentToolkit.BuildSkills(
            new ScanForTargetSkill(),
            new WalkToTrackedNpcSkill(),
            new MoveCharacterSkill(),
            new PlayTcgDuelSkill());
        var allowedToolsList = skills.Keys
            .Concat([SmartAgentToolkit.ToolUpdatePlan, SmartTavernChallengeLoop.ToolRecordBossResult, SmartTavernChallengeLoop.ToolFinishTask])
            .ToList();
        var allowedTools = allowedToolsList.ToHashSet(StringComparer.Ordinal);
        var skillSession = new SmartSkillSession();
        var takeoverHub = App.GetService<SmartHumanTakeoverHub>() ?? SmartHumanTakeoverHub.Shared;
        takeoverHub.BeginRun($"智能酒馆挑战（策略：{strategyName}，最多 {maxMatches} 场）");
        var finalSummary = "智能酒馆挑战已结束。";

        // 独立日志目录 log/SmartTavern，避免与智能每日委托日志混写
        SmartRunLogger? runLogger = null;
        try
        {
            runLogger = new SmartRunLogger(Global.Absolute(Path.Combine("log", "SmartTavern")));
        }
        catch (Exception e)
        {
            TaskControl.Logger.LogWarning(e, "智能酒馆挑战：创建运行日志目录失败，本次运行不记录决策日志与截图");
        }

        try
        {
            SmartLlmSession llmSession;
            try
            {
                // 启用真正的 LLM 批量语义压缩，确保长会话跨多场对局不失忆、不膨胀
                llmSession = SmartLlmClient.CreateSession(
                    _config,
                    modelName,
                    SmartTavernPrompt.SystemPrompt,
                    TaskControl.Logger,
                    enableSemanticCompaction: true);
            }
            catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogWarning(e, "智能酒馆挑战：初始化 LLM 长会话失败");
                return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{e.Message}");
            }

            using var sessionScope = llmSession;
            var limits = new SmartTavernLimits(maxMatches, maxLlmCalls, maxMinutes, includeSerious, strategyName);
            var loop = new SmartTavernChallengeLoop(limits, TaskControl.Logger);

            async Task<(SmartDecision? Decision, string? RawReply)> DecideAsync(
                SmartTavernStateSnapshot snapshot,
                CancellationToken token)
            {
                // 本任务无 OCR 替代感知，始终强制截屏发送给多模态模型
                byte[]? jpeg = null;
                try
                {
                    using var ra = _runtime.CaptureToRectArea();
                    jpeg = SmartScreenshot.ToJpeg(ra);
                }
                catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(e, "智能酒馆挑战：截取决策截图失败，本轮降级为纯文本请求");
                }

                // 按 LLM 调用序号落盘，避免决策解析失败重试时覆盖上一次截图
                if (jpeg != null && runLogger != null)
                {
                    runLogger.SaveScreenshot(snapshot.LlmCallsUsed + 1, jpeg);
                }

                var userPrompt = SmartTavernPrompt.BuildUserPrompt(snapshot, allowedToolsList, jpeg != null);
                var timeout = TimeSpan.FromSeconds(Math.Max(1, llmTimeoutSeconds));
                var llmResult = await llmSession.AskAsync(userPrompt, jpeg, timeout, token).ConfigureAwait(false);
                if (llmResult.Error != null)
                {
                    TaskControl.Logger.LogWarning("智能酒馆挑战：LLM 请求失败（{Error}）", llmResult.Error);
                    return (null, Truncate(llmResult.Error, MaxLoggedReplyLength));
                }

                var decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                if (decision == null)
                {
                    TaskControl.Logger.LogWarning("智能酒馆挑战：LLM 回复无法解析为白名单工具决策");
                    llmSession.RecordSystemEvent("上一轮回复未能解析为合法 JSON 工具调用，请严格只输出白名单内的单个 JSON 对象，不要包含额外文字或代码块。");
                }

                return (decision, Truncate(llmResult.Reply, MaxLoggedReplyLength));
            }

            async Task<SmartToolResult> ExecuteSkillAsync(SmartDecision decision, CancellationToken token)
            {
                if (!skills.TryGetValue(decision.Tool, out var skill))
                {
                    return new SmartToolResult(false, "unknown_tool", $"未注册的工具：{decision.Tool}");
                }

                skillSession.LastTool = decision.Tool;
                try
                {
                    return await skill.ExecuteAsync(_runtime, _config, skillSession, decision.Args, token).ConfigureAwait(false)
                           ?? new SmartToolResult(false, "null_result", $"{decision.Tool} 返回空结果");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (NormalEndException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    TaskControl.Logger.LogWarning(e, "智能酒馆挑战：技能 {Tool} 执行异常", decision.Tool);
                    return new SmartToolResult(false, "exception", $"{decision.Tool} 执行异常：{e.Message}");
                }
            }

            Action<SmartLogEntry> logStep = entry =>
            {
                runLogger?.LogStep(entry);
                takeoverHub.PublishTrace(entry.Step, "TOOL", $"{entry.Decision} => {entry.ToolResult}");
            };

            var loopResult = await loop.RunAsync(
                DecideAsync,
                ExecuteSkillAsync,
                ct,
                recordSystemEvent: llmSession.RecordSystemEvent,
                logStep: logStep,
                maxStepsWithoutProgress: TavernMaxStepsWithoutProgress).ConfigureAwait(false);

            var summaryWithLog = runLogger == null
                ? loopResult.Summary
                : $"{loopResult.Summary}（日志：{runLogger.RunDirectory}）";
            finalSummary = summaryWithLog;
            TaskControl.Logger.LogInformation("智能酒馆挑战结束：{Summary}", summaryWithLog);

            return MapLoopResult(loopResult, summaryWithLog);
        }
        finally
        {
            takeoverHub.EndRun(finalSummary);
            runLogger?.Dispose();
        }
    }

    /// <summary>
    /// 将循环结果映射为 SoloTask 统一返回结果。
    /// </summary>
    /// <param name="result">循环运行结果。</param>
    /// <param name="message">面向用户的总结文本。</param>
    /// <returns>任务结果。</returns>
    internal static SoloTaskResult MapLoopResult(SmartTavernLoopResult result, string message)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Outcome switch
        {
            SmartTavernLoopOutcome.Completed => SoloTaskResult.Success(message),
            SmartTavernLoopOutcome.MaxMatchesReached => SoloTaskResult.Success(message),
            SmartTavernLoopOutcome.LimitReached => result.MatchesPlayed > 0
                ? SoloTaskResult.Partial(SoloTaskReasons.LimitReached, message)
                : SoloTaskResult.Failed(SoloTaskReasons.LimitReached, message),
            _ => result.MatchesSucceeded > 0
                ? SoloTaskResult.Partial(ReasonNoDecision, message)
                : SoloTaskResult.Failed(ReasonNoDecision, message),
        };
    }

    /// <summary>
    /// 截断过长的回复或错误说明，避免日志单行过大。
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <param name="maxLength">最大保留长度。</param>
    /// <returns>截断后的文本。</returns>
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= maxLength ? text : text[..maxLength] + "...";
    }
}
