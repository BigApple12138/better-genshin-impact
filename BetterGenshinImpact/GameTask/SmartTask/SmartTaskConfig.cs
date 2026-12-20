using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// AgentGI 统一智能任务与大模型配置。
/// 优先使用此处填写的服务商、地址、密钥与双模型配置；留空字段自动回退复用“自动连招”配置（<c>AutoComboBuildConfig</c>），保持完全向后兼容。
/// </summary>
public partial class SmartTaskConfig : ObservableObject
{
    /// <summary>
    /// 统一 LLM 服务商（OpenAiCompatible / Anthropic）；留空则回退至自动连招配置。
    /// </summary>
    [ObservableProperty]
    private string _provider = "";

    /// <summary>
    /// 统一 LLM 服务地址；留空则回退至自动连招配置。
    /// </summary>
    [ObservableProperty]
    private string _endpoint = "";

    /// <summary>
    /// 统一 LLM 密钥；留空则回退至自动连招配置。
    /// </summary>
    [ObservableProperty]
    private string _apiKey = "";

    /// <summary>
    /// 主决策/规划强模型名（Planner）；留空则回退至自动连招配置里的模型。
    /// </summary>
    [ObservableProperty]
    private string _modelName = "";

    /// <summary>
    /// 可选的快/低成本视觉执行模型名（FastExecutor）；配合 <see cref="EnableDualModelRouting"/> 在常规步骤降本提速。
    /// </summary>
    [ObservableProperty]
    private string _fastVisionModelName = "";

    /// <summary>
    /// 是否启用双模型路由（常规视觉步骤走快模型，首步规划/卡滞纠偏/人工接管恢复/终局校验升级到强模型）。
    /// </summary>
    [ObservableProperty]
    private bool _enableDualModelRouting = false;

    /// <summary>
    /// 是否允许 Agent 在遇到高风险操作、3D 地形卡死或复杂解谜时暂停并请求人工接管（Human-in-the-Loop）。
    /// </summary>
    [ObservableProperty]
    private bool _enableHumanTakeover = true;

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
