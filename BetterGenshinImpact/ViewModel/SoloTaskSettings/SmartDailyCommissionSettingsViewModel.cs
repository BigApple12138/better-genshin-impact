using System;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.Service.Interface;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.SoloTaskSettings;

/// <summary>
/// 智能每日委托在新一条龙与任务计划中的专属设置卡片：
/// 维护本地草稿并在 <see cref="CollectChanges"/> 正式提交时才写回全局 <see cref="SmartTaskConfig"/>，
/// 确保弹窗点“取消”不会篡改全局配置，同时在新一条龙即时编辑页中仍能随保存立即生效。
/// </summary>
public partial class SmartDailyCommissionSettingsViewModel : SoloTaskSettingsViewModel
{
    /// <inheritdoc />
    public override string[] EditedParameterNames => [];

    /// <summary>全局智能任务配置。</summary>
    private readonly SmartTaskConfig _smartConfig;

    /// <summary>配置根（用于只读回退展示自动连招模型名称）。</summary>
    private readonly AllConfig? _config;

    /// <summary>载入与最近提交时的快照值。</summary>
    private int _originalMaxMinutes;
    private int _originalMaxLlmCalls;
    private bool _originalPlanOnly;

    /// <summary>整轮最长运行时长（分钟）；0 或负数回退默认 45 分钟。</summary>
    [ObservableProperty] private int _maxMinutes;

    /// <summary>单轮最大 LLM 调用次数；0 或负数回退默认 80 次。</summary>
    [ObservableProperty] private int _maxLlmCalls;

    /// <summary>是否仅规划试运行（只读取委托并输出计划，不执行实际操作）。</summary>
    [ObservableProperty] private bool _planOnly;

    /// <summary>
    /// 当前生效的主模型摘要（优先统一模型引用，其次旧模型名，最后回退自动连招模型）。
    /// </summary>
    public string EffectiveModelSummary
    {
        get
        {
            var unifiedModel = _config?.LlmConfig.Find(_smartConfig.SelectedModel, allowsFishRelief: false)?.Model.Name?.Trim();
            if (!string.IsNullOrEmpty(unifiedModel) && _smartConfig.SelectedModel != null)
            {
                return unifiedModel;
            }

            var smartModel = _smartConfig.ModelName?.Trim();
            if (!string.IsNullOrEmpty(smartModel))
            {
                return smartModel;
            }

            var comboModel = _config?.LlmConfig.Find(_config.AutoComboBuildConfig.SelectedModel, allowsFishRelief: false)?.Model.Name?.Trim();
            return !string.IsNullOrEmpty(comboModel) ? $"{comboModel}（复用统一模型配置）" : "未配置（请在 AI 助手或模型管理中添加）";
        }
    }

    /// <summary>
    /// 通过 <see cref="IConfigService.Get"/> 跟随当前界面账号读取智能任务配置。
    /// </summary>
    /// <param name="original">节点参数快照。</param>
    /// <param name="configService">配置服务（可空）。</param>
    [ActivatorUtilitiesConstructor]
    public SmartDailyCommissionSettingsViewModel(JObject original, IConfigService? configService = null)
        : this(original, configService?.Get())
    {
    }

    /// <summary>
    /// 初始化智能每日委托专属设置卡片（草稿隔离，未提交前不修改全局配置）。
    /// </summary>
    /// <param name="original">节点参数快照（本任务使用全局配置，不写节点参数）。</param>
    /// <param name="config">配置根（可空，仅用于测试隔离）。</param>
    public SmartDailyCommissionSettingsViewModel(JObject original, AllConfig? config) : base(original)
    {
        _config = config;
        _smartConfig = config?.SmartTaskConfig ?? new SmartTaskConfig();
        _originalMaxMinutes = _smartConfig.MaxMinutes;
        _originalMaxLlmCalls = _smartConfig.MaxLlmCalls;
        _originalPlanOnly = _smartConfig.PlanOnly;
        _maxMinutes = _originalMaxMinutes;
        _maxLlmCalls = _originalMaxLlmCalls;
        _planOnly = _originalPlanOnly;
    }

    /// <inheritdoc />
    public override void CollectChanges(JObject changes)
    {
        // 智能每日委托为 NoParam 任务，正式提交时才将有变化的草稿值写回全局 SmartTaskConfig
        var clampedMinutes = Math.Clamp(MaxMinutes, 0, 180);
        if (clampedMinutes != _originalMaxMinutes)
        {
            _smartConfig.MaxMinutes = clampedMinutes;
            _originalMaxMinutes = clampedMinutes;
        }

        var clampedCalls = Math.Clamp(MaxLlmCalls, 0, 300);
        if (clampedCalls != _originalMaxLlmCalls)
        {
            _smartConfig.MaxLlmCalls = clampedCalls;
            _originalMaxLlmCalls = clampedCalls;
        }

        if (PlanOnly != _originalPlanOnly)
        {
            _smartConfig.PlanOnly = PlanOnly;
            _originalPlanOnly = PlanOnly;
        }
    }
}
