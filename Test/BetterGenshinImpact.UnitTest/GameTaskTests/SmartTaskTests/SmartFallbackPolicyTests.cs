using BetterGenshinImpact.GameTask.SmartTask;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 确定性回退策略的分支测试：覆盖设计文档规定的优先级与全部结果分支。
/// </summary>
public sealed class SmartFallbackPolicyTests
{
    /// <summary>
    /// 构造测试用观察快照。
    /// </summary>
    private static GameObservation MakeObservation(
        SmartUiState ui = SmartUiState.MainUi,
        TrackerObservation? tracker = null,
        bool prompt = false)
    {
        return new GameObservation
        {
            UiState = ui,
            Tracker = tracker,
            InteractionPromptVisible = prompt
        };
    }

    [Fact]
    public void Decide_WalkTerrainBlocked_SwitchesToNextUnfailedTeleportCandidate()
    {
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("与鲁道夫对话 高处39m", 39, 0.5, 0.4),
            LastTool = "walk_toward_objective",
            LastToolCode = "terrain_blocked",
            NearbyTeleports =
            [
                new TeleportCandidateSummary(0, "id0", "锚点A", "蒙德", 0, 0, 112, "东南 112", true),
                new TeleportCandidateSummary(1, "id1", "锚点B", "蒙德", 0, 0, 205, "正东 205", false)
            ]
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("teleport_near_objective", decision!.Tool);
        Assert.Equal(1, decision.Args["candidate_index"]!.Value<int>());
    }

    [Fact]
    public void Decide_TalkUi_ReturnsAutoDialogue()
    {
        // 对话界面最优先：即使同时有 F 提示与追踪标记也只推进对话
        var obs = MakeObservation(
            SmartUiState.Talk,
            new TrackerObservation("追踪", 20, 0.5, 0.5),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("auto_dialogue", decision!.Tool);
        Assert.Empty(decision.Args.Properties());
    }

    [Fact]
    public void Decide_InteractionPromptVisibleNearTarget_ReturnsInteract()
    {
        // 目标附近（≤20m）的 F 交互提示优先触发交互
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("与 NPC 对话", 8, 0.5, 0.5),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("interact", decision!.Tool);
        Assert.Empty(decision.Args.Properties());
    }

    [Fact]
    public void Decide_InteractionPromptVisibleFarFromTarget_IgnoresLootAndTeleports()
    {
        // 距离目标超过 20m 时路边的 F 提示多为薄荷/晶蝶，不应误按 F，应继续传送
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", 500, 0.5, 0.5),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("teleport_near_objective", decision!.Tool);
    }

    [Fact]
    public void Decide_CombatCommissionNearTarget_ReturnsAutoFightEvenWithFPrompt()
    {
        // 战斗类委托靠近目标时直接进入自动战斗，忽略地面掉落物 F 提示
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("持盾的危机 消灭所有魔物 0/5", 14, 0.5, 0.5),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("auto_fight", decision!.Tool);
        Assert.Equal(45, decision.Args["seconds"]!.Value<int>());
    }

    [Fact]
    public void Decide_ChallengeMarkerVisibleAt15m_WalksInsteadOfFightingInPlace()
    {
        // 挑战标记仍可见且距离 15m 时，不能因 ≤22m 就原地进入自动战斗，必须先朝标记贴近
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("摧毁史莱姆气球 中断挑战", 15, 0.5, 0.3));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
    }

    [Fact]
    public void Decide_ActiveTimedChallenge_SprintsAndDoesNotTeleportOrInteract()
    {
        // 限时挑战倒计时期间禁止传送和误按路边 F，行走时自动开启冲刺
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("剩余时间：62秒 抵达终点", 180, 0.5, 0.4),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
        Assert.Null(decision.Args["stop_on_f"]);
    }

    [Fact]
    public void Decide_DialogueCommissionWalking_EnablesStopOnF()
    {
        // 对话类委托朝目标行走时启用 stop_on_f，方便靠近 NPC 停下交互
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("与艾琳对话", 25, 0.5, 0.4));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["stop_on_f"]!.Value<bool>());
    }

    [Fact]
    public void Decide_CombatInZoneWithoutDistanceMeters_ReturnsAutoFight()
    {
        // 进入怪区后左侧显示“消灭所有魔物 0/5”且无距离米数、上步为 read_commissions 校验时，仍应直接进战斗
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("持盾的危机 消灭所有魔物 0/5", null, 0.5, 0.5),
            InteractionPromptVisible = true,
            LastTool = "read_commissions",
            LastToolCode = "ok"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("auto_fight", decision!.Tool);
        Assert.Equal(45, decision.Args["seconds"]!.Value<int>());
    }

    [Fact]
    public void Decide_ActiveChallengeWithVisibleMarker_ChasesMarkerInsteadOfFightingInPlace()
    {
        // 气球/护送类挑战没有距离数字但紫色标记仍可见时必须先追标记，不能原地 auto_fight
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("摧毁史莱姆气球 中断挑战", null, 0.55, 0.45),
            LastTool = "read_commissions",
            LastToolCode = "ok"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
    }

    [Fact]
    public void Decide_OtherUiAfterWait_ReturnsReturnMainUi()
    {
        // OtherUi 弹窗等待一次后仍停留在弹窗，应主动 return_main_ui 脱困
        var obs = new GameObservation
        {
            UiState = SmartUiState.OtherUi,
            LastTool = "wait",
            LastToolCode = "ok"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("return_main_ui", decision!.Tool);
    }

    [Fact]
    public void Decide_FarTrackerDistance_ReturnsTeleportNearObjective()
    {
        // 距离大于 150 米优先传送，即使有追踪标记
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", 150.1, 0.5, 0.5));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("teleport_near_objective", decision!.Tool);
        Assert.Empty(decision.Args.Properties());
    }

    [Fact]
    public void Decide_DistanceExactly150_DoesNotTeleportFallsToWalk()
    {
        // 边界值 150 不满足 “> 150”，落到移动分支
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", 150, 0.5, 0.5));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.Equal(8, decision.Args["seconds"]!.Value<int>());
    }

    [Fact]
    public void Decide_TrackerMarkerVisible_ReturnsWalkWithSeconds8()
    {
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", 30, 0.42, 0.6));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.Equal(8, decision.Args["seconds"]!.Value<int>());
    }

    [Fact]
    public void Decide_TrackerMarkerVisibleWithoutDistance_ReturnsWalk()
    {
        // 距离未识别但标记可见时仍应向标记行走
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", null, 0.42, 0.6));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.Equal(8, decision.Args["seconds"]!.Value<int>());
    }

    [Fact]
    public void Decide_TrackerWithoutHorizontalMarker_DoesNotWalk()
    {
        // 仅有纵向坐标（MarkerXNormalized 为 null）不满足移动条件，主界面回到读取委托页
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", 30, null, 0.6));

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("read_commissions", decision!.Tool);
    }

    [Fact]
    public void Decide_MainUiWithoutSignals_ReturnsReadCommissions()
    {
        var obs = MakeObservation(SmartUiState.MainUi);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("read_commissions", decision!.Tool);
        Assert.Empty(decision.Args.Properties());
    }

    [Theory]
    [InlineData(SmartUiState.Unknown)]
    [InlineData(SmartUiState.OtherUi)]
    public void Decide_UnknownOrOtherUi_WaitsAndReobserves(SmartUiState ui)
    {
        // 对话结束/转场瞬间可能识别为 Unknown/OtherUi，短暂等待后重新观察，避免直接判定失败
        var obs = MakeObservation(ui);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("wait", decision!.Tool);
        Assert.Equal(2, SmartArgumentReader.Int(decision.Args, "seconds", 1, 10, 1));
    }

    [Theory]
    [InlineData(SmartUiState.BigMap)]
    [InlineData(SmartUiState.HandbookCommission)]
    public void Decide_BlockingUiStatesWithoutSignals_ReturnsReturnMainUi(SmartUiState ui)
    {
        // 大地图/委托页卡住时确定性回退到 return_main_ui，避免返回 null 导致状态机直接中止
        var obs = MakeObservation(ui);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("return_main_ui", decision!.Tool);
        Assert.Empty(decision.Args.Properties());
    }

    [Fact]
    public void Decide_MainUiWithKnownCommissionsAndNoMarker_TracksNextCommissionAcrossSteps()
    {
        // 主界面无追踪标记但已知候选委托列表时，按 2 步周期轮换追踪候选委托，不出现奇偶锁死
        var commissions = new CommissionList(
            true,
            1,
            4,
            [new CommissionEntry(0, "攀高危险", "攀高危险"), new CommissionEntry(1, "圆滚滚的大团骚乱", "圆滚滚的大团骚乱")],
            "每日委托奖励 1/4");

        var step1 = SmartFallbackPolicy.Decide(new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = commissions,
            StepsUsed = 1
        });
        var step3 = SmartFallbackPolicy.Decide(new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = commissions,
            StepsUsed = 3
        });

        Assert.NotNull(step1);
        Assert.Equal("track_commission", step1!.Tool);
        Assert.Equal(0, step1.Args["index"]!.Value<int>());

        Assert.NotNull(step3);
        Assert.Equal("track_commission", step3!.Tool);
        Assert.Equal(1, step3.Args["index"]!.Value<int>());
    }

    [Fact]
    public void Decide_TalkUiWinsOverAllOtherSignals()
    {
        // 对话界面即使距离超远也优先推进对话
        var obs = MakeObservation(
            SmartUiState.Talk,
            new TrackerObservation("追踪", 999, null, null),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("auto_dialogue", decision!.Tool);
    }

    [Fact]
    public void Decide_NullObservation_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => SmartFallbackPolicy.Decide(null!));
    }

    [Fact]
    public void Decide_AfterSuccessfulTeleportStillOver150m_WalksInsteadOfLoopingTeleport()
    {
        // 最近传送锚点距目标仍有 259m 且落地背对紫标时，不能重复传送回同一锚点，应直接疾跑前进找标
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("消灭所有魔物 0/5 259m", 259, null, null),
            LastTool = "teleport_near_objective",
            LastToolCode = "ok"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
    }

    [Fact]
    public void Decide_WalkingProgressedOver150m_ContinuesWalkingInsteadOfTeleportingBack()
    {
        // 从 259m 走到 215m 正在持续拉近距离时，不能又传送回原锚点
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("消灭所有魔物 0/5 215m", 215, 0.5, 0.4),
            LastTool = "walk_toward_objective",
            LastToolCode = "progressed"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
    }

    [Fact]
    public void Decide_RightAfterTrackCommissionWithoutDistance_DoesNotAutoFight()
    {
        // 刚切换追踪到新委托且距离暂未识别时，不能误判为已在怪区而原地 1000m 外开战
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("消灭所有魔物 0/5", null, 0.5, 0.5),
            LastTool = "track_commission",
            LastToolCode = "ok"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.NotEqual("auto_fight", decision!.Tool);
    }

    [Fact]
    public void Decide_TeleportJustFailed_FallsBackToWalk()
    {
        // 传送刚刚失败时不再立刻重复传送，改向追踪标记行走，避免反复开关地图
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("追踪", 500, 0.5, 0.5),
            LastTool = "teleport_near_objective",
            LastToolCode = "teleport_failed"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
    }

    [Fact]
    public void Decide_ActiveTimedChallengeWithoutMarker_WalksAndSprintsInsteadOfOpeningHandbook()
    {
        // 限时挑战倒计时进行中即使暂时背对紫标（MarkerXNormalized 为 null），也必须继续环视疾跑，绝不开 F1 / 切委托
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = new CommissionList(true, 3, 4, [new CommissionEntry(0, "极速前进", "极速前进")], ""),
            Tracker = new TrackerObservation("剩余时间：65秒", null, null, null)
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
    }

    [Fact]
    public void Decide_TimedChallengeStartNearMarker_EnablesExactReach()
    {
        // 未开始的限时挑战起点且距离 ≤6m 时，回退策略应开启 exact_reach 短脉冲踩上压力石盘
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("极速前进 在限定时间内抵达终点 2m", 2, 0.6, 0.6)
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["exact_reach"]!.Value<bool>());
    }

    [Fact]
    public void Decide_SkipsUntrackableCommissions_WhenPickingFallbackCandidate()
    {
        // 已在大地图确认无追踪按钮的条目应跳过，避免反复误点已完成委托
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = new CommissionList(true, 3, 4,
            [
                new CommissionEntry(0, "邪恶的扩张", "邪恶的扩张"),
                new CommissionEntry(1, "攀高危险", "攀高危险"),
                new CommissionEntry(2, "鸽子、鸭子、小孩子", "鸽子、鸭子、小孩子")
            ], ""),
            UntrackableCommissions = ["邪恶的扩张 ", "攀高危险！"],
            StepsUsed = 0
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("track_commission", decision!.Tool);
        Assert.Equal(2, decision.Args["index"]!.Value<int>());
    }

    [Fact]
    public void Decide_TerrainBlockedWithoutCandidatesOver30m_RetriesTeleport()
    {
        // 此前走本地路径未填候选传送点时，terrain_blocked 且距离 >30m 应尝试重新传送兜底脱困
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("与提米对话 高处 70m", 70, 0.25, 0.4),
            LastTool = "walk_toward_objective",
            LastToolCode = "terrain_blocked"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("teleport_near_objective", decision!.Tool);
    }

    [Fact]
    public void Decide_MainUiWithTrackedDistanceAndNoMarker_WalksInsteadOfLoopingTrackCommission()
    {
        // 主界面追踪栏已有明确距离（92m）但背对紫标时，直接走 walk_toward_objective（自带环视找标），避免落入 track ↔ read 死循环
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = new CommissionList(true, 3, 4, [new CommissionEntry(0, "极速前进", "极速前进")], ""),
            Tracker = new TrackerObservation("在限定时间内抵达终点 92m", 92, null, null),
            LastTool = "read_commissions",
            LastToolCode = "ok"
        };

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("walk_toward_objective", decision!.Tool);
        Assert.True(decision.Args["sprint"]!.Value<bool>());
    }

    [Fact]
    public void Decide_MainUiAfterFailedTrackCommissionOrNonCommissionTracker_DoesNotBlindWalk()
    {
        // track_commission 失败（already_completed）后不应盲目朝无关距离行走
        var failedTrackObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = new CommissionList(true, 3, 4, [new CommissionEntry(0, "极速前进", "极速前进")], ""),
            Tracker = new TrackerObservation("在限定时间内抵达终点 92m", 92, null, null),
            LastTool = "track_commission",
            LastToolCode = "already_completed"
        };
        Assert.NotEqual("walk_toward_objective", SmartFallbackPolicy.Decide(failedTrackObs)?.Tool);

        // read_commissions 后若追踪栏是未识别意图的普通任务文本（非委托意图），不应盲走
        var unknownIntentObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = new CommissionList(true, 3, 4, [new CommissionEntry(0, "极速前进", "极速前进")], ""),
            Tracker = new TrackerObservation("前往蒙德城 80m", 80, null, null),
            LastTool = "read_commissions",
            LastToolCode = "ok"
        };
        Assert.NotEqual("walk_toward_objective", SmartFallbackPolicy.Decide(unknownIntentObs)?.Tool);
    }
}
