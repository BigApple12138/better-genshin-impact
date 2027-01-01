namespace BetterGenshinImpact.GameTask.AutoWonderland;

/// <summary>
/// 智能奇域挑战独立任务的可选覆盖参数；字段留 null 时自动采用全局 <see cref="AutoWonderlandConfig"/> 配置。
/// </summary>
public sealed class AutoWonderlandParam
{
    /// <summary>
    /// 是否优先点击「创建房间」单人开局。
    /// </summary>
    public bool? PreferRoomMode { get; set; }

    /// <summary>
    /// 单次运行最多挑战局数（1–12）。
    /// </summary>
    public int? TargetRoundsPerRun { get; set; }

    /// <summary>
    /// 单局最低停留秒数（15–300）。
    /// </summary>
    public int? MinStaySeconds { get; set; }

    /// <summary>
    /// 单局最长等待/停留秒数（45–600）。
    /// </summary>
    public int? MaxStageSeconds { get; set; }

    /// <summary>
    /// 整任务总时长硬熔断上限（5–60 分钟）。
    /// </summary>
    public int? MaxTotalMinutes { get; set; }

    /// <summary>
    /// 可选优先奇域名称或关卡码（逗号或换行分隔）。
    /// </summary>
    public string? PreferredStageKeywords { get; set; }

    /// <summary>
    /// 是否启用稀疏多模态 LLM 视觉兜底。
    /// </summary>
    public bool? UseLlmVisionFallback { get; set; }

    /// <summary>
    /// 达标或循环结束后是否自动领取奖励。
    /// </summary>
    public bool? AutoClaimRewards { get; set; }
}
