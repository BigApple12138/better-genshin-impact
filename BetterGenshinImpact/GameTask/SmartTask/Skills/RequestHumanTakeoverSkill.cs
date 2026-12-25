using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// 人工接管（Human-in-the-Loop）技能：当 Agent 遇到复杂 3D 地形、机制解谜或高风险决策时，
/// 主动暂停执行并在 Agent 控制台展示接管原因，等待玩家手动处理完毕后重新截图对齐继续运行。
/// </summary>
public sealed class RequestHumanTakeoverSkill : ISmartSkill
{
    private readonly SmartHumanTakeoverHub _hub;

    /// <summary>
    /// 创建人工接管技能。
    /// </summary>
    /// <param name="hub">接管协调中心；默认使用全局共享实例。</param>
    public RequestHumanTakeoverSkill(SmartHumanTakeoverHub? hub = null)
    {
        _hub = hub ?? SmartHumanTakeoverHub.Shared;
    }

    /// <inheritdoc />
    public string Name => "request_human_takeover";

    /// <inheritdoc />
    public string Description =>
        "遇到复杂 3D 攀爬/解谜、连续卡死或高风险操作时暂停并请求玩家手动接管（参数：reason 中文说明）。玩家处理完毕点击继续后会返回 resumed_by_human。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(GameRuntime runtime, AllConfig config, SmartSkillSession session,
        JObject args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var reasonText = SmartArgumentReader.String(args, "reason");
        if (string.IsNullOrWhiteSpace(reasonText))
        {
            reasonText = "当前步骤需要玩家手动处理，请完成后在 Agent 控制台点击“继续”。";
        }

        if (!config.SmartTaskConfig.EnableHumanTakeover)
        {
            return new SmartToolResult(false, "takeover_disabled",
                "当前配置未启用人工接管（EnableHumanTakeover=false），请尝试自行切换策略或调用 finish_task 结束。");
        }

        var timeoutMinutes = config.SmartTaskConfig.HumanTakeoverTimeoutMinutes;
        var timeoutAction = SmartTaskConfig.ResolveTakeoverTimeoutAction(config.SmartTaskConfig.HumanTakeoverTimeoutAction);
        var resolution = await _hub.RequestTakeoverAsync(
            SmartTakeoverReason.AgentRequested,
            reasonText,
            step: session.CurrentStep,
            subgoal: _hub.ActiveGoal,
            ct,
            timeout: timeoutMinutes > 0 ? TimeSpan.FromMinutes(timeoutMinutes) : null,
            timeoutResolution: timeoutAction).ConfigureAwait(false);

        return resolution switch
        {
            SmartTakeoverResolution.Resume => new SmartToolResult(
                true,
                "resumed_by_human",
                "USER_TAKEOVER_COMPLETED：玩家已完成手动接管。接管前的画面坐标与界面假设均已过时，请严格根据下一帧最新截图重新判断当前进度与下一步操作。"),
            SmartTakeoverResolution.SkipStep => new SmartToolResult(
                true,
                "skipped_by_human",
                "玩家选择跳过当前子步骤，请根据最新截图直接推进下一个子目标。"),
            _ => throw new OperationCanceledException("玩家在人工接管面板选择了终止任务。")
        };
    }
}
