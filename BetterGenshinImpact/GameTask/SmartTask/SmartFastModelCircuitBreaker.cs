using System;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务双模型快执行器（FastExecutor）单轮熔断器：
/// 当快模型出现 HTTP 400 / 不支持图片 / 地址错误等永久性错误，或连续失败达到阈值时，
/// 在当前任务运行期间熔断快模型并统一降级到强规划模型，避免每步重复报错浪费耗时与请求额度。
/// 非线程安全，仅限单条顺序决策循环内使用。
/// </summary>
public sealed class SmartFastModelCircuitBreaker
{
    /// <summary>
    /// 瞬态/网关/限流/超时错误关键词：优先判定，避免响应体中偶现 `image_url`/`multimodal` 等词导致整轮误熔断。
    /// </summary>
    private static readonly string[] TransientErrorKeywords =
    [
        "HTTP 429",
        "HTTP 500",
        "HTTP 502",
        "HTTP 503",
        "HTTP 504",
        "rate limit",
        "temporarily unavailable",
        "service unavailable",
        "bad gateway",
        "gateway timeout",
        "timed out",
        "timeout",
        "请求超时",
        "超时"
    ];

    /// <summary>
    /// 明确的永久性模型/参数/视觉能力错误关键词（忽略大小写）。
    /// </summary>
    private static readonly string[] PermanentErrorKeywords =
    [
        "HTTP 400",
        "HTTP 401",
        "HTTP 403",
        "HTTP 404",
        "invalid_request_error",
        "invalid_parameter_error",
        "url error",
        "model_not_found",
        "not support image",
        "does not support image",
        "unsupported image",
        "不支持图片",
        "不支持视觉",
        "不支持多模态",
        "模型不存在"
    ];

    /// <summary>
    /// 熔断原因摘要最大长度（含省略号，字符）。
    /// </summary>
    private const int MaxReasonLength = 120;

    private readonly int _consecutiveFailureThreshold;

    /// <summary>
    /// 是否已完成本轮熔断。
    /// </summary>
    public bool IsOpen { get; private set; }

    /// <summary>
    /// 触发熔断时的单行截断原因说明；未熔断时为 null。
    /// </summary>
    public string? OpenReason { get; private set; }

    /// <summary>
    /// 当前连续失败次数（成功时归零）。
    /// </summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>
    /// 创建快模型单轮熔断器。
    /// </summary>
    /// <param name="consecutiveFailureThreshold">瞬态错误触发熔断所需的连续失败阈值（至少为 1）。</param>
    public SmartFastModelCircuitBreaker(int consecutiveFailureThreshold = 2)
    {
        _consecutiveFailureThreshold = Math.Max(1, consecutiveFailureThreshold);
    }

    /// <summary>
    /// 判断错误信息是否属于永久性模型配置、权限或视觉输入不支持错误。
    /// </summary>
    /// <param name="error">错误文本。</param>
    /// <returns>命中永久性错误特征返回 true。</returns>
    public static bool IsPermanentModelError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        // 先排除显式瞬态/网关/超时错误，避免外部响应体附带 image_url/multimodal 时误判为永久错误
        foreach (var transient in TransientErrorKeywords)
        {
            if (error.Contains(transient, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var keyword in PermanentErrorKeywords)
        {
            if (error.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 组合条件匹配易歧义词，降低子串误命中
        var mentionsNotSupported = error.Contains("not support", StringComparison.OrdinalIgnoreCase)
                                   || error.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                                   || error.Contains("invalid", StringComparison.OrdinalIgnoreCase);
        var mentionsVision = error.Contains("image_url", StringComparison.OrdinalIgnoreCase)
                             || error.Contains("multimodal", StringComparison.OrdinalIgnoreCase);
        if (mentionsNotSupported && mentionsVision)
        {
            return true;
        }

        return error.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
               && (error.Contains("model", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("endpoint", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 记录一次快模型调用或解析失败。
    /// </summary>
    /// <param name="error">失败原因。</param>
    /// <returns>本次调用首次触发熔断时返回 true，便于调用方只打印一次告警日志。</returns>
    public bool RecordFailure(string? error)
    {
        if (IsOpen)
        {
            return false;
        }

        ConsecutiveFailures++;
        if (!IsPermanentModelError(error) && ConsecutiveFailures < _consecutiveFailureThreshold)
        {
            return false;
        }

        IsOpen = true;
        OpenReason = FormatSingleLineReason(error);
        return true;
    }

    /// <summary>
    /// 记录一次快模型成功产出合法决策，清零连续失败计数。
    /// </summary>
    public void RecordSuccess()
    {
        ConsecutiveFailures = 0;
    }

    private static string FormatSingleLineReason(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "未知错误";
        }

        var singleLine = error
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        return singleLine.Length <= MaxReasonLength
            ? singleLine
            : singleLine[..(MaxReasonLength - 3)] + "...";
    }
}
