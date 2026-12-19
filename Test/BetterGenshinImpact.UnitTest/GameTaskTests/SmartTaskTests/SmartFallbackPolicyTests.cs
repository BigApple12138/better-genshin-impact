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
    public void Decide_InteractionPromptVisible_ReturnsInteract()
    {
        // F 交互提示优先于追踪距离与移动
        var obs = MakeObservation(
            SmartUiState.MainUi,
            new TrackerObservation("追踪", 500, 0.5, 0.5),
            prompt: true);

        var decision = SmartFallbackPolicy.Decide(obs);

        Assert.NotNull(decision);
        Assert.Equal("interact", decision!.Tool);
        Assert.Empty(decision.Args.Properties());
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
    [InlineData(SmartUiState.BigMap)]
    [InlineData(SmartUiState.HandbookCommission)]
    [InlineData(SmartUiState.OtherUi)]
    public void Decide_OtherUiStatesWithoutSignals_ReturnsNull(SmartUiState ui)
    {
        // 无法推进的界面返回 null，由状态机判定失败
        var obs = MakeObservation(ui);

        Assert.Null(SmartFallbackPolicy.Decide(obs));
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
}
