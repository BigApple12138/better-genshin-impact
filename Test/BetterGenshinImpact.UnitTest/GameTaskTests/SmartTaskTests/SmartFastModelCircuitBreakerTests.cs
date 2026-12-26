using BetterGenshinImpact.GameTask.SmartTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 双模型快执行器单轮熔断器行为测试。
/// </summary>
public sealed class SmartFastModelCircuitBreakerTests
{
    [Theory]
    [InlineData("LLM 请求失败：HTTP 400 (invalid_request_error: invalid_parameter_error)\nurl error, please check url！")]
    [InlineData("HTTP 401 Unauthorized")]
    [InlineData("HTTP 404 model_not_found: does not exist")]
    [InlineData("this model does not support image_url multimodal input")]
    [InlineData("该模型不支持图片输入")]
    public void RecordFailure_PermanentErrorOpensImmediatelyOnce(string error)
    {
        var breaker = new SmartFastModelCircuitBreaker();

        Assert.True(SmartFastModelCircuitBreaker.IsPermanentModelError(error));
        Assert.True(breaker.RecordFailure(error));
        Assert.True(breaker.IsOpen);
        Assert.NotNull(breaker.OpenReason);
        Assert.DoesNotContain("\n", breaker.OpenReason);

        // 已熔断后再次记录不再返回 true，避免重复刷屏告警
        Assert.False(breaker.RecordFailure(error));
    }

    [Theory]
    [InlineData("HTTP 500 multimodal backend temporarily unavailable")]
    [InlineData("failed to download image_url: timeout")]
    [InlineData("HTTP 429 rate limit exceeded")]
    [InlineData("HTTP 503 Service Unavailable")]
    [InlineData("parse_failed")]
    [InlineData("LLM 在 30 秒内没有返回，请求超时。")]
    [InlineData(null)]
    public void IsPermanentModelError_DoesNotMisclassifyTransientErrors(string? error)
    {
        Assert.False(SmartFastModelCircuitBreaker.IsPermanentModelError(error));
    }

    [Fact]
    public void RecordFailure_TransientErrorsResetOnSuccessAndOpenAtThreshold()
    {
        var breaker = new SmartFastModelCircuitBreaker(consecutiveFailureThreshold: 2);

        // 单次瞬态失败不熔断
        Assert.False(breaker.RecordFailure("parse_failed"));
        Assert.False(breaker.IsOpen);
        Assert.Equal(1, breaker.ConsecutiveFailures);

        // 成功后计数清零
        breaker.RecordSuccess();
        Assert.Equal(0, breaker.ConsecutiveFailures);

        // 再次连续两次瞬态失败后触发熔断
        Assert.False(breaker.RecordFailure("LLM 在 30 秒内没有返回，请求超时。"));
        Assert.False(breaker.IsOpen);
        Assert.True(breaker.RecordFailure("HTTP 503 Service Unavailable"));
        Assert.True(breaker.IsOpen);
        Assert.Equal("HTTP 503 Service Unavailable", breaker.OpenReason);
    }

    [Fact]
    public void RecordFailure_ClampsThresholdAndCapsOpenReasonLength()
    {
        var breaker = new SmartFastModelCircuitBreaker(consecutiveFailureThreshold: 0);
        var longError = new string('x', 200);

        Assert.True(breaker.RecordFailure(longError));
        Assert.True(breaker.IsOpen);
        Assert.NotNull(breaker.OpenReason);
        Assert.True(breaker.OpenReason!.Length <= 120);
        Assert.EndsWith("...", breaker.OpenReason);
    }
}
