using BetterGenshinImpact.GameTask.SmartTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能每日委托 LLM 客户端的纯逻辑辅助测试（不发起网络请求）。
/// </summary>
public sealed class SmartLlmClientTests
{
    [Fact]
    public void ClampTimeout_OutOfRange_ClampsToBounds()
    {
        // 负数与零按最短 1 秒处理，超大值按最长 600 秒处理，避免 CancelAfter 参数异常
        Assert.Equal(TimeSpan.FromSeconds(1), SmartLlmClient.ClampTimeout(TimeSpan.FromSeconds(-5)));
        Assert.Equal(TimeSpan.FromSeconds(1), SmartLlmClient.ClampTimeout(TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromSeconds(600), SmartLlmClient.ClampTimeout(TimeSpan.FromDays(100000)));
    }

    [Fact]
    public void ClampTimeout_InRange_Unchanged()
    {
        Assert.Equal(TimeSpan.FromSeconds(20), SmartLlmClient.ClampTimeout(TimeSpan.FromSeconds(20)));
        Assert.Equal(TimeSpan.FromSeconds(1), SmartLlmClient.ClampTimeout(TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(600), SmartLlmClient.ClampTimeout(TimeSpan.FromSeconds(600)));
    }
}
