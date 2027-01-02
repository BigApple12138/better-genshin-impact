using System;
using System.Collections.Generic;
using System.Linq;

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

    /// <summary>
    /// 当前正在推进的委托名（来自委托页点击行或追踪文本）。
    /// </summary>
    public string ActiveCommissionTitle { get; set; } = string.Empty;

    /// <summary>
    /// 当前委托命中的结构化知识库条目（目标、流程与坑点）。
    /// </summary>
    public CommissionKnowledgeEntry? ActiveCommissionKnowledge { get; set; }

    /// <summary>
    /// 当前委托目标点在大地图上的真实提瓦特坐标。
    /// </summary>
    public MapCoordinate? ObjectiveWorldPosition { get; set; }

    /// <summary>
    /// 最近一次由小地图实时匹配得到的玩家提瓦特坐标。
    /// </summary>
    public MapCoordinate? LastPlayerPosition { get; set; }

    /// <summary>
    /// 目标点附近的候选传送点列表（最多 5 个），供地形受阻时切换同侧/高处传送点。
    /// </summary>
    public List<TeleportCandidateSummary> CandidateTeleports { get; } = [];

    /// <summary>
    /// 本条委托中已确认导致地形阻挡（隔河/隔山）的传送点 ID 集合。
    /// </summary>
    public HashSet<string> FailedTeleportIds { get; } = new(System.StringComparer.Ordinal);

    /// <summary>
    /// 在大地图未出现「追踪/停止追踪」按钮（大概率已完成）的委托名集合，供回退策略跳过，避免反复误点。
    /// </summary>
    public HashSet<string> UntrackableCommissionNames { get; } = new(System.StringComparer.Ordinal);

    /// <summary>
    /// 刚完成或刚被游戏自动切换离开的上一条委托标题，供紧随其后的 <c>read_commissions</c> 核验完成数增长后精准记入已完成/不可追踪集合，
    /// 避免在自动切追踪后误将下一条未完成委托屏蔽。
    /// </summary>
    public string? PendingCompletedCommissionTitle { get; set; }

    public HashSet<string> FailedPathFiles { get; } = new(System.StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 当前委托已成功执行过的本地路径文件集合，避免多阶段串联委托重复跑回第 1 阶段起点。
    /// </summary>
    public HashSet<string> CompletedPathFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 本轮确认无法切换的大区名（如未解锁的「至冬」），不随切换委托清空，用于 0ms 跳过同大区候选锚点。
    /// </summary>
    public HashSet<string> UnavailableTeleportCountries { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 本轮已判定卡滞跳过的归一化委托名，不随切换委托清空，防止切走后又切回死磕。
    /// </summary>
    public HashSet<string> StuckCommissionNames { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 当前委托是否已放行过一次圈内无血条脱手技能试探（应对烽火台/高台残余怪）。
    /// </summary>
    public string? BlindProbeFightAttemptedKey { get; set; }

    /// <summary>
    /// 当前委托由 LLM 结合画面判定的最新精细任务类型（供底层技能动态调整行为，如高台目标跳过盲冲）。
    /// </summary>
    public string? LlmAssessedTaskType { get; set; }

    /// <summary>
    /// 当前委托在圈内未见水平血条时已放行的脱手技能试探次数（上限由 AutoFightSkill 控制）。
    /// </summary>
    public int BlindProbeFightCount { get; set; }

    /// <summary>
    /// 同步读写玩家位置、时间戳与待确认跳变状态的锁对象（主线程与后台感知总线并发访问）。
    /// </summary>
    internal object PositionLock { get; } = new();

    /// <summary>
    /// 原子清空玩家世界坐标及跳变防抖状态（黑雾/无特征帧时调用）。
    /// </summary>
    internal void ClearPlayerPositionState()
    {
        lock (PositionLock)
        {
            LastPlayerPosition = null;
            LastPlayerPositionUpdatedUtc = null;
            PendingJumpPosition = null;
        }
    }

    /// <summary>
    /// 原子记录传送或路径成功时间戳，开启短暂的位置跳变校验豁免窗口。
    /// </summary>
    internal void MarkTeleportSucceeded(DateTimeOffset nowUtc)
    {
        lock (PositionLock)
        {
            LastTeleportSucceededUtc = nowUtc;
            PendingJumpPosition = null;
        }
    }

    /// <summary>
    /// 最近一次被接纳的玩家世界坐标时间戳（UTC），用于过滤单帧不可能跳变。
    /// </summary>
    internal DateTimeOffset? LastPlayerPositionUpdatedUtc { get; set; }

    /// <summary>
    /// 最近一次成功传送或跑完路径的时间戳（UTC），刚传送后的短暂窗口内豁免位置跳变校验。
    /// </summary>
    internal DateTimeOffset? LastTeleportSucceededUtc { get; set; }

    /// <summary>
    /// 待二次确认的疑似大跨度跳变位置（连续两帧一致才正式采纳）。
    /// </summary>
    internal MapCoordinate? PendingJumpPosition { get; set; }

    /// <summary>
    /// 最近一次成功传送的传送点 ID。
    /// </summary>
    public string? LastTeleportId { get; set; }

    /// <summary>
    /// 本次运行中最近一次成功切换的队伍名（不随切换委托清空，避免重复开关队伍界面）。
    /// </summary>
    public string? ActivePartyName { get; set; }

    /// <summary>
    /// 当前委托已做过自动选队的委托键，避免同一委托每片战斗都重复切队。
    /// </summary>
    public string? PartySwitchedForCommissionKey { get; set; }

    /// <summary>
    /// 当前委托自动传送七天神像复苏恢复的累计次数（防止无限送死循环）。
    /// </summary>
    public int StatueRecoverCount { get; set; }

    /// <summary>
    /// 当前会话使用的任务追踪标记颜色模式（每日委托为紫色，主线/世界任务为金蓝，通用代理为三色全检）。
    /// </summary>
    public QuestMarkerMode MarkerMode { get; set; } = QuestMarkerMode.CommissionPurple;

    /// <summary>
    /// 传送前是否允许匹配每日委托预录路径脚本（主线/通用代理设为 false，避免误套每日委托路径）。
    /// </summary>
    public bool UseCommissionPathMatcher { get; set; } = true;

    /// <summary>
    /// 主线/世界任务最近一次观测到的左侧追踪阶段文本，用于判断剧情阶段是否已推进。
    /// </summary>
    public string ActiveStoryObjective { get; set; } = string.Empty;

    /// <summary>
    /// 后台常驻实时感知总线（“眼睛”）；运行时由任务启动并注入，供技能零阻塞读取。
    /// </summary>
    public LivePerceptionBus? PerceptionBus { get; set; }

    /// <summary>
    /// 归一化委托名（去空白与标点并转小写），消除不同页面 OCR 标点/空格差异。
    /// </summary>
    /// <param name="name">原始委托名。</param>
    /// <returns>归一化后的键。</returns>
    internal static string NormalizeCommissionName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        return new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    /// <summary>
    /// 切换到新委托时清空上一条委托的导航坐标与候选传送点状态。
    /// </summary>
    public void ResetNavigationStateForNewCommission()
    {
        ObjectiveWorldPosition = null;
        CandidateTeleports.Clear();
        FailedTeleportIds.Clear();
        FailedPathFiles.Clear();
        CompletedPathFiles.Clear();
        BlindProbeFightAttemptedKey = null;
        BlindProbeFightCount = 0;
        LlmAssessedTaskType = null;
        lock (PositionLock)
        {
            PendingJumpPosition = null;
        }
        LastTeleportId = null;
    }

    /// <summary>
    /// 当前委托已完成或已切换到另一条委托时，清空上一条委托的标题、知识库、攻略摘要及全部导航状态，
    /// 避免旧委托标题污染后续路径匹配与知识库注入。
    /// </summary>
    public void ResetForCompletedOrSwitchedCommission()
    {
        ActiveCommissionTitle = string.Empty;
        ActiveCommissionKnowledge = null;
        ActivePlaybookSummary = string.Empty;
        PartySwitchedForCommissionKey = null;
        StatueRecoverCount = 0;
        ResetNavigationStateForNewCommission();
    }
}
