using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using SmartAutoFightSkill = BetterGenshinImpact.GameTask.SmartTask.Skills.AutoFightSkill;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Pulonia.Services;
using BetterGenshinImpact.View.Pages.SoloTaskSettings;
using BetterGenshinImpact.ViewModel.SoloTaskSettings;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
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

    [Fact]
    public void GameObserver_RejectsUniformScreenMiniMap_AndSingleFrameImpossibleJump()
    {
        using var blueSea = new Mat(new Size(212, 212), MatType.CV_8UC3, new Scalar(200, 120, 40));
        using var whiteLoad = new Mat(new Size(212, 212), MatType.CV_8UC3, new Scalar(250, 250, 250));
        using var textured = new Mat(new Size(212, 212), MatType.CV_8UC3, new Scalar(120, 130, 110));
        Cv2.Rectangle(textured, new Rect(20, 20, 70, 70), new Scalar(60, 80, 50), -1);
        Cv2.Rectangle(textured, new Rect(120, 110, 70, 70), new Scalar(180, 170, 150), -1);

        Assert.True(GameObserver.IsDarkFeaturelessMiniMap(blueSea));
        Assert.True(GameObserver.IsDarkFeaturelessMiniMap(whiteLoad));
        Assert.False(GameObserver.IsDarkFeaturelessMiniMap(textured));

        var session = new SmartSkillSession();
        var t0 = DateTimeOffset.UtcNow;
        var mondstadt = new MapCoordinate(-1842.2, 2876.6, "Teyvat");
        Assert.Equal(mondstadt, GameObserver.AcceptOrRejectPlayerPosition(session, mondstadt, t0));

        // 溺水黑屏幻觉出至冬坐标（单帧 > 1200m）：必须拒绝并保留蒙德坐标
        var fakeSnezhnaya = new MapCoordinate(4861.4, 9623.9, "Teyvat");
        Assert.Null(GameObserver.AcceptOrRejectPlayerPosition(session, fakeSnezhnaya, t0.AddSeconds(1)));
        Assert.Equal(mondstadt, session.LastPlayerPosition);

        // 连续两帧一致确认真实位移/重生后，允许接纳
        Assert.Equal(fakeSnezhnaya, GameObserver.AcceptOrRejectPlayerPosition(session, fakeSnezhnaya, t0.AddSeconds(2)));
        Assert.Equal(fakeSnezhnaya, session.LastPlayerPosition);
    }

    [Fact]
    public void TeleportNearObjectiveSkill_BlacklistsFailedCountry_AndAllowsSwimmingTeleport()
    {
        var candidates = new List<TeleportCandidateSummary>
        {
            new(0, "id_s1", "雪桦车站", "至冬", 4799.5, 9343.6, 287, "正南 287", false),
            new(1, "id_s2", "大枢纽", "至冬", 4393.1, 9508.8, 480, "正西 480", false),
            new(2, "id_m1", "望风山地", "蒙德", -1627.5, 2832.8, 224, "正西 224", false)
        };
        var failedIds = new HashSet<string>(StringComparer.Ordinal);
        var blocked = TeleportNearObjectiveSkill.MarkCountryCandidatesFailed(candidates, "至冬", failedIds);

        Assert.Equal(2, blocked);
        Assert.True(candidates[0].Failed);
        Assert.True(candidates[1].Failed);
        Assert.False(candidates[2].Failed);
        Assert.Contains("id_s1", failedIds);
        Assert.Contains("id_s2", failedIds);
        Assert.DoesNotContain("id_m1", failedIds);

        // 游泳/溺水状态必须允许自动传送回岸上锚点
        Assert.False(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(-1, 57, 250, isSwimming: true));
        Assert.True(TeleportNearObjectiveSkill.ShouldRejectFarFallbackTeleport(-1, 57, 250, isSwimming: false));
    }

    [Fact]
    public void AutoFightSkill_ShouldAllowBlindAreaProbeFight_AllowsOncePerCombatArea()
    {
        var inArea = new TrackerObservation("清剿烽火台上的魔物 已到达任务区域", null, null, null);
        var farAway = new TrackerObservation("清剿烽火台上的魔物 57m", 57, null, null);

        Assert.True(SmartAutoFightSkill.ShouldAllowBlindAreaProbeFight(inArea, "新的风暴尚未出现", null));
        Assert.False(SmartAutoFightSkill.ShouldAllowBlindAreaProbeFight(inArea, "新的风暴尚未出现", "新的风暴尚未出现"));
        Assert.False(SmartAutoFightSkill.ShouldAllowBlindAreaProbeFight(farAway, "新的风暴尚未出现", null));
        Assert.False(SmartAutoFightSkill.ShouldAllowBlindAreaProbeFight(
            new TrackerObservation("与芬德对话", null, null, null), "新的风暴尚未出现", null));
    }

    [Fact]
    public void SmartAgentLoop_NormalizeTrackerObjective_StripsAreaArrivalAndOcrNoise()
    {
        Assert.Equal("清剿烽火台上的魔物", SmartAgentLoop.NormalizeTrackerObjective("清剿烽火台上的魔物 已到达任务区域"));
        Assert.Equal("清剿烽火台上的魔物", SmartAgentLoop.NormalizeTrackerObjective("白 清剿烽火台上的魔物 57m"));
        Assert.Equal("清剿烽火台上的魔物", SmartAgentLoop.NormalizeTrackerObjective("中 清剿烽火台上的魔物 到达任务区域"));
    }

    [Fact]
    public async Task SmartAgentLoop_BlocksPingPongBackToStuckCommission_AndExitsGracefullyWhenAllStuck()
    {
        var commissions = new CommissionList(true, 1, 4,
        [
            new CommissionEntry(0, "极速前进", "极速前进"),
            new CommissionEntry(1, "新的风暴尚未出现", "新的风暴尚未出现")
        ], "test");
        var activeTitle = "新的风暴尚未出现";
        var activeTracker = "清剿烽火台上的魔物 已到达任务区域";
        var stuckRecorded = new List<string>();
        var decisionsExecuted = new List<string>();
        var loop = new SmartAgentLoop(new SmartAgentLimits(80, 10, 10, false), NullLogger.Instance);

        var result = await loop.RunAsync(
            observe: req => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = commissions,
                Tracker = new TrackerObservation(activeTracker, null, null, null),
                ActiveCommission = new CommissionKnowledgeEntry(activeTitle, CommissionCategory.Combat, "测试", [], ""),
                LastTool = req.Steps == 0 ? null : "move_character",
                LastToolCode = req.LastToolResult?.Code,
                StepsUsed = req.Steps,
                LlmCallsUsed = req.LlmCalls
            },
            decide: obs =>
            {
                // 即使 LLM 企图把极速前进切回已卡滞的「新的风暴尚未出现」，状态机也必须拦截
                if (activeTitle == "极速前进")
                {
                    return Task.FromResult<(SmartDecision?, string?)>(
                        (new SmartDecision("track_commission", new JObject { ["index"] = 1 }, "试图切回卡死委托"), "pingpong"));
                }

                return Task.FromResult<(SmartDecision?, string?)>(
                    (new SmartDecision("move_character", new JObject { ["direction"] = "forward", ["duration_ms"] = 1000 }, "卡在塔底"), "move"));
            },
            execute: (decision, _) =>
            {
                decisionsExecuted.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    return Task.FromResult(new SmartToolResult(true, "ok", "read"));
                }

                if (decision.Tool == "track_commission")
                {
                    var idx = decision.Args.Value<int>("index");
                    activeTitle = idx == 0 ? "极速前进" : "新的风暴尚未出现";
                    activeTracker = idx == 0 ? "在限定时间内抵达终点" : "清剿烽火台上的魔物 已到达任务区域";
                    return Task.FromResult(new SmartToolResult(true, "ok", $"tracked {activeTitle}"));
                }

                return Task.FromResult(new SmartToolResult(true, "ok", "moved"));
            },
            log: null,
            ct: CancellationToken.None,
            elapsed: () => TimeSpan.FromSeconds(5),
            onCommissionStuck: name => stuckRecorded.Add(name));

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Contains("新的风暴尚未出现", stuckRecorded);
        Assert.Contains("均已卡滞或不可追踪", result.Message);
    }

    [Fact]
    public void SmartDecisionParser_ParsesThoughtAndTaskType_BeforeToolAndBackwardsCompatible()
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "auto_fight", "move_character" };

        var thinkingJson = """
        {"thought":"塔顶有弓箭手且四周是望风角海崖，禁止盲冲","task_type":"COMBAT_HIGH_GROUND","tool":"auto_fight","args":{"seconds":30,"elevated_target":true},"reason":"原地脱手技能清高台怪"}
        """;
        var parsed = SmartDecisionParser.Parse(thinkingJson, allowed);
        Assert.NotNull(parsed);
        Assert.Equal("auto_fight", parsed!.Tool);
        Assert.Equal("combat_high_ground", parsed.TaskType);
        Assert.Contains("望风角海崖", parsed.Thought);
        Assert.True(parsed.Args.Value<bool>("elevated_target"));

        var legacyJson = """{"tool":"auto_fight","args":{"seconds":20},"reason":"旧格式兼容"}""";
        var legacy = SmartDecisionParser.Parse(legacyJson, allowed);
        Assert.NotNull(legacy);
        Assert.Equal("auto_fight", legacy!.Tool);
        Assert.Null(legacy.Thought);
        Assert.Null(legacy.TaskType);

        var dsml = """
        <｜DSML｜ calls>
        <｜DSML｜ invoke name="move_character">
        <｜DSML｜ parameter name="thought" string="true">标记在左前方且前方安全</｜DSML｜ parameter>
        <｜DSML｜ parameter name="task_type" string="true">TIMED_CHALLENGE_TRIGGER</｜DSML｜ parameter>
        <｜DSML｜ parameter name="args" string="false">{"direction":"forward_left","duration_ms":600}</｜DSML｜ parameter>
        <｜DSML｜ parameter name="reason" string="true">微调靠近"}</｜DSML｜ parameter>
        </｜DSML｜ invoke>
        </｜DSML｜ calls>
        """;
        var dsmlParsed = SmartDecisionParser.Parse(dsml, allowed);
        Assert.NotNull(dsmlParsed);
        Assert.Equal("move_character", dsmlParsed!.Tool);
        Assert.Equal("timed_challenge_trigger", dsmlParsed.TaskType);
        Assert.Equal("标记在左前方且前方安全", dsmlParsed.Thought);
        Assert.Equal("微调靠近", dsmlParsed.Reason);
    }

    [Fact]
    public void AutoFightSkill_ElevatedTarget_RecognizesLlmTaskType_AndSafetyGateAbortsCliffWaterSprint()
    {
        Assert.True(SmartAutoFightSkill.IsElevatedLlmTaskType("combat_high_ground"));
        Assert.True(SmartAutoFightSkill.IsElevatedLlmTaskType("HIGH_GROUND"));
        Assert.True(SmartAutoFightSkill.IsElevatedLlmTaskType("elevated"));
        Assert.False(SmartAutoFightSkill.IsElevatedLlmTaskType("combat_ground"));
        Assert.False(SmartAutoFightSkill.IsElevatedLlmTaskType(null));

        Assert.False(SmartAutoFightSkill.ShouldAbortAreaAdvanceSprint(true, MotionStatus.Normal, false, false));
        Assert.True(SmartAutoFightSkill.ShouldAbortAreaAdvanceSprint(false, MotionStatus.Normal, false, false));
        Assert.True(SmartAutoFightSkill.ShouldAbortAreaAdvanceSprint(true, MotionStatus.Fly, false, false));
        Assert.True(SmartAutoFightSkill.ShouldAbortAreaAdvanceSprint(true, MotionStatus.Climb, false, false));
        Assert.True(SmartAutoFightSkill.ShouldAbortAreaAdvanceSprint(true, MotionStatus.Normal, true, false));
        Assert.True(SmartAutoFightSkill.ShouldAbortAreaAdvanceSprint(true, MotionStatus.Normal, false, true));
    }

    [Fact]
    public void SmartPrompt_IncludesThinkingFirstSchema_AndLlmTaskTypeGuidance()
    {
        var prompt = SmartPrompt.SystemPrompt;
        var thoughtIdx = prompt.IndexOf("\"thought\":", StringComparison.Ordinal);
        var taskTypeIdx = prompt.IndexOf("\"task_type\":", StringComparison.Ordinal);
        var toolIdx = prompt.IndexOf("\"tool\":\"工具名\"", StringComparison.Ordinal);

        Assert.True(thoughtIdx >= 0 && taskTypeIdx > thoughtIdx && toolIdx > taskTypeIdx,
            "SystemPrompt 必须要求 thought → task_type → tool 顺序");
        Assert.Contains("elevated_target", prompt);
        Assert.Contains("combat_high_ground", prompt);

        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            TaskIntent = CommissionIntent.Combat,
            LlmAssessedTaskType = "combat_high_ground"
        };
        var userPrompt = SmartPrompt.BuildUserPrompt(obs, ["auto_fight"], hasImage: true);
        Assert.Contains("初步参考意图=Combat", userPrompt);
        Assert.Contains("已定性任务类型=combat_high_ground", userPrompt);
    }

    [Fact]
    public void SmartLlmSession_ExtractReasoningText_CollectsTextReasoningContent()
    {
        var message = new ChatMessage(ChatRole.Assistant,
        [
            new TextReasoningContent("先观察到塔顶有弓箭手"),
            new TextContent("{\"tool\":\"auto_fight\",\"args\":{},\"reason\":\"ok\"}")
        ]);
        var response = new ChatResponse(message);

        Assert.Equal("先观察到塔顶有弓箭手", SmartLlmSession.ExtractReasoningText(response));
        Assert.Equal(string.Empty, SmartLlmSession.ExtractReasoningText(null));
    }

    [Fact]
    public void SmartDecisionParser_SalvageRecoversTaskTypeAndThought_WhenJsonBrokenByUnescapedQuote()
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "auto_fight" };
        var brokenReply = """{"thought":"画面看到"烽火台"高台有弓箭手","task_type":"combat_high_ground","tool":"auto_fight","args":{"seconds":20,"elevated_target":true},"reason":"原地清怪"}""";

        var parsed = SmartDecisionParser.Parse(brokenReply, allowed);
        Assert.NotNull(parsed);
        Assert.Equal("auto_fight", parsed!.Tool);
        Assert.Equal("combat_high_ground", parsed.TaskType);
        Assert.False(string.IsNullOrWhiteSpace(parsed.Thought));
        Assert.True(parsed.Args.Value<bool>("elevated_target"));
    }

    [Fact]
    public async Task GameObserver_AcceptOrRejectPlayerPosition_IsThreadSafeUnderConcurrentUpdates()
    {
        var session = new SmartSkillSession();
        var baseTime = DateTimeOffset.UtcNow;
        var tasks = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                var now = baseTime.AddMilliseconds(i * 10);
                if (i % 25 == 0)
                {
                    session.ClearPlayerPositionState();
                }
                else if (i % 33 == 0)
                {
                    session.MarkTeleportSucceeded(now);
                }

                var coord = (worker % 2 == 0)
                    ? new MapCoordinate(-1840 + i * 0.1, 2875 + i * 0.1, "Teyvat")
                    : new MapCoordinate(4860 + i * 0.1, 9620 + i * 0.1, "Teyvat");
                _ = GameObserver.AcceptOrRejectPlayerPosition(session, coord, now);
            }
        })).ToArray();

        await Task.WhenAll(tasks);
    }
}
