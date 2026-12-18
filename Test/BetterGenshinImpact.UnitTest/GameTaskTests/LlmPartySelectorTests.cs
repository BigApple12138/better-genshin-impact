using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Job;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>
/// LLM 选队的纯逻辑测试：候选解析、回复匹配与各种回退路径。不访问网络，不启动游戏。
/// </summary>
public sealed class LlmPartySelectorTests
{
    [Fact]
    public void ParseCandidates_SupportsAllSeparatorsAndSkipsBlankAndDuplicate()
    {
        var text = "日常队|跑图和委托\r\n雷国：高输出\n\n  采集队  \n日常队|重复的应被忽略\n风队:聚怪";

        var result = LlmPartySelector.ParseCandidates(text);

        Assert.Equal(["日常队", "雷国", "采集队", "风队"], result.Select(c => c.Name).ToArray());
        Assert.Equal("跑图和委托", result[0].Description);
        Assert.Equal("高输出", result[1].Description);
        Assert.Equal("", result[2].Description);
        Assert.Equal("聚怪", result[3].Description);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    public void ParseCandidates_EmptyText_ReturnsEmpty(string? text)
    {
        Assert.Empty(LlmPartySelector.ParseCandidates(text!));
    }

    [Theory]
    [InlineData("雷国", "雷国")]
    [InlineData("  雷国\n", "雷国")]
    [InlineData("\"雷国\"", "雷国")]
    [InlineData("「雷国」。", "雷国")]
    [InlineData("我选择雷国，因为它输出高", "雷国")]
    public void MatchReply_FindsCandidate(string reply, string expected)
    {
        var candidates = LlmPartySelector.ParseCandidates("日常队\n雷国");

        Assert.Equal(expected, LlmPartySelector.MatchReply(reply, candidates)?.Name);
    }

    [Fact]
    public void MatchReply_PrefersExactAndLongestName()
    {
        var candidates = LlmPartySelector.ParseCandidates("队1\n队10");

        Assert.Equal("队1", LlmPartySelector.MatchReply("队1", candidates)?.Name);
        Assert.Equal("队10", LlmPartySelector.MatchReply("队10", candidates)?.Name);
        // 回复是句子时，取包含的最长队伍名，避免“队10”被误判成“队1”
        Assert.Equal("队10", LlmPartySelector.MatchReply("建议使用队10", candidates)?.Name);
    }

    [Fact]
    public void MatchReply_MentionsMultipleCandidates_ReturnsNull()
    {
        var candidates = LlmPartySelector.ParseCandidates("雷国\n雷国队");

        // 同时提到两个候选时无法判断真实意图，回退由调用方沿用原队伍名
        Assert.Null(LlmPartySelector.MatchReply("不要用雷国，用雷国队", candidates));
        Assert.Null(LlmPartySelector.MatchReply("雷国或雷国队都可以", candidates));
        Assert.Equal("雷国队", LlmPartySelector.MatchReply("就用雷国队吧", candidates)?.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("不知道该选哪个")]
    public void MatchReply_NoMatch_ReturnsNull(string? reply)
    {
        var candidates = LlmPartySelector.ParseCandidates("日常队\n雷国");

        Assert.Null(LlmPartySelector.MatchReply(reply, candidates));
    }

    [Fact]
    public void BuildSystemPrompt_ContainsCandidatesAndExtraPrompt()
    {
        var candidates = LlmPartySelector.ParseCandidates("日常队|跑图\n雷国");

        var prompt = LlmPartySelector.BuildSystemPrompt(candidates, "周日优先选雷国");

        Assert.Contains("- 日常队：跑图", prompt);
        Assert.Contains("- 雷国", prompt);
        Assert.Contains("周日优先选雷国", prompt);
    }

    [Fact]
    public async Task ChooseAsync_Disabled_ReturnsFallback()
    {
        var config = new AllConfig();
        config.LlmPartySelectConfig.Enabled = false;
        config.LlmPartySelectConfig.Candidates = "日常队\n雷国";

        var result = await LlmPartySelector.ChooseAsync(config, "任务", "原队伍", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("原队伍", result);
    }

    [Fact]
    public async Task ChooseAsync_EnabledWithoutCandidates_ReturnsFallback()
    {
        var config = new AllConfig();
        config.LlmPartySelectConfig.Enabled = true;

        var result = await LlmPartySelector.ChooseAsync(config, "任务", "原队伍", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("原队伍", result);
    }

    [Fact]
    public async Task ChooseAsync_SingleCandidate_ReturnsItWithoutCallingLlm()
    {
        // 未配置端点和密钥：若误发请求会走失败回退，返回值就会是“原队伍”而不是候选
        var config = new AllConfig();
        config.LlmPartySelectConfig.Enabled = true;
        config.LlmPartySelectConfig.Candidates = "唯一队伍";

        var result = await LlmPartySelector.ChooseAsync(config, "任务", "原队伍", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("唯一队伍", result);
    }

    [Fact]
    public async Task ChooseAsync_LlmNotConfigured_FallsBack()
    {
        var config = new AllConfig();
        config.LlmPartySelectConfig.Enabled = true;
        config.LlmPartySelectConfig.Candidates = "日常队\n雷国";

        var result = await LlmPartySelector.ChooseAsync(config, "任务", "原队伍", NullLogger.Instance, CancellationToken.None);

        Assert.Equal("原队伍", result);
    }

    [Fact]
    public async Task ChooseAsync_Cancelled_PropagatesCancellation()
    {
        var config = new AllConfig();
        config.LlmPartySelectConfig.Enabled = true;
        config.LlmPartySelectConfig.Candidates = "日常队\n雷国";
        config.AutoComboBuildConfig.PlanningLlmEndpoint = "https://127.0.0.1:1/v1";
        config.AutoComboBuildConfig.ModelName = "test";
        config.AutoComboBuildConfig.ApiKey = "test";
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LlmPartySelector.ChooseAsync(config, "任务", "原队伍", NullLogger.Instance, cts.Token));
    }
}
