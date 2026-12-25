using System;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 每日委托任务意图分类器：根据左侧任务追踪文本判断当前委托属于战斗、限时挑战、对话还是机关交互，
/// 供回退策略、行走技能与状态机按任务类型选择正确的执行策略。
/// </summary>
public static class CommissionIntentClassifier
{
    /// <summary>
    /// 限时挑战进行中（倒计时中）的关键词，命中时禁止插入冒险之证校验或传送，避免打断挑战。
    /// 注意：不要包含“限定时间”，因为“在限定时间内抵达终点”在未踏上起点机关前也会一直显示。
    /// </summary>
    private static readonly Regex ActiveTimedChallengePattern = new(
        "剩余时间|挑战剩余|在时间结束前|time\\s*remaining",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 限时跑酷/抵达终点类特征词：用于区分“限时跑酷”与“限时打怪”。
    /// “消灭魔物会获得额外时间”只是跑酷途中的加时提示，主目标仍是冲刺抵达终点光柱，归入 TimedChallenge。
    /// </summary>
    private static readonly Regex TimedRunPattern = new(
        "抵达终点|到达终点|极速前进|收集微粒|冲刺|额外时间",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 限时挑战类委托关键词。
    /// </summary>
    private static readonly Regex TimedChallengePattern = new(
        "剩余时间|限定时间|限时|抵达终点|到达终点|极速前进|在时间结束前|收集微粒|冲刺",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 战斗/清怪/摧毁设施类委托关键词。
    /// </summary>
    private static readonly Regex CombatPattern = new(
        "消灭|击败|击杀|击退|清除|清理|摧毁|破坏|击破|哨塔|史莱姆|魔物|丘丘人|敌人|攀高危险|持盾的危机|圆滚滚|守卫|保护地脉|防守",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 已进入战斗目标区域的文本特征（具体清怪/拆塔动词或进度计数），用于无距离显示时直接触发战斗。
    /// </summary>
    private static readonly Regex ActiveCombatObjectivePattern = new(
        "消灭|击败|击杀|击退|清除|清理|摧毁|破坏|击破|哨塔|史莱姆|魔物|丘丘人|敌人|守卫|保护地脉|防守|\\d+\\s*/\\s*\\d+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 对话/汇报/交付类委托关键词。
    /// </summary>
    private static readonly Regex DialoguePattern = new(
        "对话|交谈|询问|回报|汇报|告知|交付|聊聊|商量|打听|听取|报告",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 机关/调查/收集/交互类委托关键词。
    /// </summary>
    private static readonly Regex InteractPattern = new(
        "启动|调查|收集|采摘|放置|提交|开启|检查|查看|寻找|拍摄|拍照|清扫|浇水|喂食",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 根据左侧任务追踪文本分类当前委托的任务意图。
    /// 限时跑酷归为 TimedChallenge；限时打怪优先归为 Combat（同时仍由 <see cref="IsActiveTimedChallenge"/> 保护倒计时）。
    /// </summary>
    /// <param name="trackerText">左侧任务追踪区域 OCR 文本。</param>
    /// <returns>分类后的任务意图。</returns>
    public static CommissionIntent Classify(string? trackerText)
    {
        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return CommissionIntent.Unknown;
        }

        // 跑酷/终点类优先判为 TimedChallenge；其余同时包含战斗关键词的（含限时打怪）优先判为 Combat
        if (TimedRunPattern.IsMatch(trackerText))
        {
            return CommissionIntent.TimedChallenge;
        }

        if (CombatPattern.IsMatch(trackerText))
        {
            return CommissionIntent.Combat;
        }

        if (TimedChallengePattern.IsMatch(trackerText))
        {
            return CommissionIntent.TimedChallenge;
        }

        if (DialoguePattern.IsMatch(trackerText))
        {
            return CommissionIntent.Dialogue;
        }

        if (InteractPattern.IsMatch(trackerText))
        {
            return CommissionIntent.Interact;
        }

        return CommissionIntent.Unknown;
    }

    /// <summary>
    /// 判断当前是否处于限时挑战倒计时中（如左侧显示“剩余时间：62秒”）。
    /// </summary>
    /// <param name="trackerText">左侧任务追踪区域 OCR 文本。</param>
    /// <returns>处于限时倒计时中返回 true。</returns>
    public static bool IsActiveTimedChallenge(string? trackerText)
    {
        return !string.IsNullOrWhiteSpace(trackerText) && ActiveTimedChallengePattern.IsMatch(trackerText);
    }

    /// <summary>
    /// 判断追踪文本是否已处于具体战斗目标阶段（例如“消灭所有魔物 0/5”“摧毁丘丘人哨塔 1/2”），而非尚未到达营地的“前往”阶段。
    /// </summary>
    /// <param name="trackerText">左侧任务追踪区域 OCR 文本。</param>
    /// <returns>处于具体战斗目标阶段返回 true。</returns>
    public static bool HasActiveCombatObjective(string? trackerText)
    {
        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return false;
        }

        if (trackerText.Contains("前往", StringComparison.Ordinal))
        {
            return false;
        }

        return ActiveCombatObjectivePattern.IsMatch(trackerText);
    }
}
