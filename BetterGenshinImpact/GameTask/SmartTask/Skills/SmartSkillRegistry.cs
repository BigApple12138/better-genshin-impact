using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// 智能每日委托的内置技能注册表：按白名单顺序注册高层确定性技能、按需切队技能与通用逃生舱工具，供决策解析与状态机按名称查找执行。
/// </summary>
public sealed class SmartSkillRegistry
{
    /// <summary>
    /// 全部已注册技能（按白名单顺序）。
    /// </summary>
    private readonly IReadOnlyList<ISmartSkill> _all;

    /// <summary>
    /// 按工具名索引的技能字典（区分大小写，与决策解析白名单一致）。
    /// </summary>
    private readonly IReadOnlyDictionary<string, ISmartSkill> _byName;

    /// <summary>
    /// 创建注册表并注册全部内置技能。
    /// </summary>
    public SmartSkillRegistry()
    {
        // 技能均为无状态对象，可安全跨多次执行复用；含高层确定性技能、按需切队与通用逃生舱工具
        _all = new ISmartSkill[]
        {
            new ReadCommissionsSkill(),
            new TrackCommissionSkill(),
            new FetchQuestPlaybookSkill(),
            new TeleportNearObjectiveSkill(),
            new WalkTowardObjectiveSkill(),
            new InteractSkill(),
            new AutoDialogueSkill(),
            new AutoFightSkill(),
            new AttackSkill(),
            new SwitchPartySkill(),
            new WaitSkill(),
            new ReturnMainUiSkill(),
            new ClickPointSkill(),
            new PressKeySkill(),
            new WalkToTrackedNpcSkill(),
            new MoveCharacterSkill()
        };
        Names = _all.Select(skill => skill.Name).ToList().AsReadOnly();
        _byName = _all.ToDictionary(skill => skill.Name, StringComparer.Ordinal);
    }

    /// <summary>
    /// 全部已注册技能。
    /// </summary>
    public IReadOnlyList<ISmartSkill> All => _all;

    /// <summary>
    /// 全部已注册技能的工具名列表（供提示词与决策解析白名单使用）。
    /// </summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>
    /// 按工具名查找技能。
    /// </summary>
    /// <param name="name">工具名。</param>
    /// <returns>匹配的技能；未注册或名称为空时返回 null。</returns>
    public ISmartSkill? Find(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        return _byName.TryGetValue(name, out var skill) ? skill : null;
    }
}
