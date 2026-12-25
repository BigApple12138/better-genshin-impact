using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// switch_party：按需自动切队技能。
/// 支持显式指定队伍名，或在启用 LLM 选队时根据任务说明自动挑选最合适的队伍；
/// 切队成功后自动清空 <see cref="AutoComboRuntime.Session"/>，避免继续用旧队伍的连招行为树打新队伍。
/// </summary>
public sealed class SwitchPartySkill : ISmartSkill
{
    /// <inheritdoc />
    public string Name => "switch_party";

    /// <inheritdoc />
    public string Description =>
        "按需切换战斗队伍（参数：party_name 可选队伍名/正则；task_hint 可选任务说明，未传 party_name 时交由 LLM 选队挑选）。仅在狂风之核、高台哨塔、元素免疫怪等当前队伍难以应对时调用，常规战斗勿频繁切队。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        JObject args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        ct.ThrowIfCancellationRequested();

        if (!config.SmartTaskConfig.EnableAutoPartySwitch)
        {
            return new SmartToolResult(false, "party_switch_disabled",
                "当前配置未启用智能任务自动切队（EnableAutoPartySwitch=false），请直接使用当前队伍战斗。");
        }

        var targetParty = SmartArgumentReader.String(args, "party_name").Trim();
        var taskHint = SmartArgumentReader.String(args, "task_hint").Trim();

        // 未指定队伍名时，如已启用 LLM 选队则按任务描述挑选
        if (string.IsNullOrWhiteSpace(targetParty))
        {
            if (config.LlmPartySelectConfig.Enabled)
            {
                var description = string.IsNullOrWhiteSpace(taskHint)
                    ? (string.IsNullOrWhiteSpace(session.ActiveCommissionTitle) ? "大世界智能委托战斗" : session.ActiveCommissionTitle)
                    : taskHint;
                targetParty = await LlmPartySelector.ChooseAsync(
                    config, description, string.Empty, TaskControl.Logger, ct).ConfigureAwait(false);
            }
        }

        if (string.IsNullOrWhiteSpace(targetParty))
        {
            return new SmartToolResult(false, "party_not_configured",
                "未提供 party_name 且未启用/配置 LLM 候选队伍，跳过切队。");
        }

        if (string.Equals(session.ActivePartyName, targetParty, StringComparison.Ordinal))
        {
            return new SmartToolResult(true, "ok", $"当前已处于队伍「{targetParty}」，无需重复切换。");
        }

        try
        {
            var switched = await new SwitchPartyTask(runtime).Start(targetParty, ct).ConfigureAwait(false);
            if (!switched)
            {
                return new SmartToolResult(false, "party_switch_failed", $"未能切换至队伍「{targetParty}」，请继续使用当前队伍。");
            }

            // 切队成功后使旧连招会话失效，防止用旧队伍的角色技能轴驱动新队伍
            session.ActivePartyName = targetParty;
            AutoComboRuntime.Session = null;
            TaskControl.Logger.LogInformation("智能任务：已切换队伍至「{Party}」并重置连招会话", targetParty);
            return new SmartToolResult(true, "ok", $"已切换至队伍「{targetParty}」。");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能任务：切换队伍「{Party}」失败", targetParty);
            return new SmartToolResult(false, "party_switch_failed", $"切换队伍「{targetParty}」异常：{e.Message}");
        }
    }
}
