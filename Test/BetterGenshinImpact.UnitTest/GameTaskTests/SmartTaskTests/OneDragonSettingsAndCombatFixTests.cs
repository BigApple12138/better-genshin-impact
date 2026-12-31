using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using SmartAutoFightSkill = BetterGenshinImpact.GameTask.SmartTask.Skills.AutoFightSkill;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.View.Pages.SoloTaskSettings;
using BetterGenshinImpact.ViewModel.SoloTaskSettings;
using Newtonsoft.Json.Linq;
using System.Reflection;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 覆盖本次复盘修复：八重多段 E 铺场冷却下限、路径首点过远拦截、未接敌禁拾取、
/// 以及新一条龙中自动采晶蝶与智能每日委托专属设置卡片与中文元数据。
/// </summary>
public sealed class OneDragonSettingsAndCombatFixTests
{
    [Fact]
    public void UseSkillTimes_MultiChargeFloorCd_ProtectsTeamRotation()
    {
        // 八重神子 3 段 E 铺满杀生樱后，游戏 UI 读到的往往只有单层充能冷却 (0.7~3.8s)，应拉升到 11.5s
        Assert.Equal(11.5, UseSkillTimes.ResolveMultiChargeFloorCdSeconds("八重神子", 3, 2.1));
        Assert.Equal(11.5, UseSkillTimes.ResolveMultiChargeFloorCdSeconds("八重神子", 3, 0));
        Assert.Equal(13.0, UseSkillTimes.ResolveMultiChargeFloorCdSeconds("八重神子", 3, 13.0));
        // 单段 E 不干预
        Assert.Equal(2.1, UseSkillTimes.ResolveMultiChargeFloorCdSeconds("八重神子", 1, 2.1));
        // 其他多段充能角色保留 6s 最小间隔
        Assert.Equal(6.0, UseSkillTimes.ResolveMultiChargeFloorCdSeconds("魈", 2, 1.5));
        Assert.Equal(10.0, UseSkillTimes.ResolveMultiChargeFloorCdSeconds("魈", 2, 10.0));
    }

    [Fact]
    public void ESkillCdTracker_ClearByName_OnlyClearsTargetAvatar()
    {
        ESkillCdTracker.Clear();
        ESkillCdTracker.Record("八重神子", 11.5);
        ESkillCdTracker.Record("夜兰", 9.0);

        ESkillCdTracker.Clear("八重神子");

        Assert.True(ESkillCdTracker.GetRemainingCd("八重神子") <= 0);
        Assert.True(ESkillCdTracker.GetRemainingCd("夜兰") > 5.0);
        ESkillCdTracker.Clear();
    }

    [Fact]
    public void TeleportNearObjective_ShouldSkipMatchedPathWithoutTeleport()
    {
        var pathWithoutTp = new PathingTask
        {
            Positions = [new Waypoint { X = -899.8, Y = 1907.9, Type = "path" }]
        };
        var pathWithTp = new PathingTask
        {
            Positions = [new Waypoint { X = -899.8, Y = 1907.9, Type = "teleport" }]
        };

        var farPlayer = new MapCoordinate(-700, 1400, "Teyvat");
        var nearPlayer = new MapCoordinate(-880, 1890, "Teyvat");
        var otherMapPlayer = new MapCoordinate(-700, 1400, "Enkanomiya");

        Assert.True(TeleportNearObjectiveSkill.ShouldSkipMatchedPathWithoutTeleport(pathWithoutTp, farPlayer));
        Assert.False(TeleportNearObjectiveSkill.ShouldSkipMatchedPathWithoutTeleport(pathWithoutTp, nearPlayer));
        Assert.False(TeleportNearObjectiveSkill.ShouldSkipMatchedPathWithoutTeleport(pathWithTp, farPlayer));
        Assert.False(TeleportNearObjectiveSkill.ShouldSkipMatchedPathWithoutTeleport(pathWithoutTp, otherMapPlayer));
    }

    [Fact]
    public void AutoFightSkill_BuildOverworldFightParam_RespectsAllowPostFightPickup()
    {
        var configProperty = typeof(BetterGenshinImpact.Service.ConfigService).GetProperty(
            nameof(BetterGenshinImpact.Service.ConfigService.Config),
            BindingFlags.Public | BindingFlags.Static)!;
        var previous = configProperty.GetValue(null);
        try
        {
            if (previous is null)
            {
                configProperty.SetValue(null, new AllConfig());
            }

            var cfg = new AutoFightConfig { PickDropsAfterFightEnabled = true };

            var allowed = SmartAutoFightSkill.BuildOverworldFightParam("自动连招（实验）", cfg, 45, allowPostFightPickup: true);
            var blocked = SmartAutoFightSkill.BuildOverworldFightParam("自动连招（实验）", cfg, 45, allowPostFightPickup: false);

            Assert.True(allowed.PickDropsAfterFightEnabled);
            Assert.False(blocked.PickDropsAfterFightEnabled);
        }
        finally
        {
            configProperty.SetValue(null, previous);
        }
    }

    [Fact]
    public void AutoCrystalFly_PuloniaFieldNamesAndGuides_AllRegistered()
    {
        string[] keys =
        [
            "check_inventory_before_run",
            "target_crystal_core_count",
            "max_routes_per_run",
            "party_name",
            "route_directory",
            "prefer_underwater_routes",
            "enable_fast_pick"
        ];

        foreach (var key in keys)
        {
            Assert.NotEqual(key, PuloniaTaskFieldNames.GetDisplayName(key));
            Assert.False(string.IsNullOrWhiteSpace(PuloniaTaskParameterGuide.GetDescription(key)));
        }
    }

    [Fact]
    public void Avatar_MultiChargeThrottle_BlocksGetSkillCdStateAndClearsCleanly()
    {
        var avatar = (Avatar)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
        avatar.SetMultiChargeThrottle(11.5);

        // 节流期间必须直接返回 Cooldown（不依赖视觉分类器与截图）
        Assert.Equal(SkillCdState.Cooldown, avatar.GetSkillCdState());
        Assert.True(avatar.MultiChargeThrottleUntil > DateTime.UtcNow.AddSeconds(8));

        avatar.ClearMultiChargeThrottle();
        Assert.Equal(default, avatar.MultiChargeThrottleUntil);
    }

    [Fact]
    public void ESkillCdTracker_ClearMultiChargeFloors_RestoresRealCooldown()
    {
        ESkillCdTracker.Clear();
        ESkillCdTracker.RecordMultiChargeFloor("八重神子", 11.5, 2.5);
        ESkillCdTracker.RecordMultiChargeFloor("魈", 6.0, 0);

        Assert.True(ESkillCdTracker.GetRemainingCd("八重神子") > 8.0);
        Assert.True(ESkillCdTracker.GetRemainingCd("魈") > 3.0);

        ESkillCdTracker.ClearMultiChargeFloors();

        var yaeRestored = ESkillCdTracker.GetRemainingCd("八重神子");
        Assert.True(yaeRestored > 0 && yaeRestored <= 3.0);
        Assert.True(ESkillCdTracker.GetRemainingCd("魈") <= 0);
        ESkillCdTracker.Clear();
    }

    [Fact]
    public void SmartDailyCommissionSettingsViewModel_DraftDoesNotMutateConfigUntilCollectChanges()
    {
        var config = new AllConfig();
        config.SmartTaskConfig.MaxMinutes = 45;
        config.SmartTaskConfig.MaxLlmCalls = 80;
        config.SmartTaskConfig.PlanOnly = false;

        var vm = new SmartDailyCommissionSettingsViewModel(new JObject(), config);
        vm.MaxMinutes = 90;
        vm.MaxLlmCalls = 120;
        vm.PlanOnly = true;

        // 模拟弹窗点“取消”（不调用 CollectChanges），全局配置必须保持原值
        Assert.Equal(45, config.SmartTaskConfig.MaxMinutes);
        Assert.Equal(80, config.SmartTaskConfig.MaxLlmCalls);
        Assert.False(config.SmartTaskConfig.PlanOnly);

        // 模拟正式提交
        vm.CollectChanges(new JObject());
        Assert.Equal(90, config.SmartTaskConfig.MaxMinutes);
        Assert.Equal(120, config.SmartTaskConfig.MaxLlmCalls);
        Assert.True(config.SmartTaskConfig.PlanOnly);
    }

    [Fact]
    public void AutoCrystalFlySettingsViewModel_UsesConfigDefaultsAndCollectsOnlyChanges()
    {
        var config = new AllConfig();
        config.AutoCrystalFlyConfig.CheckInventoryBeforeRun = true;
        config.AutoCrystalFlyConfig.TargetCrystalCoreCount = 80;
        config.AutoCrystalFlyConfig.MaxRoutesPerRun = 5;
        config.AutoCrystalFlyConfig.PartyName = "采蝶队";
        config.AutoCrystalFlyConfig.RouteDirectory = "";
        config.AutoCrystalFlyConfig.PreferUnderwaterRoutes = true;
        config.AutoCrystalFlyConfig.EnableFastPick = true;

        var vm = new AutoCrystalFlySettingsViewModel(new JObject(), config);
        Assert.True(vm.CheckInventoryBeforeRun);
        Assert.Equal(80, vm.TargetCrystalCoreCount);
        Assert.Equal(5, vm.MaxRoutesPerRun);
        Assert.Equal("采蝶队", vm.PartyName);
        Assert.True(vm.PreferUnderwaterRoutes);
        Assert.True(vm.EnableFastPick);

        var noChanges = new JObject();
        vm.CollectChanges(noChanges);
        Assert.Empty(noChanges);

        vm.TargetCrystalCoreCount = 120;
        vm.MaxRoutesPerRun = 30; // CollectChanges 应钳制到 20
        vm.EnableFastPick = false;
        var changes = new JObject();
        vm.CollectChanges(changes);

        Assert.Equal(120, changes.Value<int>("target_crystal_core_count"));
        Assert.Equal(20, changes.Value<int>("max_routes_per_run"));
        Assert.False(changes.Value<bool>("enable_fast_pick"));
        Assert.Null(changes["party_name"]);
    }

    [Fact]
    public void DedicatedSettingsAttributes_AreRegisteredOnBothTasks()
    {
        var crystalAttr = typeof(AutoCrystalFlyTask).GetCustomAttribute<SoloTaskSettingsViewAttribute>();
        Assert.NotNull(crystalAttr);
        Assert.Equal(typeof(AutoCrystalFlySettingsView), crystalAttr!.ViewType);
        Assert.Equal(typeof(AutoCrystalFlySettingsViewModel), crystalAttr.ViewModelType);

        var commissionAttr = typeof(SmartDailyCommissionTask).GetCustomAttribute<SoloTaskSettingsViewAttribute>();
        Assert.NotNull(commissionAttr);
        Assert.Equal(typeof(SmartDailyCommissionSettingsView), commissionAttr!.ViewType);
        Assert.Equal(typeof(SmartDailyCommissionSettingsViewModel), commissionAttr.ViewModelType);
    }

    [Fact]
    public Task DedicatedSettingsViews_InstantiateAndBindOnStaThread() => RunSta(() =>
    {
        var config = new AllConfig();
        config.AutoComboBuildConfig.ModelName = "test-model";

        var crystalVm = new AutoCrystalFlySettingsViewModel(new JObject(), config);
        var crystalView = new AutoCrystalFlySettingsView { DataContext = crystalVm };
        Layout(crystalView);

        var commissionVm = new SmartDailyCommissionSettingsViewModel(new JObject(), config);
        Assert.Contains("test-model", commissionVm.EffectiveModelSummary);
        var commissionView = new SmartDailyCommissionSettingsView { DataContext = commissionVm };
        Layout(commissionView);
    });

    private static void Layout(System.Windows.FrameworkElement view)
    {
        view.Measure(new System.Windows.Size(760, double.PositiveInfinity));
        view.Arrange(new System.Windows.Rect(view.DesiredSize));
        view.UpdateLayout();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private static Task RunSta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
            finally
            {
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [Fact]
    public void CommissionPathMatcher_PrefersNearbyContinuationSegment_AndSkipsCompletedFirstStage()
    {
        var candidates = new[]
        {
            new CommissionPathMatcher.PathCandidate(
                @"C:\paths\望风海岸__新的风暴尚未出现-1.json",
                "新的风暴尚未出现-1",
                "Teyvat",
                TargetX: -1875.25,
                TargetY: 2829.44,
                HasTeleportStart: true,
                StartX: -1629.12,
                StartY: 2833.79),
            new CommissionPathMatcher.PathCandidate(
                @"C:\paths\望风海岸__新的风暴尚未出现-2-战斗段2.json",
                "新的风暴尚未出现-2-战斗段2",
                "Teyvat",
                TargetX: -1835.0,
                TargetY: 2890.0,
                HasTeleportStart: false,
                StartX: -1847.67,
                StartY: 2873.07),
            new CommissionPathMatcher.PathCandidate(
                @"C:\paths\望风海岸__新的风暴尚未出现-2-战斗段1.json",
                "新的风暴尚未出现-2-战斗段1",
                "Teyvat",
                TargetX: -1847.67,
                TargetY: 2873.07,
                HasTeleportStart: false,
                StartX: -1863.46,
                StartY: 2842.77)
        };

        // 远距起步时（无玩家坐标）应优先命中带传送起点的 -1
        var farPick = CommissionPathMatcher.MatchBestCandidate(candidates, "新的风暴尚未出现", -1876, 2828.6);
        Assert.NotNull(farPick);
        Assert.EndsWith("-1.json", farPick!.FilePath);

        // 刚和芬德对完话（玩家在 -1875.2, 2829.4，距 -2-战斗段1 起点仅 ~17.8m），即使 -1 仍在候选集中也应优先续段 -2-战斗段1
        var contPick = CommissionPathMatcher.MatchBestCandidate(candidates, "新的风暴尚未出现", -1876, 2828.6, playerX: -1875.2, playerY: 2829.4);
        Assert.NotNull(contPick);
        Assert.EndsWith("-2-战斗段1.json", contPick!.FilePath);

        // 排除已完成的 -1 后仍精准命中 -2-战斗段1
        var remaining = candidates.Where(c => !c.FilePath.EndsWith("-1.json", StringComparison.Ordinal)).ToArray();
        var afterCompleted = CommissionPathMatcher.MatchBestCandidate(remaining, "新的风暴尚未出现", -1876, 2828.6, playerX: -1875.2, playerY: 2829.4);
        Assert.NotNull(afterCompleted);
        Assert.EndsWith("-2-战斗段1.json", afterCompleted!.FilePath);
    }

    [Fact]
    public void SmartSkillSession_ResetNavigationState_ClearsCompletedPathFiles()
    {
        var session = new SmartSkillSession();
        session.CompletedPathFiles.Add("stage-1.json");
        session.ResetNavigationStateForNewCommission();
        Assert.Empty(session.CompletedPathFiles);
    }

    [Fact]
    public void TeleportNearObjectiveSkill_ShouldRejectFarFallbackTeleport_ProtectsNearPlayer()
    {
        Assert.True(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(-1, 57, 250));
        Assert.False(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(0, 57, 250));
        Assert.False(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(1, 57, 250));
        Assert.False(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(-1, 57, 100));
        Assert.False(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(-1, 300, 350));
        Assert.False(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(-1, null, 250));
    }

    [Fact]
    public void WalkTowardObjectiveSkill_IsVerifiedFallbackMarkerDistance_AcceptsMatchingAndRejectsUnrelated()
    {
        Assert.True(WalkTowardObjectiveSkill.IsVerifiedFallbackMarkerDistance(57, 55));
        Assert.True(WalkTowardObjectiveSkill.IsVerifiedFallbackMarkerDistance(57, 80));
        Assert.False(WalkTowardObjectiveSkill.IsVerifiedFallbackMarkerDistance(57, 420));
        Assert.False(WalkTowardObjectiveSkill.IsVerifiedFallbackMarkerDistance(150, 148));
        Assert.False(WalkTowardObjectiveSkill.IsVerifiedFallbackMarkerDistance(57, null));
        Assert.False(WalkTowardObjectiveSkill.IsVerifiedFallbackMarkerDistance(null, 55));
    }
}
