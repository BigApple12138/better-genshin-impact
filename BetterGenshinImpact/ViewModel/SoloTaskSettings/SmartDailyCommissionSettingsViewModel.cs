using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.SmartTask;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.SoloTaskSettings;

/// <summary>
/// 智能每日委托在新一条龙与任务计划中的专属设置卡片：
/// 直接联动并展示全局 <see cref="SmartTaskConfig"/> 的常用预算与试运行开关，并只读提示当前生效的模型名称。
/// </summary>
public partial class SmartDailyCommissionSettingsViewModel : SoloTaskSettingsViewModel
{
    /// <inheritdoc />
    public override string[] EditedParameterNames => [];

    /// <summary>全局智能任务配置。</summary>
    private readonly SmartTaskConfig _smartConfig;

    /// <summary>配置根（用于只读回退展示自动连招模型名称）。</summary>
    private readonly AllConfig? _config;

    /// <summary>
    /// 整轮最长运行时长（分钟）；0 或负数回退默认 45 分钟。
    /// </summary>
    public int MaxMinutes
    {
        get => _smartConfig.MaxMinutes;
        set
        {
            if (_smartConfig.MaxMinutes != value)
            {
                _smartConfig.MaxMinutes = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// 单轮最大 LLM 调用次数；0 或负数回退默认 80 次。
    /// </summary>
    public int MaxLlmCalls
    {
        get => _smartConfig.MaxLlmCalls;
        set
        {
            if (_smartConfig.MaxLlmCalls != value)
            {
                _smartConfig.MaxLlmCalls = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// 是否仅规划试运行（只读取委托并输出计划，不执行实际操作）。
    /// </summary>
    public bool PlanOnly
    {
        get => _smartConfig.PlanOnly;
        set
        {
            if (_smartConfig.PlanOnly != value)
            {
                _smartConfig.PlanOnly = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// 当前生效的主模型摘要（优先智能任务配置，留空回退自动连招配置）。
    /// </summary>
    public string EffectiveModelSummary
    {
        get
        {
            var smartModel = _smartConfig.ModelName?.Trim();
            if (!string.IsNullOrEmpty(smartModel))
            {
                return smartModel;
            }

            var comboModel = _config?.AutoComboBuildConfig.ModelName?.Trim();
            return !string.IsNullOrEmpty(comboModel) ? $"{comboModel}（复用自动连招）" : "未配置（请到 Agent 控制台或自动连招卡片填写）";
        }
    }

    /// <summary>
    /// 初始化智能每日委托专属设置卡片。
    /// </summary>
    /// <param name="original">节点参数快照（本任务使用全局配置，不写节点参数）。</param>
    /// <param name="config">全局配置根（可空，仅用于测试隔离）。</param>
    public SmartDailyCommissionSettingsViewModel(JObject original, AllConfig? config = null) : base(original)
    {
        _config = config;
        _smartConfig = config?.SmartTaskConfig ?? new SmartTaskConfig();
    }

    /// <inheritdoc />
    public override void CollectChanges(JObject changes)
    {
        // 智能每日委托为 NoParam 任务，常用开关直接写入全局 SmartTaskConfig（随 ConfigService 自动保存）
    }
}
