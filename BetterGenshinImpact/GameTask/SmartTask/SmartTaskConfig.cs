using BetterGenshinImpact.Core.Llm;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务配置：模型优先复用上游统一的 <see cref="LlmConfig"/>（<see cref="SelectedModel"/>），
/// 并保留旧的 Provider/Endpoint/ApiKey/ModelName 字段以向下兼容已有配置文件。
/// </summary>
public partial class SmartTaskConfig : ObservableObject
{
    /// <summary>
    /// 智能任务主模型引用（与 AI 助手 / 自动连招共用统一模型管理）。
    /// </summary>
    [ObservableProperty]
    private LlmModelReference? _selectedModel;

    /// <summary>
    /// 可选的快/低成本视觉执行模型引用（配合 <see cref="EnableDualModelRouting"/> 使用）。
    /// </summary>
    [ObservableProperty]
    private LlmModelReference? _fastVisionModel;

    /// <summary>
    /// [兼容旧配置] LLM 服务商（OpenAi / Anthropic）；新配置请使用 <see cref="SelectedModel"/>。
    /// </summary>
    [ObservableProperty]
    private string _provider = "";

    /// <summary>
    /// [兼容旧配置] LLM 服务地址；新配置请使用 <see cref="SelectedModel"/>。
    /// </summary>
    [ObservableProperty]
    private string _endpoint = "";

    /// <summary>
    /// [兼容旧配置] LLM 密钥；新配置请使用统一模型管理（Windows 凭据管理器）。
    /// </summary>
    [ObservableProperty]
    private string _apiKey = "";

    /// <summary>
    /// [兼容旧配置] 主决策/规划模型名覆盖；新配置请使用 <see cref="SelectedModel"/>。
    /// </summary>
    [ObservableProperty]
    private string _modelName = "";

    /// <summary>
    /// [兼容旧配置] 快视觉执行模型名；新配置请使用 <see cref="FastVisionModel"/>。
    /// </summary>
    [ObservableProperty]
    private string _fastVisionModelName = "";

    /// <summary>
    /// 是否启用双模型路由（常规视觉步骤走快模型，首步规划/卡滞纠偏/终局校验升级到强模型）。
    /// </summary>
    [ObservableProperty]
    private bool _enableDualModelRouting = false;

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
    /// 整轮运行的最长分钟数：大于 0 时到点自动停止；0 或负数使用任务默认上限（每日委托默认 45 分钟），始终存在绝对时长上限。
    /// </summary>
    [ObservableProperty]
    private int _maxMinutes = 45;

    /// <summary>
    /// 单轮运行允许调用 LLM 的最大次数：大于 0 时到限后转确定性回退；0 或负数使用任务默认上限（每日委托默认 80 次）。
    /// </summary>
    [ObservableProperty]
    private int _maxLlmCalls = 80;

    /// <summary>
    /// 单次 LLM 请求的超时秒数。
    /// </summary>
    [ObservableProperty]
    private int _llmTimeoutSeconds = 20;

    /// <summary>
    /// 智能任务运行期间是否启用红血/复活自动吃药触发器（需装备便携营养袋）。
    /// </summary>
    [ObservableProperty]
    private bool _enableAutoEatInSmartTask = true;

    /// <summary>
    /// 智能战斗前与按需技能是否允许自动切换队伍。
    /// </summary>
    [ObservableProperty]
    private bool _enableAutoPartySwitch = true;

    /// <summary>
    /// 智能主线/世界任务完成一章后，是否自动按 J 切换并继续推进下一章/下一幕。
    /// </summary>
    [ObservableProperty]
    private bool _continueNextStoryChapter = true;
}
