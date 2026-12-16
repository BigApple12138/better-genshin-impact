using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// LLM 智能选队配置。
/// 服务地址、密钥和服务商复用“自动连招”卡片里的 LLM 配置（<c>AutoComboBuildConfig</c>）。
/// </summary>
public partial class LlmPartySelectConfig : ObservableObject
{
    /// <summary>
    /// 是否启用。关闭时完全沿用一条龙里手填的队伍名。
    /// </summary>
    [ObservableProperty]
    private bool _enabled;

    /// <summary>
    /// 选队专用的模型名；留空则使用“自动连招”里配置的模型。
    /// 选队只需要一次简短回复，建议用响应快的模型。
    /// </summary>
    [ObservableProperty]
    private string _modelName = "";

    /// <summary>
    /// 候选队伍，每行一个，格式为「队伍名|适用场景说明」，说明可省略。
    /// 队伍名必须与游戏内队伍名完全一致。
    /// 例如：
    /// 日常队|万叶+班尼特，适合跑图、委托和杂项战斗
    /// 雷国|高输出，适合刷秘境和首领
    /// </summary>
    [ObservableProperty]
    private string _candidates = "";

    /// <summary>
    /// 追加给选队 LLM 的额外要求，留空则不追加。
    /// </summary>
    [ObservableProperty]
    private string _extraPrompt = "";

    /// <summary>
    /// 单次调用的超时秒数，超时后回退到手填队伍名。
    /// </summary>
    [ObservableProperty]
    private int _timeoutSeconds = 30;
}
