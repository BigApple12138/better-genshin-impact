using System;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoWonderland;
using BetterGenshinImpact.Service.Interface;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.SoloTaskSettings;

/// <summary>
/// 智能奇域挑战任务的专属设置草稿；覆盖 auto_wonderland 的全部 8 个可选覆盖参数。
/// 未在任务参数中显式填写的字段自动回退显示全局 <see cref="AutoWonderlandConfig"/> 默认值。
/// </summary>
public partial class AutoWonderlandSettingsViewModel : SoloTaskSettingsViewModel
{
    /// <inheritdoc />
    public override string[] EditedParameterNames =>
    [
        "prefer_room_mode",
        "target_rounds_per_run",
        "min_stay_seconds",
        "max_stage_seconds",
        "max_total_minutes",
        "preferred_stage_keywords",
        "use_llm_vision_fallback",
        "auto_claim_rewards"
    ];

    private readonly bool _originalPreferRoomMode;
    private readonly int _originalTargetRounds;
    private readonly int _originalMinStaySeconds;
    private readonly int _originalMaxStageSeconds;
    private readonly int _originalMaxTotalMinutes;
    private readonly string _originalPreferredKeywords;
    private readonly bool _originalUseLlmFallback;
    private readonly bool _originalAutoClaimRewards;

    /// <summary>是否优先创建房间单人开局。</summary>
    [ObservableProperty] private bool _preferRoomMode;

    /// <summary>单次运行最多挑战局数（1–12）。</summary>
    [ObservableProperty] private int _targetRoundsPerRun;

    /// <summary>单局最低停留秒数（15–300）。</summary>
    [ObservableProperty] private int _minStaySeconds;

    /// <summary>单局最长停留秒数（45–600）。</summary>
    [ObservableProperty] private int _maxStageSeconds;

    /// <summary>整任务总时长硬熔断上限（5–60 分钟）。</summary>
    [ObservableProperty] private int _maxTotalMinutes;

    /// <summary>可选优先奇域名称或关卡码。</summary>
    [ObservableProperty] private string _preferredStageKeywords;

    /// <summary>是否启用稀疏多模态 LLM 视觉兜底。</summary>
    [ObservableProperty] private bool _useLlmVisionFallback;

    /// <summary>结束后是否自动领取奖励。</summary>
    [ObservableProperty] private bool _autoClaimRewards;

    /// <summary>
    /// 通过 <see cref="IConfigService.Get"/> 跟随当前界面账号读取默认配置。
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public AutoWonderlandSettingsViewModel(JObject original, IConfigService? configService = null)
        : this(original, configService?.Get())
    {
    }

    /// <summary>
    /// 从当前有效参数读取智能奇域设置；未显式覆盖的字段从指定配置根读取默认值展示。
    /// </summary>
    public AutoWonderlandSettingsViewModel(JObject original, AllConfig? config) : base(original)
    {
        var defaults = config?.AutoWonderlandConfig ?? new AutoWonderlandConfig();

        _originalPreferRoomMode = ReadBoolOrFallback(Original, "prefer_room_mode", defaults.PreferRoomMode);
        _originalTargetRounds = Math.Clamp(ReadIntOrFallback(Original, "target_rounds_per_run", defaults.TargetRoundsPerRun), 1, 12);
        _originalMinStaySeconds = Math.Clamp(ReadIntOrFallback(Original, "min_stay_seconds", defaults.MinStaySeconds), 15, 300);
        _originalMaxStageSeconds = Math.Clamp(ReadIntOrFallback(Original, "max_stage_seconds", defaults.MaxStageSeconds), 45, 600);
        _originalMaxTotalMinutes = Math.Clamp(ReadIntOrFallback(Original, "max_total_minutes", defaults.MaxTotalMinutes), 5, 60);
        _originalPreferredKeywords = ReadStringOrFallback(Original, "preferred_stage_keywords", defaults.PreferredStageKeywords);
        _originalUseLlmFallback = ReadBoolOrFallback(Original, "use_llm_vision_fallback", defaults.UseLlmVisionFallback);
        _originalAutoClaimRewards = ReadBoolOrFallback(Original, "auto_claim_rewards", defaults.AutoClaimRewards);

        _preferRoomMode = _originalPreferRoomMode;
        _targetRoundsPerRun = _originalTargetRounds;
        _minStaySeconds = _originalMinStaySeconds;
        _maxStageSeconds = _originalMaxStageSeconds;
        _maxTotalMinutes = _originalMaxTotalMinutes;
        _preferredStageKeywords = _originalPreferredKeywords;
        _useLlmVisionFallback = _originalUseLlmFallback;
        _autoClaimRewards = _originalAutoClaimRewards;
    }

    /// <inheritdoc />
    public override void CollectChanges(JObject changes)
    {
        WriteBool(changes, "prefer_room_mode", _originalPreferRoomMode, PreferRoomMode);
        WriteInt(changes, "target_rounds_per_run", _originalTargetRounds, Math.Clamp(TargetRoundsPerRun, 1, 12));
        WriteInt(changes, "min_stay_seconds", _originalMinStaySeconds, Math.Clamp(MinStaySeconds, 15, 300));
        WriteInt(changes, "max_stage_seconds", _originalMaxStageSeconds, Math.Clamp(MaxStageSeconds, 45, 600));
        WriteInt(changes, "max_total_minutes", _originalMaxTotalMinutes, Math.Clamp(MaxTotalMinutes, 5, 60));
        WriteString(changes, "preferred_stage_keywords", _originalPreferredKeywords, PreferredStageKeywords ?? string.Empty);
        WriteBool(changes, "use_llm_vision_fallback", _originalUseLlmFallback, UseLlmVisionFallback);
        WriteBool(changes, "auto_claim_rewards", _originalAutoClaimRewards, AutoClaimRewards);
    }

    private static bool ReadBoolOrFallback(JObject values, string name, bool fallback)
        => values[name] is { Type: JTokenType.Boolean } token ? token.Value<bool>() : fallback;

    private static int ReadIntOrFallback(JObject values, string name, int fallback)
        => values[name] is { Type: JTokenType.Integer } token ? token.Value<int>() : fallback;

    private static string ReadStringOrFallback(JObject values, string name, string fallback)
        => values[name] is JValue { Value: string text } ? text : fallback;
}
