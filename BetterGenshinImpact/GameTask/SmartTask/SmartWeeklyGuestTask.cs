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
/// 智能七日历练（猫尾酒馆每周来客挑战）：在猫尾酒馆内由多模态 LLM 长会话查看「七日历练」4 位来客、
/// 点击「追踪」后调用室内闭环寻路技能（walk_to_tracked_npc + move_character 绕障）找到目标 NPC，
/// 核对 F 提示名称发起对话进入牌局并调用内置「自动七圣召唤」完成对战。
/// </summary>
[SoloTaskInfo(TaskId, "智能七日历练", Description = "在猫尾酒馆自动追踪「七日历练」来客、室内寻路至对应 NPC 对话并调用自动七圣召唤完成对战（需在自动连招卡片配置 LLM）", Group = "小游戏", Order = 516, WaitForMainUi = false)]
public class SmartWeeklyGuestTask : ISoloTask<NoParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "smart_weekly_guest";

    /// <summary>
    /// 记录来客战果的内置工具名。
    /// </summary>
    public const string ToolRecordGuestResult = "record_guest_result";

    /// <summary>
    /// 每周七日历练默认最多挑战 6 场（4 位来客 + 预留 2 场失败重试空间，4 人打完后由 finish_task 立即结束）。
    /// </summary>
    private const int DefaultWeeklyMaxMatches = 6;

    /// <summary>
    /// 室内寻路含绕障与菜单交互步骤较多，单目标无进展熔断阈值放宽至 35 步。
    /// </summary>
    private const int WeeklyMaxStepsWithoutProgress = 35;

    /// <summary>
    /// 日志中模型原始回复的最大保留长度。
    /// </summary>
    private const int MaxLoggedReplyLength = 500;

    /// <summary>
    /// 本次运行使用的运行环境。
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根。
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>
    /// 创建智能七日历练任务。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根。</param>
    public SmartWeeklyGuestTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <summary>
    /// 运行智能七日历练：校验 LLM 与卡组策略 → 构建带室内寻路与微调移动的多模态长会话 → 自动追踪寻路打完 4 位每周来客。
    /// 支持从「七日历练」面板或猫尾酒馆室内直接启动。
    /// </summary>
    /// <param name="param">空参数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>任务执行结果。</returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        var smartConfig = _config.SmartTaskConfig;
        var tcgConfig = _config.AutoGeniusInvokationConfig;

        var modelName = smartConfig.ModelName;
        // 七日历练单场打牌耗时较长，不设硬性总时长与 LLM 步数上限，由最大场数/无进展熔断/手动停止兜底
        const int maxMinutes = 0;
        const int maxLlmCalls = 0;
        var llmTimeoutSeconds = smartConfig.LlmTimeoutSeconds;
        var maxMatches = Math.Clamp(Math.Min(DefaultWeeklyMaxMatches, Math.Max(1, tcgConfig.TavernMaxMatches)), 1, 10);

        // 0. 前置校验：LLM 配置与七圣召唤卡组策略均须有效
        var configError = SmartLlmClient.ValidateConfiguration(_config, modelName);
        if (configError != null)
        {
            TaskControl.Logger.LogWarning("智能七日历练：LLM 配置不可用：{Error}", configError);
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{configError}");
        }

        if (!PlayTcgDuelSkill.TryResolveStrategyContent(_config, null, out var strategyName, out _, out var strategyError))
        {
            TaskControl.Logger.LogWarning("智能七日历练：{Error}", strategyError);
            return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, strategyError);
        }

        ct.ThrowIfCancellationRequested();
        TaskControl.Logger.LogInformation(
            "→ 智能七日历练，启动！（策略：{Strategy}，最多 {MaxMatches} 场）",
            strategyName,
            maxMatches);

        // 1. 组装通用 Computer-Use 技能集 + 原地360°扫描锁定 + 室内追踪寻路 + 3D 微调移动 + 七圣召唤自动打牌
        var skills = SmartAgentToolkit.BuildSkills(
            new ScanForTargetSkill(),
            new WalkToTrackedNpcSkill(),
            new MoveCharacterSkill(),
            new PlayTcgDuelSkill());

        var allowedToolsList = skills.Keys
            .Concat([SmartAgentToolkit.ToolUpdatePlan, ToolRecordGuestResult, SmartTavernChallengeLoop.ToolFinishTask])
            .ToList();
        var allowedTools = allowedToolsList.ToHashSet(StringComparer.Ordinal);
        var skillSession = new SmartSkillSession();
        var takeoverHub = App.GetService<SmartHumanTakeoverHub>() ?? SmartHumanTakeoverHub.Shared;
        takeoverHub.BeginRun($"智能七日历练（策略：{strategyName}，最多 {maxMatches} 场）");
        var finalSummary = "智能七日历练已结束。";

        // 独立日志目录 log/SmartWeeklyGuest
        SmartRunLogger? runLogger = null;
        try
        {
            runLogger = new SmartRunLogger(Global.Absolute(Path.Combine("log", "SmartWeeklyGuest")));
        }
        catch (Exception e)
        {
            TaskControl.Logger.LogWarning(e, "智能七日历练：创建运行日志目录失败，本次运行不记录决策日志与截图");
        }

        try
        {
            SmartLlmSession llmSession;
            try
            {
                llmSession = SmartLlmClient.CreateSession(
                    _config,
                    modelName,
                    SmartWeeklyGuestPrompt.SystemPrompt,
                    TaskControl.Logger,
                    enableSemanticCompaction: true);
            }
            catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogWarning(e, "智能七日历练：初始化 LLM 长会话失败");
                return SoloTaskResult.Failed(SoloTaskReasons.InvalidParameter, $"LLM 配置不可用：{e.Message}");
            }

            using var sessionScope = llmSession;
            var limits = new SmartTavernLimits(maxMatches, maxLlmCalls, maxMinutes, IncludeSeriousShowdown: false, strategyName);
            var loop = new SmartTavernChallengeLoop(
                limits,
                TaskControl.Logger,
                taskDisplayName: "智能七日历练",
                recordToolName: ToolRecordGuestResult,
                recordTargetArgName: "guest",
                targetDisplayName: "来客");

            async Task<(SmartDecision? Decision, string? RawReply)> DecideAsync(
                SmartTavernStateSnapshot snapshot,
                CancellationToken token)
            {
                byte[]? jpeg = null;
                try
                {
                    using var ra = _runtime.CaptureToRectArea();
                    jpeg = SmartScreenshot.ToJpeg(ra);
                }
                catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(e, "智能七日历练：截取决策截图失败，本轮降级为纯文本请求");
                }

                if (jpeg != null && runLogger != null)
                {
                    runLogger.SaveScreenshot(snapshot.LlmCallsUsed + 1, jpeg);
                }

                var userPrompt = SmartWeeklyGuestPrompt.BuildUserPrompt(snapshot, allowedToolsList, jpeg != null);
                var timeout = TimeSpan.FromSeconds(Math.Max(1, llmTimeoutSeconds));
                var llmResult = await llmSession.AskAsync(userPrompt, jpeg, timeout, token).ConfigureAwait(false);
                if (llmResult.Error != null)
                {
                    TaskControl.Logger.LogWarning("智能七日历练：LLM 请求失败（{Error}）", llmResult.Error);
                    return (null, Truncate(llmResult.Error, MaxLoggedReplyLength));
                }

                var decision = SmartDecisionParser.Parse(llmResult.Reply, allowedTools);
                if (decision == null)
                {
                    TaskControl.Logger.LogWarning("智能七日历练：LLM 回复无法解析为白名单工具决策");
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
                    TaskControl.Logger.LogWarning(e, "智能七日历练：技能 {Tool} 执行异常", decision.Tool);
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
                maxStepsWithoutProgress: WeeklyMaxStepsWithoutProgress).ConfigureAwait(false);

            var summaryWithLog = runLogger == null
                ? loopResult.Summary
                : $"{loopResult.Summary}（日志：{runLogger.RunDirectory}）";
            finalSummary = summaryWithLog;
            TaskControl.Logger.LogInformation("智能七日历练结束：{Summary}", summaryWithLog);

            return SmartTavernChallengeTask.MapLoopResult(loopResult, summaryWithLog);
        }
        finally
        {
            takeoverHub.EndRun(finalSummary);
            runLogger?.Dispose();
        }
    }

    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= maxLength ? text : text[..maxLength] + "...";
    }
}
