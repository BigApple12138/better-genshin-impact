using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务感知到的界面状态。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum SmartUiState
{
    /// <summary>
    /// 尚未识别出具体界面。
    /// </summary>
    Unknown,

    /// <summary>
    /// 主界面（大世界自由行动）。
    /// </summary>
    MainUi,

    /// <summary>
    /// 对话界面。
    /// </summary>
    Talk,

    /// <summary>
    /// 大地图界面。
    /// </summary>
    BigMap,

    /// <summary>
    /// 冒险之证（F1）委托页。
    /// </summary>
    HandbookCommission,

    /// <summary>
    /// 其他已知但当前任务不直接处理的界面（菜单、背包、活动等）。
    /// </summary>
    OtherUi
}

/// <summary>
/// 委托页里解析出的一条候选每日委托。
/// </summary>
/// <param name="Index">候选序号，从 0 开始递增，供 LLM 引用。</param>
/// <param name="Name">去空白后的委托名。</param>
/// <param name="RawText">OCR 识别到的原始行文本。</param>
public record CommissionEntry(int Index, string Name, string RawText);

/// <summary>
/// 冒险之证委托页的解析结果。
/// </summary>
/// <param name="Recognized">是否识别出了进度或至少一条候选委托。</param>
/// <param name="DoneCount">已完成的委托数。</param>
/// <param name="Total">当天的委托总数。</param>
/// <param name="Entries">候选委托列表，最多 4 条。</param>
/// <param name="RawOcr">页面原始 OCR 文本，用于日志与回放。</param>
public record CommissionList(
    bool Recognized,
    int DoneCount,
    int Total,
    IReadOnlyList<CommissionEntry> Entries,
    string RawOcr);

/// <summary>
/// 小地图下方任务追踪区域的观察结果。
/// </summary>
/// <param name="Text">追踪文本原文。</param>
/// <param name="DistanceMeters">追踪距离（米）；未识别到距离时为 null。</param>
/// <param name="MarkerXNormalized">追踪标记在画面内的归一化横向坐标（0~1）。</param>
/// <param name="MarkerYNormalized">追踪标记在画面内的归一化纵向坐标（0~1）。</param>
public record TrackerObservation(
    string Text,
    double? DistanceMeters,
    double? MarkerXNormalized,
    double? MarkerYNormalized);

/// <summary>
/// 智能任务单步观察到的游戏状态快照，作为 LLM 决策的上下文。
/// </summary>
public class GameObservation
{
    /// <summary>
    /// 当前识别到的界面状态。
    /// </summary>
    public SmartUiState UiState { get; set; } = SmartUiState.Unknown;

    /// <summary>
    /// 最近一次读取到的委托页结果；尚未读取时为 null。
    /// </summary>
    public CommissionList? Commissions { get; set; }

    /// <summary>
    /// 当前任务追踪观察结果；未进入追踪场景时为 null。
    /// </summary>
    public TrackerObservation? Tracker { get; set; }

    /// <summary>
    /// 主界面是否检测到 F 交互提示。
    /// </summary>
    public bool InteractionPromptVisible { get; set; }

    public string? DialogueInteractTargetName { get; set; }

    /// <summary>
    /// 上一步执行的工具名。
    /// </summary>
    public string? LastTool { get; set; }

    /// <summary>
    /// 上一步工具的结果码。
    /// </summary>
    public string? LastToolCode { get; set; }

    /// <summary>
    /// 上一步工具的结果说明。
    /// </summary>
    public string? LastToolMessage { get; set; }

    /// <summary>
    /// 本轮已执行的步骤数。
    /// </summary>
    public int StepsUsed { get; set; }

    /// <summary>
    /// 本轮已调用 LLM 的次数。
    /// </summary>
    public int LlmCallsUsed { get; set; }

    /// <summary>
    /// 本轮已运行的秒数。
    /// </summary>
    public double ElapsedSeconds { get; set; }

    /// <summary>
    /// 最近执行过的动作摘要列表，按时间顺序排列。
    /// </summary>
    public IReadOnlyList<string> RecentActions { get; set; } = [];

    /// <summary>
    /// 状态机检测到的卡滞警告（例如连续重复同一动作且无进展）；正常推进时为 null。
    /// </summary>
    public string? StuckWarning { get; set; }

    /// <summary>
    /// 根据追踪文本分类出的当前委托任务意图（战斗、限时挑战、对话、机关交互或未知）。
    /// </summary>
    public CommissionIntent TaskIntent { get; set; } = CommissionIntent.Unknown;

    /// <summary>
    /// 当前委托命中的结构化知识库条目（目标、流程与坑点）；未命中时为 null。
    /// </summary>
    public CommissionKnowledgeEntry? ActiveCommission { get; set; }

    /// <summary>
    /// 玩家当前实时提瓦特小地图坐标；未能定位时为 null。
    /// </summary>
    public MapCoordinate? PlayerPosition { get; set; }

    /// <summary>
    /// 当前追踪委托在大地图上的真实提瓦特坐标；尚未读取大地图时为 null。
    /// </summary>
    public MapCoordinate? ObjectivePosition { get; set; }

    /// <summary>
    /// 玩家相对当前委托目标的地图方位与直线距离摘要（如“东北 145”）。
    /// </summary>
    public string? BearingToObjective { get; set; }

    /// <summary>
    /// 目标相对当前镜头朝向的直观方位提示（如“右前方 35°”或“正后方(172°)”）。
    /// </summary>
    public string? RelativeDirectionToObjective { get; set; }

    /// <summary>
    /// 目标点附近的候选传送点列表（按距离排序，标注方位与是否曾因地形卡死失败）。
    /// </summary>
    public IReadOnlyList<TeleportCandidateSummary>? NearbyTeleports { get; set; }

    /// <summary>
    /// 已在大地图确认无追踪按钮（大概率已完成）的委托名列表，回退策略据此跳过。
    /// </summary>
    public IReadOnlyList<string>? UntrackableCommissions { get; set; }

    /// <summary>
    /// 本轮已判定卡滞跳过的归一化委托名列表，提示模型与状态机不再反复切回死磕。
    /// </summary>
    public IReadOnlyList<string>? StuckCommissions { get; set; }

    /// <summary>
    /// 当前委托由 LLM 结合截图动态判定的精细任务类型（如 combat_high_ground、timed_challenge_trigger 等）。
    /// </summary>
    public string? LlmAssessedTaskType { get; set; }

    /// <summary>
    /// 当前委托的本地历史经验与避坑提示（来自 User\SmartTask\memory.json）。
    /// </summary>
    public string? LocalMemoryHint { get; set; }

    /// <summary>
    /// 当前实际追踪的委托页条目名（不受查攻略或知识库别名覆盖，供回退切换准确排除自身）。
    /// </summary>
    public string? ActiveCommissionEntryName { get; set; }
}

/// <summary>
/// 提瓦特世界坐标快照（原神坐标系：Y 轴向北递增，X 轴向西递增）。
/// </summary>
public sealed record MapCoordinate(double X, double Y, string MapName = "Teyvat");

/// <summary>
/// 委托目标点附近的候选传送点摘要，供 LLM 结合地形/河流/山脉选择可达传送点。
/// </summary>
public sealed record TeleportCandidateSummary(
    int Index,
    string Id,
    string Name,
    string Country,
    double X,
    double Y,
    double Distance,
    string DirectionFromObjective,
    bool Failed);

/// <summary>
/// 每日委托的任务意图分类，用于指导 LLM 与确定性执行/回退层按任务类型采取不同策略。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum CommissionIntent
{
    /// <summary>
    /// 尚未识别出明确任务类型。
    /// </summary>
    Unknown,

    /// <summary>
    /// 战斗类：消灭魔物、摧毁哨塔或守卫目标。
    /// </summary>
    Combat,

    /// <summary>
    /// 限时挑战类：限定时间内抵达终点、跑酷或收集微粒。
    /// </summary>
    TimedChallenge,

    /// <summary>
    /// 对话类：与 NPC 交谈、询问或回报。
    /// </summary>
    Dialogue,

    /// <summary>
    /// 交互类：启动机关、调查、收集或提交物品。
    /// </summary>
    Interact
}

/// <summary>
/// LLM 解析出的单步决策：调用哪个工具、参数以及简短理由。
/// </summary>
/// <param name="Tool">白名单内的工具名。</param>
/// <param name="Args">工具参数对象，解析失败时为空对象。</param>
/// <param name="Reason">决策理由，最长 200 字符。</param>
public record SmartDecision(string Tool, JObject Args, string Reason)
{
    /// <summary>
    /// LLM 选工具前的简短思考分析（结合截图、坐标变化与地形风险）。
    /// </summary>
    public string? Thought { get; init; }

    /// <summary>
    /// LLM 结合截图判定的精细任务类型（如 combat_ground / combat_high_ground / destroy_structure / dialogue_npc / timed_challenge_trigger / timed_challenge_running / escort_balloon / puzzle）。
    /// </summary>
    public string? TaskType { get; init; }
}

/// <summary>
/// 工具执行结果，供状态机与日志使用，永不向 LLM 抛异常。
/// </summary>
/// <param name="Success">工具是否达成预期效果。</param>
/// <param name="Code">结果码（如 ok / timeout / not_found）。</param>
/// <param name="Message">结果说明。</param>
/// <param name="Data">可选的附加数据（如读取到的详情）。</param>
public record SmartToolResult(bool Success, string Code, string Message, string? Data = null);
