using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoSkip;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 技能注册表与技能层纯逻辑辅助方法的测试（不依赖游戏与网络）。
/// </summary>
public sealed class SmartSkillTests
{
    /// <summary>
    /// 设计文档白名单顺序的技能名。
    /// </summary>
    private static readonly string[] ExpectedNames =
    [
        "read_commissions",
        "track_commission",
        "fetch_quest_playbook",
        "teleport_near_objective",
        "walk_toward_objective",
        "interact",
        "auto_dialogue",
        "auto_fight",
        "attack",
        "switch_party",
        "wait",
        "return_main_ui",
        "click_point",
        "press_key",
        "walk_to_tracked_npc",
        "move_character"
    ];

    [Fact]
    public void ShouldClosePage_ClosablePage_ReturnsTrue()
    {
        // 停留在委托页/大地图等可关闭界面时才允许按 ESC 返回主界面
        Assert.True(TrackCommissionSkill.ShouldClosePage(isMainUi: false, isTalkUi: false));
    }

    [Fact]
    public void ShouldClosePage_TalkUi_ReturnsFalseToKeepDialogue()
    {
        // 对话界面禁止关闭，避免 ESC 退出对话
        Assert.False(TrackCommissionSkill.ShouldClosePage(isMainUi: false, isTalkUi: true));
    }

    [Fact]
    public void ShouldClosePage_MainUi_ReturnsFalseWithoutClosing()
    {
        // 已在主界面无需关闭
        Assert.False(TrackCommissionSkill.ShouldClosePage(isMainUi: true, isTalkUi: false));
        Assert.False(TrackCommissionSkill.ShouldClosePage(isMainUi: true, isTalkUi: true));
    }

    [Fact]
    public void Registry_RegistersNineSkillsInDesignOrder()
    {
        var registry = new SmartSkillRegistry();

        Assert.Equal(ExpectedNames, registry.Names);
        Assert.Equal(ExpectedNames.Length, registry.All.Count);
        Assert.All(registry.Names, name => Assert.False(string.IsNullOrWhiteSpace(name)));
    }

    [Fact]
    public void Registry_EachSkillHasDescription()
    {
        var registry = new SmartSkillRegistry();

        Assert.All(registry.All, skill =>
        {
            Assert.Equal(skill.Name, skill.Name.Trim());
            Assert.False(string.IsNullOrWhiteSpace(skill.Description));
        });
    }

    [Fact]
    public void Registry_Find_ReturnsSkillOrNull()
    {
        var registry = new SmartSkillRegistry();

        foreach (var name in ExpectedNames)
        {
            var skill = registry.Find(name);
            Assert.NotNull(skill);
            Assert.Equal(name, skill!.Name);
            Assert.Same(skill, registry.All.Single(item => item.Name == name));
        }

        Assert.Null(registry.Find("unknown_tool"));
        Assert.Null(registry.Find(""));
        Assert.Null(registry.Find("WAIT"));
    }

    [Fact]
    public void ComputeSteering_CenterMarker_StaysAlignedWithoutTurning()
    {
        var (moveX, aligned) = WalkTowardObjectiveSkill.ComputeSteering(960, 1920);

        Assert.Equal(0, moveX);
        Assert.True(aligned);
    }

    [Fact]
    public void ComputeSteering_SmallOffset_AppliesMinimumStepAndStaysAligned()
    {
        // dx = 40 → 40/8 = 5，低于最小转动量 10，按旧自动追踪逻辑补到 10
        var (moveRight, alignedRight) = WalkTowardObjectiveSkill.ComputeSteering(1000, 1920);
        var (moveLeft, alignedLeft) = WalkTowardObjectiveSkill.ComputeSteering(920, 1920);

        Assert.Equal(10, moveRight);
        Assert.True(alignedRight);
        Assert.Equal(-10, moveLeft);
        Assert.True(alignedLeft);
    }

    [Fact]
    public void ComputeSteering_LargeOffset_TurnsProportionallyAndReleasesForward()
    {
        // dx = 800 → 100，绝对值 ≥ 50 判定未对齐
        var (moveRight, alignedRight) = WalkTowardObjectiveSkill.ComputeSteering(1760, 1920);
        var (moveLeft, alignedLeft) = WalkTowardObjectiveSkill.ComputeSteering(160, 1920);

        Assert.Equal(100, moveRight);
        Assert.False(alignedRight);
        Assert.Equal(-100, moveLeft);
        Assert.False(alignedLeft);
    }

    [Fact]
    public void ComputeSteering_AlignedBoundary_IsExclusiveAt50()
    {
        // dx = 392 → 49（对齐）；dx = 400 → 50（未对齐）
        var (moveAligned, aligned) = WalkTowardObjectiveSkill.ComputeSteering(1352, 1920);
        var (moveBoundary, boundaryAligned) = WalkTowardObjectiveSkill.ComputeSteering(1360, 1920);

        Assert.Equal(49, moveAligned);
        Assert.True(aligned);
        Assert.Equal(50, moveBoundary);
        Assert.False(boundaryAligned);
    }

    [Fact]
    public void SelectNearestIcon_EmptyList_ReturnsNull()
    {
        Assert.Null(TeleportNearObjectiveSkill.SelectNearestIcon([], 1920, 1080));
    }

    [Fact]
    public void SelectNearestIcon_ChoosesIconClosestToFrameCenter()
    {
        Rect[] icons =
        [
            new(100, 100, 20, 20),
            new(950, 530, 20, 20),
            new(1700, 900, 20, 20)
        ];

        var nearest = TeleportNearObjectiveSkill.SelectNearestIcon(icons, 1920, 1080);

        Assert.Equal(new Rect(950, 530, 20, 20), nearest);
    }

    [Fact]
    public void SelectNearestIcon_UsesIconCenterRatherThanTopLeft()
    {
        // 两个图标左上角到中心距离相近，按各自中心计算应选更靠近中心的那个：
        // 大图标左上角几乎在画面中心，但它的中心离画面中心更远，应选中心更近的小图标
        Rect[] icons =
        [
            new(958, 538, 200, 200),
            new(900, 500, 20, 20)
        ];

        var nearest = TeleportNearObjectiveSkill.SelectNearestIcon(icons, 1920, 1080);

        Assert.Equal(new Rect(900, 500, 20, 20), nearest);
    }

    [Fact]
    public void ShouldInitKeyword_GlobalConfig_LoadsBuiltInKeywords()
    {
        // 全局配置与调度器默认总是加载内置暂停/优先点击关键词
        Assert.True(AutoSkipTrigger.ShouldInitKeyword(
            customOptionsProvided: false,
            isDefaultCustomConfiguration: false,
            loadBuiltInKeywords: false));
    }

    [Fact]
    public void ShouldInitKeyword_CustomConfig_SkipsUnlessExplicitlyEnabled()
    {
        Assert.False(AutoSkipTrigger.ShouldInitKeyword(
            customOptionsProvided: false,
            isDefaultCustomConfiguration: true,
            loadBuiltInKeywords: false));
        Assert.True(AutoSkipTrigger.ShouldInitKeyword(
            customOptionsProvided: false,
            isDefaultCustomConfiguration: true,
            loadBuiltInKeywords: true));
    }

    [Fact]
    public void ShouldInitKeyword_OptionsProvided_SkipsKeywords()
    {
        Assert.False(AutoSkipTrigger.ShouldInitKeyword(
            customOptionsProvided: true,
            isDefaultCustomConfiguration: false,
            loadBuiltInKeywords: true));
    }

    [Fact]
    public void BuildAutoSkipConfig_CopiesSafetySettingsAndLoadsBuiltInKeywords()
    {
        // 嵌入式自动剧情配置应复制用户选项安全/优先设置，并强制加载内置关键词（含安全关键词）
        var global = new AutoSkipConfig
        {
            QuicklySkipConversationsEnabled = false,
            ClosePopupPagedEnabled = true,
            ClickChatOption = "随机选择选项",
            LlmAssistEnabled = true,
            LlmAssistModelName = "test-model",
            LlmAssistStuckSeconds = 8,
            LlmAssistTimeoutSeconds = 12,
            LlmAssistExtraPrompt = "额外要求",
            SkipBuiltInClickOptions = false,
            CustomPriorityOptionsEnabled = true,
            CustomPriorityOptions = "追踪",
            AutoGetDailyRewardsEnabled = true,
            AutoReExploreEnabled = true
        };

        var embedded = AutoDialogueSkill.BuildAutoSkipConfig(global);

        Assert.True(embedded.Enabled);
        Assert.False(embedded.QuicklySkipConversationsEnabled);
        Assert.True(embedded.ClosePopupPagedEnabled);
        Assert.Equal("随机选择选项", embedded.ClickChatOption);
        Assert.True(embedded.LlmAssistEnabled);
        Assert.Equal("test-model", embedded.LlmAssistModelName);
        Assert.Equal(8, embedded.LlmAssistStuckSeconds);
        Assert.Equal(12, embedded.LlmAssistTimeoutSeconds);
        Assert.Equal("额外要求", embedded.LlmAssistExtraPrompt);
        Assert.False(embedded.SkipBuiltInClickOptions);
        Assert.True(embedded.CustomPriorityOptionsEnabled);
        Assert.Equal("追踪", embedded.CustomPriorityOptions);
        Assert.True(embedded.LoadBuiltInKeywords);
        // 关闭每日委托奖励与探索派遣分支，避免对话中误触
        Assert.False(embedded.AutoGetDailyRewardsEnabled);
        Assert.False(embedded.AutoReExploreEnabled);
        // 默认配置保持关闭，不影响其他自定义配置场景
        Assert.False(new AutoSkipConfig().LoadBuiltInKeywords);
    }

    [Fact]
    public void ClickPoint_MapNormalizedToPixel_MapsAndClampsCorrectly()
    {
        Assert.Equal((0, 0), ClickPointSkill.MapNormalizedToPixel(0, 0, 1920, 1080));
        Assert.Equal((1919, 1079), ClickPointSkill.MapNormalizedToPixel(1000, 1000, 1920, 1080));
        Assert.Equal((960, 540), ClickPointSkill.MapNormalizedToPixel(500, 500, 1920, 1080));
        Assert.Equal((0, 1079), ClickPointSkill.MapNormalizedToPixel(-50, 1500, 1920, 1080));
    }

    [Fact]
    public void PressKey_TryResolveKey_AcceptsWhitelistAndRejectsUnsafeKeys()
    {
        Assert.True(PressKeySkill.TryResolveKey("Escape", out _));
        Assert.True(PressKeySkill.TryResolveKey("space", out _));
        Assert.True(PressKeySkill.TryResolveKey("f", out _));
        Assert.False(PressKeySkill.TryResolveKey("F3", out _));
        Assert.False(PressKeySkill.TryResolveKey("Alt+F4", out _));
        Assert.False(PressKeySkill.TryResolveKey("", out _));
    }

    [Fact]
    public void PressKey_TryResolveKey_SupportsClimbReleaseAndPartySlotKeys()
    {
        Assert.True(PressKeySkill.TryResolveKey("X", out var vkX));
        Assert.Equal(Vanara.PInvoke.User32.VK.VK_X, vkX);
        Assert.True(PressKeySkill.TryResolveKey("1", out var vk1));
        Assert.Equal(Vanara.PInvoke.User32.VK.VK_1, vk1);
        Assert.True(PressKeySkill.TryResolveKey("4", out var vk4));
        Assert.Equal(Vanara.PInvoke.User32.VK.VK_4, vk4);
        Assert.False(PressKeySkill.TryResolveKey("Backspace", out _));
    }

    [Fact]
    public void TryExtractDialogueNpcName_ExtractsNpcFromDialogueTracker()
    {
        Assert.True(GameObserver.TryExtractDialogueNpcName("与鲁道夫对话 4m", out var name1));
        Assert.Equal("鲁道夫", name1);
        Assert.True(GameObserver.TryExtractDialogueNpcName("与玛乔丽对话", out var name2));
        Assert.Equal("玛乔丽", name2);
        Assert.False(GameObserver.TryExtractDialogueNpcName("消灭所有魔物 0/8", out _));
        Assert.True(GameObserver.TryExtractDialogueNpcName("与琴对话 2m", out var shortName));
        Assert.Equal("琴", shortName);
    }

    [Fact]
    public void BuildCandidateAttemptOrder_ExplicitIndexDoesNotWrapBackToEarlierCandidatesOrExcludeCurrent()
    {
        var candidates = new List<TeleportCandidateSummary>
        {
            new(0, "tp_0", "南锚点0", "蒙德", -700, 3000, 119, "正南 119", Failed: false),
            new(1, "tp_1", "北锚点1", "蒙德", -700, 3200, 150, "正北 150", Failed: false),
            new(2, "tp_2", "东锚点2", "蒙德", -500, 3100, 180, "正东 180", Failed: false),
            new(3, "tp_3", "西锚点3", "蒙德", -900, 3100, 200, "正西 200", Failed: false)
        };

        var order = TeleportNearObjectiveSkill.BuildCandidateAttemptOrder(candidates, requestedIndex: 2, maxAttempts: 4, excludeId: "tp_3");

        Assert.Equal(["tp_2"], order.Select(c => c.Id));

        var failedReq = candidates.Select(c => c.Id == "tp_2" ? c with { Failed = true } : c).ToList();
        var orderFailedReq = TeleportNearObjectiveSkill.BuildCandidateAttemptOrder(failedReq, requestedIndex: 2, maxAttempts: 4, excludeId: "tp_0");
        Assert.DoesNotContain(orderFailedReq, c => c.Id is "tp_0" or "tp_1" or "tp_2");
        Assert.Equal(["tp_3"], orderFailedReq.Select(c => c.Id));
    }

    [Fact]
    public void HasMeaningfulTrackerChange_IgnoresSingleCharOcrNoiseButDetectsRealStageChange()
    {
        Assert.False(SmartAgentLoop.HasMeaningfulTrackerChange("安 与鲁道夫对话", "与鲁道夫对话"));
        Assert.False(SmartAgentLoop.HasMeaningfulTrackerChange("泰 与鲁道夫对话", "与鲁道夫对话"));
        Assert.False(SmartAgentLoop.HasMeaningfulTrackerChange("安泰 与鲁道夫对话", "与鲁道夫对话"));
        Assert.False(SmartAgentLoop.HasMeaningfulTrackerChange("", "与鲁道夫对话"));
        Assert.False(SmartAgentLoop.HasMeaningfulTrackerChange("与鲁道夫对话", ""));
        Assert.True(SmartAgentLoop.HasMeaningfulTrackerChange("与鲁道夫对话", "与玛乔丽对话"));
        Assert.Equal("与鲁道夫对话", SmartAgentLoop.NormalizeTrackerObjective("与鲁道夫对话 低处"));
    }

    [Fact]
    public void FindTrackingMarkerCenter_PurpleModeFindsPurpleCommissionDiamond()
    {
        using var canvas = new Mat(new Size(1920, 1080), MatType.CV_8UC3, new Scalar(30, 30, 30));
        using var hsvPixel = new Mat(1, 1, MatType.CV_8UC3, new Scalar(135, 170, 230));
        using var bgrPixel = hsvPixel.CvtColor(ColorConversionCodes.HSV2BGR);
        var bgr = bgrPixel.At<Vec3b>(0, 0);
        var color = new Scalar(bgr.Item0, bgr.Item1, bgr.Item2);
        var diamond = new Point[]
        {
            new(480, 280), new(505, 305), new(480, 330), new(455, 305)
        };
        Cv2.FillPoly(canvas, new[] { diamond }, color);
        using var ra = new BetterGenshinImpact.GameTask.Model.Area.ImageRegion(canvas, 0, 0);

        var found = WalkToTrackedNpcSkill.FindTrackingMarkerCenter(ra, "purple");

        Assert.NotNull(found);
        Assert.InRange(found!.Value.X, 465, 495);
        Assert.InRange(found.Value.Y, 290, 320);
    }

    [Theory]
    [InlineData(false, 5.0, false)]
    [InlineData(false, null, false)]
    [InlineData(true, 10.0, true)]
    [InlineData(true, 15.0, true)]
    [InlineData(true, 15.1, false)]
    [InlineData(true, 60.0, false)]
    [InlineData(true, null, true)]
    public void WalkTowardObjective_ShouldStopOnF_RespectsFlagAndDistance(bool stopOnF, double? distance, bool expected)
    {
        Assert.Equal(expected, WalkTowardObjectiveSkill.ShouldStopOnF(stopOnF, distance));
    }

    [Theory]
    [InlineData("摧毁史莱姆气球 P 中断挑战", true)]
    [InlineData("中断挑战", true)]
    [InlineData("消灭所有魔物 3/8", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TrackerReader_IsChallengeActive_DetectsInterruptPrompt(string? text, bool expected)
    {
        Assert.Equal(expected, TrackerReader.IsChallengeActive(text));
    }

    [Fact]
    public void AutoFightSkill_ShouldDisableFinishDetect_ProtectsEscortAndBalloonChallenges()
    {
        var escort = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, "危险运输现象");
        var combat = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, "丘丘人的一小步");

        Assert.NotNull(escort);
        Assert.Equal(CommissionCategory.Escort, escort!.Category);
        Assert.True(AutoFightSkill.ShouldDisableFinishDetect(isActiveChallenge: true, knowledge: combat, trackerText: null));
        Assert.True(AutoFightSkill.ShouldDisableFinishDetect(isActiveChallenge: false, knowledge: escort, trackerText: null));
        Assert.True(AutoFightSkill.ShouldDisableFinishDetect(isActiveChallenge: false, knowledge: combat, trackerText: "摧毁史莱姆气球"));
        Assert.False(AutoFightSkill.ShouldDisableFinishDetect(isActiveChallenge: false, knowledge: combat, trackerText: "消灭所有魔物 3/8"));
    }

    [Fact]
    public void AutoFightSkill_ResolveTrackerHint_UsesVisibleMarkerAndClamps()
    {
        // 追踪标记可见时作为索敌提示点返回；缺失横向或纵向坐标时返回 null
        var hint = AutoFightSkill.ResolveTrackerHint(new TrackerObservation("消灭所有魔物 0/5", null, 0.62, 0.38));
        Assert.NotNull(hint);
        Assert.Equal(0.62, hint!.Value.X, 3);
        Assert.Equal(0.38, hint.Value.Y, 3);

        Assert.Null(AutoFightSkill.ResolveTrackerHint(new TrackerObservation("追踪", 10, null, 0.5)));
        Assert.Null(AutoFightSkill.ResolveTrackerHint(new TrackerObservation("追踪", 10, double.NaN, 0.5)));
        Assert.Null(AutoFightSkill.ResolveTrackerHint(null));

        // 越界坐标钳制到 0~1
        var clamped = AutoFightSkill.ResolveTrackerHint(new TrackerObservation("追踪", 10, 1.4, -0.2));
        Assert.NotNull(clamped);
        Assert.Equal(1.0, clamped!.Value.X, 3);
        Assert.Equal(0.0, clamped.Value.Y, 3);
    }

    [Fact]
    public void AvatarRecognition_SelectTargetBarIndex_PrefersBarNearTaskHint()
    {
        // 有两个血条时：无提示选离预瞄点最近的，有任务提示则选离提示点最近的
        var bars = new List<(int x, int y, int width, int height)>
        {
            (800, 400, 100, 20),   // 中心 (850, 410)
            (300, 200, 100, 20)    // 中心 (350, 210)
        };

        Assert.Equal(0, AvatarRecognition.SelectTargetBarIndex(bars, 900, 450));
        Assert.Equal(1, AvatarRecognition.SelectTargetBarIndex(bars, 900, 450, (360, 220)));

        // 任务提示点在左下而血条都很远：不追无关怪物，返回 -1 让视角继续朝任务标记转向
        Assert.Equal(-1, AvatarRecognition.SelectTargetBarIndex(bars, 900, 450, (50, 600), maxHintDistance: 300));
    }

    [Fact]
    public void AutoFightSkill_NeedsMarkerDrivenApproach_DetectsBalloonAndChallenge()
    {
        // 气球/护送/中断挑战一类目标左侧无距离，必须靠标记驱动先贴近再开战
        var escort = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, "危险运输现象");
        Assert.True(AutoFightSkill.NeedsMarkerDrivenApproach(new TrackerObservation("危险运输现象 摧毁史莱姆气球 0/1", null, 0.5, 0.3), escort));
        Assert.True(AutoFightSkill.NeedsMarkerDrivenApproach(new TrackerObservation("摧毁史莱姆气球 中断挑战", null, null, null), null));
        Assert.False(AutoFightSkill.NeedsMarkerDrivenApproach(new TrackerObservation("消灭所有魔物 0/5", 15, 0.5, 0.3), null));
        // 固定场地挑战标记消失后按普通战斗处理，不再强制贴近循环
        Assert.False(AutoFightSkill.NeedsMarkerDrivenApproach(new TrackerObservation("击退所有敌人 中断挑战", null, null, null), null));
        Assert.True(AutoFightSkill.NeedsMarkerDrivenApproach(new TrackerObservation("击退所有敌人 中断挑战", null, 0.5, 0.3), null));
    }

    [Fact]
    public void AutoFightSkill_BuildOverworldFightParam_BlocksEarlyFinishDetection()
    {
        // 参数基类会读取全局配置根，单元测试环境无应用启动时需要先注入默认配置
        var configProperty = typeof(BetterGenshinImpact.Service.ConfigService).GetProperty(
            nameof(BetterGenshinImpact.Service.ConfigService.Config),
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var previous = configProperty.GetValue(null);
        try
        {
            if (previous is null)
                configProperty.SetValue(null, new BetterGenshinImpact.Core.Config.AllConfig());

            // 编队界面在敌人尚未进战斗时可正常打开，开战初期必须阻断战斗结束检测
            var param = AutoFightSkill.BuildOverworldFightParam(
                "自动选择", new BetterGenshinImpact.GameTask.AutoFight.AutoFightConfig(), 15);

            Assert.True(param.EnableCombatTargeting);
            Assert.True(param.FinishDetectConfig.RotateFindEnemyEnabled);
            Assert.True(param.FinishDetectConfig.BlockCheckBeforeBattleSeconds >= 8);
        }
        finally
        {
            configProperty.SetValue(null, previous);
        }
    }

    [Theory]
    [InlineData(true, 100.0, "消灭所有魔物 0/5", 0, true)]
    [InlineData(true, 20.0, "消灭所有魔物 0/5", 0, false)]
    [InlineData(true, null, "消灭所有魔物 0/5", 0, false)]
    [InlineData(true, 100.0, "与鲁道夫对话 高处39m", 0, false)]
    [InlineData(true, 100.0, "消灭所有魔物 0/5", 1, false)]
    [InlineData(false, 100.0, "消灭所有魔物 0/5", 0, false)]
    public void WalkShouldSprint_GatesByDistanceHeightAndHazard(bool sprint, double? dist, string? text, int hazard, bool expected)
    {
        Assert.Equal(expected, WalkTowardObjectiveSkill.ShouldSprint(sprint, dist, text, hazard));
    }

    [Fact]
    public void SelectCandidateTeleport_RequestedFailed_FallsBackToNearestUnfailed()
    {
        var candidates = new List<TeleportCandidateSummary>
        {
            new(0, "a", "锚点A", "蒙德", 0, 0, 112, "东南 112", true),
            new(1, "b", "锚点B", "蒙德", 0, 0, 205, "正东 205", false)
        };

        // 请求已受阻的 0 号 → 回退到未受阻的 1 号
        var chosen = TeleportNearObjectiveSkill.SelectCandidateTeleport(candidates, 0);
        Assert.NotNull(chosen);
        Assert.Equal(1, chosen!.Index);

        // 请求未受阻的 1 号 → 尊重请求
        Assert.Equal(1, TeleportNearObjectiveSkill.SelectCandidateTeleport(candidates, 1)!.Index);

        // 无请求 → 最近未受阻
        Assert.Equal(1, TeleportNearObjectiveSkill.SelectCandidateTeleport(candidates, -1)!.Index);
    }

    [Theory]
    [InlineData("摧毁史莱姆气球 0/1", true)]
    [InlineData("危险运输现象", true)]
    [InlineData("消灭所有魔物 0/5", false)]
    [InlineData("击退所有敌人 中断挑战", false)]
    [InlineData(null, false)]
    public void TrackerReader_IsPursuitChallenge_DetectsMovingTargets(string? text, bool expected)
    {
        Assert.Equal(expected, TrackerReader.IsPursuitChallenge(text));
    }
}
