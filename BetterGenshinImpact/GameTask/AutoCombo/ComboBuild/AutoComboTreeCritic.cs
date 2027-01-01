using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;

/// <summary>
/// 纯逻辑连招行为树质量检查器：基于角色硬性机制规则检查 LLM 生成的工具调用序列，
/// 发现漏队友、八重少放 E / Q 后未补 EEE、钟离点按 E、班尼特长按 E、缺下落/重击衔接或生存位缺 IsLowHp 等缺陷时，
/// 产出明确的中文修正提示词供最多 1 轮自动重构建树。
/// </summary>
internal static class AutoComboTreeCritic
{
    private static readonly HashSet<string> SkillToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "UseSkill", "UseSkillIfReady", "UseSkillTimes", "UseSkillTimesIfReady",
        "UseSkillIfReadyThenDoActionsByDuration", "UseSkillIfReadyThenDoActionsByCount"
    };

    private static readonly HashSet<string> BurstToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "UseBurst", "UseBurstIfReady",
        "UseBurstIfReadyThenDoActionsByDuration", "UseBurstIfReadyThenDoActionsByCount"
    };

    /// <summary>
    /// 检查主行为树工具调用序列是否满足本队角色硬性机制约束，返回缺陷说明列表（空列表表示全部达标）。
    /// </summary>
    public static IReadOnlyList<string> Inspect(
        IReadOnlyList<string> avatarNames,
        IReadOnlyList<AutoComboCacheStore.RecordedToolCall> mainCalls)
    {
        var issues = new List<string>();
        if (avatarNames == null || avatarNames.Count == 0 || mainCalls == null || mainCalls.Count == 0)
        {
            return issues;
        }

        // 统一只校验最后一个 ResetTree 之后、未被 Undo 撤销的有效调用序列
        var effectiveCalls = NormalizeEffectiveCalls(mainCalls);
        if (effectiveCalls.Count == 0)
        {
            return issues;
        }

        var team = avatarNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
        var teamSet = new HashSet<string>(team, StringComparer.Ordinal);

        // 1. 每名队友至少应出现在 1 个技能/爆发/普攻/重击节点中
        var coveredAvatars = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in effectiveCalls)
        {
            if (SkillToolNames.Contains(call.Name)
                || BurstToolNames.Contains(call.Name)
                || string.Equals(call.Name, "Charge", StringComparison.OrdinalIgnoreCase)
                || string.Equals(call.Name, "Attack", StringComparison.OrdinalIgnoreCase))
            {
                var name = GetStringArg(call.Arguments, "avatarName");
                if (!string.IsNullOrEmpty(name))
                {
                    coveredAvatars.Add(name);
                }
            }
        }

        foreach (var member in team)
        {
            if (!coveredAvatars.Contains(member))
            {
                issues.Add($"队友「{member}」未出现在任何技能/爆发节点中，请为其编排有效的 E/Q 分支。");
            }
        }

        // 2. 八重神子：必须有 3 段 E 连放（UseSkillTimes(>=3) 或连续 3 次 UseSkill），且 Q 后应补铺 3 段 E
        if (teamSet.Contains("八重神子"))
        {
            if (!HasMultiChargeSkill(effectiveCalls, "八重神子", 3))
            {
                issues.Add("八重神子缺少 3 段杀生樱连放：请使用 `UseSkillTimesIfReady(avatarName=\"八重神子\", times=3, hold=false)` 或 `UseSkillTimes(times=3, hold=false)`。");
            }

            if (HasBurstWithoutRefill(effectiveCalls, "八重神子", 3))
            {
                issues.Add("八重神子 Q 爆发会摧毁所有杀生樱并重置 3 次 E 充能：请在 `UseBurst/UseBurstIfReady(八重神子)` 后紧跟 `UseSkillTimes(avatarName=\"八重神子\", times=3, hold=false)` 重新铺场。");
            }
        }

        // 3. 钟离：所有 E 技能必须 hold=true 长按开盾
        if (teamSet.Contains("钟离") && HasWrongHoldFlag(effectiveCalls, "钟离", expectedHold: true))
        {
            issues.Add("钟离存在未长按的 E 技能调用：钟离所有 `UseSkill*` 必须传 `hold=true` 长按生成护盾并减抗。");
        }

        // 4. 班尼特：所有 E 技能必须 hold=false 点按产球
        if (teamSet.Contains("班尼特") && HasWrongHoldFlag(effectiveCalls, "班尼特", expectedHold: false))
        {
            issues.Add("班尼特存在长按 E 技能调用：班尼特所有 `UseSkill*` 必须传 `hold=false` 点按避免击飞自身。");
        }

        // 5. E 后必接普攻/下落的特殊角色（复用 TeamSynergyAnalyzer 共享常量）
        foreach (var ch in TeamSynergyAnalyzer.FollowUpAttackAvatars)
        {
            if (teamSet.Contains(ch) && !HasActionForAvatar(effectiveCalls, "Attack", ch))
            {
                issues.Add($"角色「{ch}」施放 E 后必须紧跟 `Attack`（完成下落攻击/减抗/启动衔接），当前行为树缺少对应 `Attack` 节点。");
            }
        }

        // 6. 核心输出必须为重击的主 C（复用 TeamSynergyAnalyzer 共享常量）
        foreach (var ch in TeamSynergyAnalyzer.ChargeCoreAvatars)
        {
            if (teamSet.Contains(ch) && !HasActionForAvatar(effectiveCalls, "Charge", ch))
            {
                issues.Add($"角色「{ch}」核心输出依赖 `Charge` 重击（切勿只用普攻），当前行为树缺少对应 `Charge` 节点。");
            }
        }

        // 7. 队内有治疗/护盾生存位时，主树必须包含 IsLowHp 低血量保命分支
        var hasSustain = team.Any(TeamSynergyAnalyzer.SustainAvatars.Contains);
        if (hasSustain && !effectiveCalls.Any(c => string.Equals(c.Name, "IsLowHp", StringComparison.OrdinalIgnoreCase)))
        {
            issues.Add("队内存在治疗/护盾生存位，请在外层 `Selector` 最顶部增加以 `IsLowHp` 为首节点的低血量保命 `Sequence`。");
        }

        // 8. 严禁单个连招 Sequence 前置 4 个及以上 IsSkillReady / IsBurstReady 条件（实战几乎无法同时满足）
        foreach (var count in FindOverGatedSequenceCounts(effectiveCalls))
        {
            issues.Add($"存在门槛过高的连招 Sequence（要求 {count} 个技能同时就绪），实战中几乎无法触发：请拆分为 2~3 个技能的短连招，或将其拆入单放 Use*IfReady 分支。");
        }

        return issues;
    }

    /// <summary>
    /// 裁剪出最后一个 <c>ResetTree</c> 之后且未被 <c>Undo</c> 撤销的有效工具调用序列，供全部质检规则复用。
    /// </summary>
    private static List<AutoComboCacheStore.RecordedToolCall> NormalizeEffectiveCalls(
        IReadOnlyList<AutoComboCacheStore.RecordedToolCall> calls)
    {
        var startIndex = 0;
        for (var i = 0; i < calls.Count; i++)
        {
            if (string.Equals(calls[i].Name, "ResetTree", StringComparison.OrdinalIgnoreCase))
            {
                startIndex = i + 1;
            }
        }

        var effectiveCalls = new List<AutoComboCacheStore.RecordedToolCall>();
        for (var i = startIndex; i < calls.Count; i++)
        {
            var call = calls[i];
            if (string.Equals(call.Name, "Undo", StringComparison.OrdinalIgnoreCase))
            {
                if (effectiveCalls.Count > 0)
                {
                    effectiveCalls.RemoveAt(effectiveCalls.Count - 1);
                }
                continue;
            }

            effectiveCalls.Add(call);
        }

        return effectiveCalls;
    }

    /// <summary>
    /// 统计有效调用序列内前置 <c>IsSkillReady/IsBurstReady</c> 达到 4 个及以上的 Sequence 条件数量。
    /// </summary>
    private static List<int> FindOverGatedSequenceCounts(IReadOnlyList<AutoComboCacheStore.RecordedToolCall> effectiveCalls)
    {
        var results = new List<int>();
        var scopeStack = new Stack<(bool IsSequence, int GateCount)>();
        foreach (var call in effectiveCalls)
        {
            if (string.Equals(call.Name, "Sequence", StringComparison.OrdinalIgnoreCase))
            {
                scopeStack.Push((true, 0));
            }
            else if (string.Equals(call.Name, "Selector", StringComparison.OrdinalIgnoreCase))
            {
                scopeStack.Push((false, 0));
            }
            else if (string.Equals(call.Name, "End", StringComparison.OrdinalIgnoreCase))
            {
                if (scopeStack.Count > 0)
                {
                    var closed = scopeStack.Pop();
                    if (closed.IsSequence && closed.GateCount >= 4)
                    {
                        results.Add(closed.GateCount);
                    }
                }
            }
            else if (string.Equals(call.Name, "IsSkillReady", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(call.Name, "IsBurstReady", StringComparison.OrdinalIgnoreCase))
            {
                if (scopeStack.Count > 0)
                {
                    var top = scopeStack.Pop();
                    scopeStack.Push(top.IsSequence ? (true, top.GateCount + 1) : top);
                }
            }
        }

        while (scopeStack.Count > 0)
        {
            var remaining = scopeStack.Pop();
            if (remaining.IsSequence && remaining.GateCount >= 4)
            {
                results.Add(remaining.GateCount);
            }
        }

        return results;
    }

    /// <summary>
    /// 将质检问题列表格式化为单轮修正提示词。
    /// </summary>
    public static string FormatRepairPrompt(IReadOnlyList<string> issues)
    {
        var sb = new StringBuilder();
        sb.AppendLine("上一版行为树未通过自动质检，存在以下角色机制缺陷，请严格逐条修正并重新从头构建完整行为树（记得所有作用域闭合后调用 BuildTree）：");
        for (var i = 0; i < issues.Count; i++)
        {
            sb.Append(i + 1).Append(". ").AppendLine(issues[i]);
        }

        return sb.ToString();
    }

    private static bool HasMultiChargeSkill(IReadOnlyList<AutoComboCacheStore.RecordedToolCall> calls, string avatarName, int requiredTimes)
    {
        var consecutive = 0;
        var totalUseSkill = 0;
        foreach (var call in calls)
        {
            if (string.Equals(call.Name, "UseSkillTimes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(call.Name, "UseSkillTimesIfReady", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(GetStringArg(call.Arguments, "avatarName"), avatarName, StringComparison.Ordinal)
                    && GetIntArg(call.Arguments, "times") >= requiredTimes)
                {
                    return true;
                }

                consecutive = 0;
                continue;
            }

            if (string.Equals(call.Name, "UseSkill", StringComparison.OrdinalIgnoreCase)
                && string.Equals(GetStringArg(call.Arguments, "avatarName"), avatarName, StringComparison.Ordinal))
            {
                consecutive++;
                totalUseSkill++;
                if (consecutive >= requiredTimes || totalUseSkill >= requiredTimes)
                {
                    return true;
                }
            }
            else if (!string.Equals(call.Name, "IsSkillReady", StringComparison.OrdinalIgnoreCase))
            {
                consecutive = 0;
            }
        }

        return false;
    }

    private static bool HasBurstWithoutRefill(IReadOnlyList<AutoComboCacheStore.RecordedToolCall> calls, string avatarName, int requiredTimes)
    {
        var sawBurst = false;
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            if (!BurstToolNames.Contains(call.Name)
                || !string.Equals(GetStringArg(call.Arguments, "avatarName"), avatarName, StringComparison.Ordinal))
            {
                continue;
            }

            sawBurst = true;
            // 向后扫描补铺 3 段 E（跳过 End/IsSkillReady 等结构边界，遇同角色下一次 Burst 即停）
            var refillSkills = 0;
            var hasRefill = false;
            var windowEnd = Math.Min(calls.Count, i + 8);
            for (var j = i + 1; j < windowEnd; j++)
            {
                var next = calls[j];
                if (string.Equals(next.Name, "End", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(next.Name, "IsSkillReady", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (BurstToolNames.Contains(next.Name)
                    && string.Equals(GetStringArg(next.Arguments, "avatarName"), avatarName, StringComparison.Ordinal))
                {
                    break;
                }

                if ((string.Equals(next.Name, "UseSkillTimes", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(next.Name, "UseSkillTimesIfReady", StringComparison.OrdinalIgnoreCase))
                    && string.Equals(GetStringArg(next.Arguments, "avatarName"), avatarName, StringComparison.Ordinal)
                    && GetIntArg(next.Arguments, "times") >= requiredTimes)
                {
                    hasRefill = true;
                    break;
                }

                if (string.Equals(next.Name, "UseSkill", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(GetStringArg(next.Arguments, "avatarName"), avatarName, StringComparison.Ordinal))
                {
                    refillSkills++;
                    if (refillSkills >= requiredTimes)
                    {
                        hasRefill = true;
                        break;
                    }
                }
                else
                {
                    break;
                }
            }

            if (hasRefill)
            {
                return false;
            }
        }

        return sawBurst;
    }

    private static bool HasWrongHoldFlag(IReadOnlyList<AutoComboCacheStore.RecordedToolCall> calls, string avatarName, bool expectedHold)
    {
        foreach (var call in calls)
        {
            if (!SkillToolNames.Contains(call.Name))
            {
                continue;
            }

            if (!string.Equals(GetStringArg(call.Arguments, "avatarName"), avatarName, StringComparison.Ordinal))
            {
                continue;
            }

            var hold = GetBoolArg(call.Arguments, "hold");
            // 缺失或非法值视为与期望不符，避免钟离省略 hold 或班尼特传入非法值被静默放过
            if (hold != expectedHold)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasActionForAvatar(IReadOnlyList<AutoComboCacheStore.RecordedToolCall> calls, string toolName, string avatarName)
    {
        return calls.Any(c =>
            string.Equals(c.Name, toolName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(GetStringArg(c.Arguments, "avatarName"), avatarName, StringComparison.Ordinal));
    }

    private static string? GetStringArg(JObject? args, string key) =>
        args?.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var token) == true
            ? token.ToString().Trim()
            : null;

    private static int GetIntArg(JObject? args, string key) =>
        args?.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var token) == true
        && int.TryParse(token.ToString(), out var value)
            ? value
            : 0;

    private static bool? GetBoolArg(JObject? args, string key) =>
        args?.TryGetValue(key, StringComparison.OrdinalIgnoreCase, out var token) == true
        && bool.TryParse(token.ToString(), out var value)
            ? value
            : null;
}
