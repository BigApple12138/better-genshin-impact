using System;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.Service.Interface;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.SoloTaskSettings;

/// <summary>
/// 自动采晶蝶任务的专属设置草稿；覆盖 auto_crystal_fly 的全部 7 个可选覆盖参数。
/// 未在任务参数中显式填写的字段自动回退显示全局 <see cref="AutoCrystalFlyConfig"/> 默认值，避免出现误导性的 false / 0。
/// </summary>
public partial class AutoCrystalFlySettingsViewModel : SoloTaskSettingsViewModel
{
    /// <inheritdoc />
    public override string[] EditedParameterNames =>
    [
        "check_inventory_before_run",
        "target_crystal_core_count",
        "max_routes_per_run",
        "party_name",
        "route_directory",
        "prefer_underwater_routes",
        "enable_fast_pick"
    ];

    /// <summary>载入时的快照值。</summary>
    private readonly bool _originalCheckInventory;
    private readonly int _originalTargetCount;
    private readonly int _originalMaxRoutes;
    private readonly string _originalPartyName;
    private readonly string _originalRouteDirectory;
    private readonly bool _originalPreferUnderwater;
    private readonly bool _originalEnableFastPick;

    /// <summary>运行前是否先检查背包晶核库存。</summary>
    [ObservableProperty] private bool _checkInventoryBeforeRun;

    /// <summary>晶核库存安全下限（0 表示每次强制采集）。</summary>
    [ObservableProperty] private int _targetCrystalCoreCount;

    /// <summary>单次运行最多执行的晶蝶路线数（1–20）。</summary>
    [ObservableProperty] private int _maxRoutesPerRun;

    /// <summary>采集队伍名称（留空则沿用当前队伍或交由智能选队）。</summary>
    [ObservableProperty] private string _partyName;

    /// <summary>自定义晶蝶路线目录（留空则自动扫描默认与社区仓库目录）。</summary>
    [ObservableProperty] private string _routeDirectory;

    /// <summary>是否优先执行枫丹水下不惊飞路线。</summary>
    [ObservableProperty] private bool _preferUnderwaterRoutes;

    /// <summary>是否启用安全极速拾取。</summary>
    [ObservableProperty] private bool _enableFastPick;

    /// <summary>
    /// 通过 <see cref="IConfigService.Get"/> 跟随当前界面账号读取默认配置，避免多账号并发运行时读错运行账号。
    /// </summary>
    /// <param name="original">当前有效参数快照。</param>
    /// <param name="configService">配置服务（可空）。</param>
    [ActivatorUtilitiesConstructor]
    public AutoCrystalFlySettingsViewModel(JObject original, IConfigService? configService = null)
        : this(original, configService?.Get())
    {
    }

    /// <summary>
    /// 从当前有效参数读取自动采晶蝶设置；未显式覆盖的字段从指定配置根读取默认值展示。
    /// </summary>
    /// <param name="original">当前有效参数快照。</param>
    /// <param name="config">全局配置根（可空，仅用于测试隔离）。</param>
    public AutoCrystalFlySettingsViewModel(JObject original, AllConfig? config) : base(original)
    {
        var defaults = config?.AutoCrystalFlyConfig ?? new AutoCrystalFlyConfig();

        _originalCheckInventory = ReadBoolOrFallback(Original, "check_inventory_before_run", defaults.CheckInventoryBeforeRun);
        _originalTargetCount = Math.Clamp(ReadIntOrFallback(Original, "target_crystal_core_count", defaults.TargetCrystalCoreCount), 0, 9999);
        _originalMaxRoutes = Math.Clamp(ReadIntOrFallback(Original, "max_routes_per_run", defaults.MaxRoutesPerRun), 1, 20);
        _originalPartyName = ReadStringOrFallback(Original, "party_name", defaults.PartyName);
        _originalRouteDirectory = ReadStringOrFallback(Original, "route_directory", defaults.RouteDirectory);
        _originalPreferUnderwater = ReadBoolOrFallback(Original, "prefer_underwater_routes", defaults.PreferUnderwaterRoutes);
        _originalEnableFastPick = ReadBoolOrFallback(Original, "enable_fast_pick", defaults.EnableFastPick);

        _checkInventoryBeforeRun = _originalCheckInventory;
        _targetCrystalCoreCount = _originalTargetCount;
        _maxRoutesPerRun = _originalMaxRoutes;
        _partyName = _originalPartyName;
        _routeDirectory = _originalRouteDirectory;
        _preferUnderwaterRoutes = _originalPreferUnderwater;
        _enableFastPick = _originalEnableFastPick;
    }

    /// <inheritdoc />
    public override void CollectChanges(JObject changes)
    {
        WriteBool(changes, "check_inventory_before_run", _originalCheckInventory, CheckInventoryBeforeRun);
        WriteInt(changes, "target_crystal_core_count", _originalTargetCount, Math.Clamp(TargetCrystalCoreCount, 0, 9999));
        WriteInt(changes, "max_routes_per_run", _originalMaxRoutes, Math.Clamp(MaxRoutesPerRun, 1, 20));
        WriteString(changes, "party_name", _originalPartyName, PartyName ?? string.Empty);
        WriteString(changes, "route_directory", _originalRouteDirectory, RouteDirectory ?? string.Empty);
        WriteBool(changes, "prefer_underwater_routes", _originalPreferUnderwater, PreferUnderwaterRoutes);
        WriteBool(changes, "enable_fast_pick", _originalEnableFastPick, EnableFastPick);
    }

    private static bool ReadBoolOrFallback(JObject values, string name, bool fallback)
    {
        return values[name] is { Type: JTokenType.Boolean } token ? token.Value<bool>() : fallback;
    }

    private static int ReadIntOrFallback(JObject values, string name, int fallback)
    {
        return values[name] is { Type: JTokenType.Integer } token ? token.Value<int>() : fallback;
    }

    private static string ReadStringOrFallback(JObject values, string name, string fallback)
    {
        return values[name] is JValue { Value: string text } ? text : fallback;
    }
}
