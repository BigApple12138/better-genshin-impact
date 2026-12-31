namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 自动开图与探索任务的单次运行参数（为空字段自动回退到 <see cref="AutoMapUnlockConfig"/>）。
/// </summary>
public sealed class AutoMapUnlockParam
{
    /// <summary>可选覆盖的目标大区名。</summary>
    public string? TargetRegion { get; set; }

    /// <summary>可选覆盖：是否优先点亮七天神像。</summary>
    public bool? UnlockStatuesFirst { get; set; }

    /// <summary>可选覆盖：是否包含普通传送锚点。</summary>
    public bool? IncludeWaypoints { get; set; }

    /// <summary>可选覆盖：是否自动跳过明显位于地下洞窟、水下或深层地底的普通传送锚点。</summary>
    public bool? SkipUndergroundWaypoints { get; set; }

    /// <summary>可选覆盖：沿途是否开箱/清怪。</summary>
    public bool? OpenChestsAlongWay { get; set; }

    /// <summary>可选覆盖：全部解锁完是否自动衔接智能主线。</summary>
    public bool? ContinueMainStoryAfterUnlock { get; set; }

    /// <summary>可选覆盖：单次最多尝试解锁的点位数。</summary>
    public int? MaxTargetsPerRun { get; set; }

    /// <summary>可选覆盖：单点最长尝试分钟数。</summary>
    public int? MaxMinutesPerTarget { get; set; }
}
