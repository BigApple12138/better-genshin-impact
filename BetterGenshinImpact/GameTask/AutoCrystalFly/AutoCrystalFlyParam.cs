namespace BetterGenshinImpact.GameTask.AutoCrystalFly;

/// <summary>
/// 自动采晶蝶独立任务的可选覆盖参数；字段留 null 时自动采用全局 <see cref="AutoCrystalFlyConfig"/> 配置。
/// </summary>
public sealed class AutoCrystalFlyParam
{
    /// <summary>
    /// 运行前是否先检查背包晶核库存。
    /// </summary>
    public bool? CheckInventoryBeforeRun { get; set; }

    /// <summary>
    /// 晶核安全库存下限（达到或超过则跳过采集；0 表示强制采集）。
    /// </summary>
    public int? TargetCrystalCoreCount { get; set; }

    /// <summary>
    /// 单次运行最多执行的路线数量。
    /// </summary>
    public int? MaxRoutesPerRun { get; set; }

    /// <summary>
    /// 可选指定采集队伍名。
    /// </summary>
    public string? PartyName { get; set; }

    /// <summary>
    /// 可选自定义晶蝶路线目录。
    /// </summary>
    public string? RouteDirectory { get; set; }

    /// <summary>
    /// 是否优先执行枫丹水下不惊飞路线。
    /// </summary>
    public bool? PreferUnderwaterRoutes { get; set; }

    /// <summary>
    /// 是否在采集期间启用安全极速拾取。
    /// </summary>
    public bool? EnableFastPick { get; set; }
}
