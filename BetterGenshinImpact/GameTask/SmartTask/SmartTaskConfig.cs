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
    /// 全托管人工接管等待超时分钟数：大于 0 时到期自动执行 <see cref="HumanTakeoverTimeoutAction"/>；0 表示一直等待。
    /// </summary>
    [ObservableProperty]
    private int _humanTakeoverTimeoutMinutes = 5;

    /// <summary>
    /// 人工接管等待超时后的默认动作（"skip" 跳过当前卡住子步骤继续，"abort" 终止本次任务）。
    /// </summary>
    [ObservableProperty]
    private string _humanTakeoverTimeoutAction = "skip";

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

    /// <summary>
    /// 将配置的接管超时动作文本解析为枚举值；"abort" 返回 <see cref="SmartTakeoverResolution.Abort"/>，其余默认跳过。
    /// </summary>
    /// <param name="action">配置字符串。</param>
    /// <returns>超时后自动执行的接管决策。</returns>
    public static SmartTakeoverResolution ResolveTakeoverTimeoutAction(string? action)
    {
        return string.Equals(action?.Trim(), "abort", System.StringComparison.OrdinalIgnoreCase)
            ? SmartTakeoverResolution.Abort
            : SmartTakeoverResolution.SkipStep;
    }
}
