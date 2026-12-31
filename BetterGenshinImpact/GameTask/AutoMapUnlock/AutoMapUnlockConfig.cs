using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 自动开图与探索配置：按大区自动点亮七天神像与传送锚点，沿途顺路开箱清怪，解锁完成后可自动衔接主线。
/// </summary>
public partial class AutoMapUnlockConfig : ObservableObject
{
    /// <summary>
    /// 目标大区名称（如「纳塔」「挪德卡莱」「枫丹」「全部」）。
    /// </summary>
    [ObservableProperty]
    private string _targetRegion = "纳塔";

    /// <summary>
    /// 是否优先点亮七天神像（每点亮一座即可揭开对应片区黑雾，显著提升定位与导航精度）。
    /// </summary>
    [ObservableProperty]
    private bool _unlockStatuesFirst = true;

    /// <summary>
    /// 是否在神像之后同步解锁普通传送锚点。
    /// </summary>
    [ObservableProperty]
    private bool _includeWaypoints = true;

    /// <summary>
    /// 是否自动跳过明显位于地下洞窟、水下遗迹或深层地底的普通传送锚点（七天神像始终保留）。
    /// </summary>
    [ObservableProperty]
    private bool _skipUndergroundWaypoints = true;

    /// <summary>
    /// 开图赶路沿途见到宝箱/镇守怪/神瞳时是否顺手清理开启。
    /// </summary>
    [ObservableProperty]
    private bool _openChestsAlongWay = true;

    /// <summary>
    /// 本轮开图完成后是否自动衔接启动智能主线/世界任务。
    /// </summary>
    [ObservableProperty]
    private bool _continueMainStoryAfterUnlock = true;

    /// <summary>
    /// 单次运行最多尝试解锁的点位数。
    /// </summary>
    [ObservableProperty]
    private int _maxTargetsPerRun = 20;

    /// <summary>
    /// 单个点位最长允许尝试的分钟数（超时自动跳过前往下一个）。
    /// </summary>
    [ObservableProperty]
    private int _maxMinutesPerTarget = 4;
}
