using System.Diagnostics;
using BetterGenshinImpact.GameTask.AutoSkip.Assist;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>
/// 自动剧情 LLM 选项辅助的纯逻辑测试：提示词构造、模型回复解析与合法性校验、等待状态机。
/// 不访问网络。
/// </summary>
public sealed class LlmStoryAssistTests
{
    private static readonly string[] Options = ["日常聊聊", "询问委托进度", "直接离开"];

    [Fact]
    public void ParseDecision_MatchesExactOptionText()
    {
        var reply = "{\"option_index\": 1, \"option_text\": \"询问委托进度\"}";

        Assert.Equal("询问委托进度", LlmStoryAssistClient.ParseDecision(reply, Options));
    }

    [Fact]
    public void ParseDecision_AcceptsMarkdownFenceAndPreamble()
    {
        var reply = "```json\n{\"optionIndex\": 2, \"optionText\": \"直接离开\"}\n```";

        Assert.Equal("直接离开", LlmStoryAssistClient.ParseDecision(reply, Options));
    }

    [Fact]
    public void ParseDecision_PrefersOptionTextOverIndex()
    {
        // 编号从 1 开始理解偏差时，文本精确匹配仍然正确
        var reply = "{\"option_index\": 2, \"option_text\": \"日常聊聊\"}";

        Assert.Equal("日常聊聊", LlmStoryAssistClient.ParseDecision(reply, Options));
    }

    [Fact]
    public void ParseDecision_FallsBackToValidIndex()
    {
        Assert.Equal("询问委托进度", LlmStoryAssistClient.ParseDecision("{\"option_index\": 1, \"option_text\": \"\u201c随便写写\u201d\"}", Options));
        Assert.Equal("直接离开", LlmStoryAssistClient.ParseDecision("{\"option_index\": \"2\"}", Options));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("我不知道该选哪个")]
    [InlineData("{not json}")]
    [InlineData("{\"option_index\": -1, \"option_text\": \"\"}")]
    [InlineData("{\"option_index\": 5, \"option_text\": \"不存在的选项\"}")]
    [InlineData("[1, 2, 3]")]
    public void ParseDecision_InvalidOrUnmatched_ReturnsNull(string? reply)
    {
        Assert.Null(LlmStoryAssistClient.ParseDecision(reply, Options));
    }

    [Fact]
    public void BuildPrompts_ContainOptionsAndExtraPrompt()
    {
        var system = LlmStoryAssistClient.BuildSystemPrompt("优先选带奖励的选项");
        var user = LlmStoryAssistClient.BuildUserPrompt("规则关键词未命中", Options);

        Assert.Contains("只输出 JSON", system);
        Assert.Contains("优先选带奖励的选项", system);
        Assert.Contains("规则关键词未命中", user);
        Assert.Contains("0. 日常聊聊", user);
        Assert.Contains("2. 直接离开", user);
    }

    [Fact]
    public void BuildSystemPrompt_WithoutExtraPrompt_DoesNotAppendRequirement()
    {
        Assert.DoesNotContain("额外要求", LlmStoryAssistClient.BuildSystemPrompt("  "));
    }

    [Fact]
    public async Task Waiter_CompletesWithoutBlockingCaller()
    {
        var waiter = new LlmAssistWaiter();
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiter.Start(_ => gate.Task, TimeSpan.FromSeconds(10));

        Assert.True(waiter.IsWaiting);
        Assert.Equal(LlmAssistPollResult.Waiting, waiter.Poll(out _, out _));

        gate.SetResult("询问委托进度");
        string? chosen = null;
        var deadline = Stopwatch.StartNew();
        LlmAssistPollResult poll;
        do
        {
            poll = waiter.Poll(out chosen, out _);
            if (poll != LlmAssistPollResult.Completed)
            {
                await Task.Delay(10);
            }
        }
        while (poll != LlmAssistPollResult.Completed && deadline.Elapsed < TimeSpan.FromSeconds(5));

        Assert.Equal(LlmAssistPollResult.Completed, poll);
        Assert.Equal("询问委托进度", chosen);
        Assert.False(waiter.IsWaiting);
        Assert.Equal(LlmAssistPollResult.NotWaiting, waiter.Poll(out _, out _));
    }

    [Fact]
    public async Task Waiter_RequestExceptionIsCaughtAndReported()
    {
        var waiter = new LlmAssistWaiter();
        waiter.Start(_ => Task.FromException<string?>(new InvalidOperationException("boom")), TimeSpan.FromSeconds(5));

        var (poll, chosen, error) = await WaitForCompletionAsync(waiter, 2);

        Assert.Equal(LlmAssistPollResult.Completed, poll);
        Assert.Null(chosen);
        Assert.IsType<InvalidOperationException>(error);
    }

    [Fact]
    public async Task Waiter_TimeoutProducesTimeoutException()
    {
        var waiter = new LlmAssistWaiter();
        waiter.Start(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }, TimeSpan.FromMilliseconds(30));

        var (poll, chosen, error) = await WaitForCompletionAsync(waiter, 2);

        Assert.Equal(LlmAssistPollResult.Completed, poll);
        Assert.Null(chosen);
        Assert.IsType<TimeoutException>(error);
    }

    [Fact]
    public async Task Waiter_CancelDiscardsLateResult()
    {
        var waiter = new LlmAssistWaiter();
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiter.Start(_ => gate.Task, TimeSpan.FromSeconds(5));

        waiter.Cancel();
        Assert.False(waiter.IsWaiting);
        gate.SetResult("迟到的结果");
        await Task.Delay(50);

        Assert.Equal(LlmAssistPollResult.NotWaiting, waiter.Poll(out _, out _));
    }

    [Fact]
    public async Task Waiter_CancelOrRestartAfterCompletion_DoesNotThrowObjectDisposedException()
    {
        var waiter = new LlmAssistWaiter();
        waiter.Start(_ => Task.FromResult<string?>("已完成"), TimeSpan.FromSeconds(5));
        // 等待后台任务结束并释放内部 CancellationTokenSource，但不先调用 Poll
        await Task.Delay(50);

        waiter.Cancel();
        Assert.False(waiter.IsWaiting);

        waiter.Start(_ => Task.FromResult<string?>("第二次"), TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        waiter.Start(_ => Task.FromResult<string?>("第三次"), TimeSpan.FromSeconds(5));

        var (poll, chosen, error) = await WaitForCompletionAsync(waiter, 5);
        Assert.Equal(LlmAssistPollResult.Completed, poll);
        Assert.Equal("第三次", chosen);
        Assert.Null(error);
    }

    private static async Task<(LlmAssistPollResult Poll, string? Chosen, Exception? Error)> WaitForCompletionAsync(
        LlmAssistWaiter waiter, int timeoutSeconds)
    {
        var stopwatch = Stopwatch.StartNew();
        LlmAssistPollResult poll;
        string? chosen;
        Exception? error;
        do
        {
            poll = waiter.Poll(out chosen, out error);
            if (poll != LlmAssistPollResult.Completed)
            {
                await Task.Delay(10);
            }
        }
        while (poll != LlmAssistPollResult.Completed && stopwatch.Elapsed < TimeSpan.FromSeconds(timeoutSeconds));

        return (poll, chosen, error);
    }
}
