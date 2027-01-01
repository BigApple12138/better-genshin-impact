using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoCrystalFly;

/// <summary>
/// 自动采晶蝶任务配置：支持按背包晶核库存门控跳过、防惊飞自动切队、
/// 枫丹水下路线优先排序与采集期安全极速拾取。
/// </summary>
public partial class AutoCrystalFlyConfig : ObservableObject
{
    /// <summary>
    /// 运行前是否先检查背包「晶核」数量（达标时自动跳过采集）。
    /// </summary>
    [ObservableProperty]
    private bool _checkInventoryBeforeRun = true;

    /// <summary>
    /// 晶核库存安全下限：库存达到或超过该值时跳过本次采集；设为 0 表示每次强制采集。
    /// </summary>
    [ObservableProperty]
    private int _targetCrystalCoreCount = 60;

    /// <summary>
    /// 单次运行最多执行的晶蝶路线数（默认 8 条高密度/极速短线，实测约 2 分 20 秒）。
    /// </summary>
    [ObservableProperty]
    private int _maxRoutesPerRun = 8;

    /// <summary>
    /// 可选指定采集队伍名（建议包含早柚或瑶瑶防惊飞）；留空且启用 LLM 选队时自动挑选。
    /// </summary>
    [ObservableProperty]
    private string _partyName = string.Empty;

    /// <summary>
    /// 可选自定义晶蝶路线目录；留空时自动扫描 User\AutoPathing\CrystalFly 与 User\AutoPathing 下相关路线。
    /// </summary>
    [ObservableProperty]
    private string _routeDirectory = string.Empty;

    /// <summary>
    /// 是否优先执行枫丹水下不惊飞路线（其次洞穴路线，最后陆地路线）。
    /// </summary>
    [ObservableProperty]
    private bool _preferUnderwaterRoutes = true;

    /// <summary>
    /// 采晶蝶期间是否启用排除聊天气泡/设置图标的安全极速拾取（降低漏抓率）。
    /// </summary>
    [ObservableProperty]
    private bool _enableFastPick = true;
}
