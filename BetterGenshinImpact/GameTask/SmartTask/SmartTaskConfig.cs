using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托配置。
/// 服务地址、密钥与服务商复用“自动连招”里的 LLM 配置（<c>AutoComboBuildConfig</c>）。
/// </summary>
public partial class SmartTaskConfig : ObservableObject
{
    /// <summary>
    /// 决策专用的模型名；留空则使用“自动连招”里配置的模型。
    /// </summary>
    [ObservableProperty]
    private string _modelName = "";

    /// <summary>
    /// 是否随 LLM 请求发送压缩截图（默认开启；关闭后为纯 OCR 文本模式）。
    /// </summary>
    [ObservableProperty]
    private bool _sendScreenshots = true;

    /// <summary>
    /// 试运行模式：只读取委托列表并让 LLM 输出一次计划日志，不执行任何游戏操作。
    /// </summary>
    [ObservableProperty]
    private bool _planOnly = false;

    /// <summary>
    /// 整轮运行的最长分钟数，超时后停止任务。默认 40：4 条每日委托含跑图与重试通常需要 10~30 分钟。
    /// </summary>
    [ObservableProperty]
    private int _maxMinutes = 40;

    /// <summary>
    /// 单轮运行允许调用 LLM 的最大次数，达到上限后只走确定性回退。
    /// 默认 40：4 条每日委托完整流程通常需要 15~30 次决策，12 次在第一条委托中途就会耗尽。
    /// </summary>
    [ObservableProperty]
    private int _maxLlmCalls = 40;

    /// <summary>
    /// 单次 LLM 请求的超时秒数。
    /// </summary>
    [ObservableProperty]
    private int _llmTimeoutSeconds = 20;
}
