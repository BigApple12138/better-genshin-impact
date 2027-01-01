using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoWonderland;

/// <summary>
/// 智能奇域挑战配置：适配千星奇域任意限时活动页与常驻挑战，
/// 支持单人创建房间（一局同时推进游玩次数/房间次数/不同奇域）、挂机保活、稀疏 LLM 视觉兜底与本地避坑记忆。
/// </summary>
public partial class AutoWonderlandConfig : ObservableObject
{
    /// <summary>
    /// 是否优先点击「创建房间」单人开局（一局同时推进普通游玩、房间/组队、不同奇域 3 条任务）；
    /// 若房间模式不可用或需要多人则自动降级单人游玩。
    /// </summary>
    [ObservableProperty]
    private bool _preferRoomMode = true;

    /// <summary>
    /// 单次运行最多挑战局数（1–12）；检测到当前活动目标全部达标后会自动提前结束。
    /// </summary>
    [ObservableProperty]
    private int _targetRoundsPerRun = 6;

    /// <summary>
    /// 单局最低停留秒数（15–300），防止进局秒退导致活动任务不计数。
    /// </summary>
    [ObservableProperty]
    private int _minStaySeconds = 75;

    /// <summary>
    /// 单局最长等待/停留秒数（45–600），超时后强制退出当前奇域避免卡死。
    /// </summary>
    [ObservableProperty]
    private int _maxStageSeconds = 180;

    /// <summary>
    /// 整任务总时长硬熔断上限（5–60 分钟）。
    /// </summary>
    [ObservableProperty]
    private int _maxTotalMinutes = 25;

    /// <summary>
    /// 可选优先奇域名称或关卡码（多个用逗号或换行分隔）；留空时自动从活动页与专题页挑选。
    /// </summary>
    [ObservableProperty]
    private string _preferredStageKeywords = string.Empty;

    /// <summary>
    /// 是否启用稀疏多模态 LLM 视觉兜底（仅在 OCR 找不到按钮或遇到 UGC 自定义弹窗时调用，常规流程 0 调用）。
    /// </summary>
    [ObservableProperty]
    private bool _useLlmVisionFallback = true;

    /// <summary>
    /// 达标或挑战结束后是否自动点击「查看奖励」领取活动奖励。
    /// </summary>
    [ObservableProperty]
    private bool _autoClaimRewards = true;
}
