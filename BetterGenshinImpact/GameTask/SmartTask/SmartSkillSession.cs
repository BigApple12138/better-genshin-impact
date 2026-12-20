using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托单次运行内的会话状态：在观察器、技能与状态机之间共享。
/// </summary>
public sealed class SmartSkillSession
{
    /// <summary>
    /// 最近一次读取到的冒险之证委托页结果；尚未读取时为 null。
    /// </summary>
    public CommissionList? LastCommissions { get; set; }

    /// <summary>
    /// 最近追踪的委托名；未追踪过时为空字符串。
    /// </summary>
    public string LastTrackedName { get; set; } = "";

    /// <summary>
    /// 最近执行的工具名；由状态机在调用工具前写入，供观察快照记录上一步动作。
    /// </summary>
    public string? LastTool { get; set; }

    /// <summary>
    /// 最近执行过的动作摘要列表，按时间顺序追加；观察快照会复制一份，不影响这里的顺序。
    /// </summary>
    public List<string> RecentActions { get; } = [];

    /// <summary>
    /// 当前运行时已执行步数（供人工接管技能上报精确步号）。
    /// </summary>
    public int CurrentStep { get; set; }

    /// <summary>
    /// 当前会话已加载的任务攻略摘要（由 <c>fetch_quest_playbook</c> 写入，供快视觉模型跨步共享上下文）。
    /// </summary>
    public string ActivePlaybookSummary { get; set; } = string.Empty;
}
