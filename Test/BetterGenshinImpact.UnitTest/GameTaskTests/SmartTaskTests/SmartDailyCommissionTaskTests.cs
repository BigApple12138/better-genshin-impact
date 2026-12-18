using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能每日委托任务壳的结果映射纯逻辑测试。
/// </summary>
public sealed class SmartDailyCommissionTaskTests
{
    /// <summary>
    /// 构造循环结果。
    /// </summary>
    /// <param name="success">是否成功完成。</param>
    /// <param name="partial">是否部分完成。</param>
    /// <param name="timedOut">是否因超时停止。</param>
    /// <param name="message">结果说明。</param>
    /// <returns>循环结果。</returns>
    private static SmartAgentLoopResult MakeResult(
        bool success = false,
        bool partial = false,
        bool timedOut = false,
        string message = "结果说明")
    {
        return new SmartAgentLoopResult(success, partial, message, 3, 1, 0, "logs/run", timedOut);
    }

    [Fact]
    public void MapLoopResult_Success_MapsToSucceeded()
    {
        var mapped = SmartDailyCommissionTask.MapLoopResult(MakeResult(success: true), planOnly: false);

        Assert.Equal(SoloTaskResultKind.Succeeded, mapped.Kind);
        Assert.Null(mapped.ReasonCode);
        Assert.Equal("结果说明", mapped.Message);
    }

    [Fact]
    public void MapLoopResult_PlanOnlyPartial_MapsToUnverified()
    {
        var mapped = SmartDailyCommissionTask.MapLoopResult(MakeResult(partial: true), planOnly: true);

        Assert.Equal(SoloTaskResultKind.Unverified, mapped.Kind);
        Assert.Null(mapped.ReasonCode);
    }

    [Fact]
    public void MapLoopResult_TimeoutWithProgress_MapsToPartialLimitReached()
    {
        var mapped = SmartDailyCommissionTask.MapLoopResult(MakeResult(partial: true, timedOut: true), planOnly: false);

        Assert.Equal(SoloTaskResultKind.Partial, mapped.Kind);
        Assert.Equal(SoloTaskReasons.LimitReached, mapped.ReasonCode);
    }

    [Fact]
    public void MapLoopResult_TimeoutWithoutProgress_MapsToFailedLimitReached()
    {
        // 超时且无进度应映射为 limit_reached，而不是误导性的 no_decision
        var mapped = SmartDailyCommissionTask.MapLoopResult(MakeResult(timedOut: true), planOnly: false);

        Assert.Equal(SoloTaskResultKind.Failed, mapped.Kind);
        Assert.Equal(SoloTaskReasons.LimitReached, mapped.ReasonCode);
    }

    [Fact]
    public void MapLoopResult_NoDecision_MapsToFailedNoDecision()
    {
        var mapped = SmartDailyCommissionTask.MapLoopResult(MakeResult(), planOnly: false);

        Assert.Equal(SoloTaskResultKind.Failed, mapped.Kind);
        Assert.Equal(SmartDailyCommissionTask.ReasonNoDecision, mapped.ReasonCode);
    }
}
