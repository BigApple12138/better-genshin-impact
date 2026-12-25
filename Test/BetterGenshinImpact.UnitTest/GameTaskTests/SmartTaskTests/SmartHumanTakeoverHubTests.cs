using BetterGenshinImpact.GameTask.SmartTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 人工接管协调中心（HITL）的超时自动恢复、提前响应与取消行为测试。
/// </summary>
public sealed class SmartHumanTakeoverHubTests
{
    [Fact]
    public async Task RequestTakeoverAsync_TimesOutWithSkipStepAndClearsCheckpoint()
    {
        var hub = new SmartHumanTakeoverHub();
        var result = await hub.RequestTakeoverAsync(
            SmartTakeoverReason.AgentRequested,
            "测试超时跳过",
            step: 3,
            subgoal: "测试目标",
            CancellationToken.None,
            timeout: TimeSpan.FromMilliseconds(60),
            timeoutResolution: SmartTakeoverResolution.SkipStep);

        Assert.Equal(SmartTakeoverResolution.SkipStep, result);
        Assert.Null(hub.CurrentCheckpoint);
    }

    [Fact]
    public async Task RequestTakeoverAsync_TimesOutWithAbort()
    {
        var hub = new SmartHumanTakeoverHub();
        var result = await hub.RequestTakeoverAsync(
            SmartTakeoverReason.MaxStallsReached,
            "测试超时终止",
            step: 5,
            subgoal: "测试目标",
            CancellationToken.None,
            timeout: TimeSpan.FromMilliseconds(60),
            timeoutResolution: SmartTakeoverResolution.Abort);

        Assert.Equal(SmartTakeoverResolution.Abort, result);
        Assert.Null(hub.CurrentCheckpoint);
    }

    [Fact]
    public async Task RequestTakeoverAsync_ResolveBeforeTimeout_ReturnsResume()
    {
        var hub = new SmartHumanTakeoverHub();
        var waitTask = hub.RequestTakeoverAsync(
            SmartTakeoverReason.AgentRequested,
            "测试提前恢复",
            step: 1,
            subgoal: "测试目标",
            CancellationToken.None,
            timeout: TimeSpan.FromSeconds(5),
            timeoutResolution: SmartTakeoverResolution.Abort);

        Assert.NotNull(hub.CurrentCheckpoint);
        Assert.True(hub.ResolveTakeover(SmartTakeoverResolution.Resume));
        var result = await waitTask;

        Assert.Equal(SmartTakeoverResolution.Resume, result);
        Assert.Null(hub.CurrentCheckpoint);
    }

    [Fact]
    public async Task RequestTakeoverAsync_ExternalCancellation_ThrowsOperationCanceledException()
    {
        var hub = new SmartHumanTakeoverHub();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(60));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            hub.RequestTakeoverAsync(
                SmartTakeoverReason.AgentRequested,
                "测试取消",
                step: 2,
                subgoal: "测试目标",
                cts.Token,
                timeout: TimeSpan.FromSeconds(5),
                timeoutResolution: SmartTakeoverResolution.SkipStep));

        Assert.Null(hub.CurrentCheckpoint);
    }
}
