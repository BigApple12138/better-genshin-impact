using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// LLM 决策回复的纯逻辑解析器。
/// 只接受单个 JSON 对象，工具名必须落在调用方给定的白名单内。
/// </summary>
public static class SmartDecisionParser
{
    /// <summary>
    /// 决策理由的最大保留长度。
    /// </summary>
    private const int MaxReasonLength = 200;

    /// <summary>
    /// Markdown 代码围栏标记。
    /// </summary>
    private static readonly Regex CodeFencePattern = new(@"```(?:json)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 解析模型回复为决策；任何非法内容（无 JSON、工具不在白名单等）返回 null。
    /// </summary>
    /// <param name="reply">LLM 原始回复文本。</param>
    /// <param name="allowedTools">允许调用的工具白名单。</param>
    /// <returns>解析成功的决策；失败时为 null。</returns>
    public static SmartDecision? Parse(string? reply, IReadOnlySet<string> allowedTools)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        try
        {
            // 去掉 Markdown 代码围栏，再截取第一个 { 到最后一个 } 之间的 JSON 对象
            var cleaned = CodeFencePattern.Replace(reply, "");
            var start = cleaned.IndexOf('{');
            var end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            var root = JObject.Parse(cleaned[start..(end + 1)]);

            // 工具名必须是字符串、非空且在调用方给定的白名单内
            if (root["tool"] is not JValue { Type: JTokenType.String } toolToken)
            {
                return null;
            }
            var tool = toolToken.Value<string>()?.Trim();
            if (string.IsNullOrEmpty(tool) || !allowedTools.Contains(tool))
            {
                return null;
            }

            // 参数必须是对象，否则视为空参数
            var args = root["args"] as JObject ?? new JObject();

            // 理由只作为日志/提示数据，截断避免异常长文本
            var reason = root["reason"] is JValue { Type: JTokenType.String } reasonToken
                ? reasonToken.Value<string>() ?? ""
                : "";
            if (reason.Length > MaxReasonLength)
            {
                reason = reason[..MaxReasonLength];
            }

            return new SmartDecision(tool, args, reason);
        }
        catch (Exception)
        {
            // 非法 JSON、类型异常等一律视为无效决策
            return null;
        }
    }
}

/// <summary>
/// 决策参数读取工具：从参数对象中读取受钳制的整数。
/// </summary>
public static class SmartArgumentReader
{
    /// <summary>
    /// 从 <paramref name="args"/> 的 <paramref name="name"/> 字段读取整数，钳制到 [min, max]。
    /// 兼容 int / long / 字符串形式；超出 long 范围的超大整数按符号钳制到边界；
    /// 缺失、非整数或无法解析时返回 <paramref name="fallback"/>。
    /// </summary>
    public static int Int(JObject args, string name, int min, int max, int fallback)
    {
        if (args[name] is not { } token)
        {
            return fallback;
        }

        // 只接受整数或整数字符串，浮点数/布尔/对象等一律回退
        long value;
        switch (token.Type)
        {
            case JTokenType.Integer:
                // 仅接受 long 范围内的整数；超出 long 的超大整数（Json.NET 会存为 BigInteger / ulong）
                // 按符号钳制到边界，避免 Value<long>() 抛出异常
                if (token is JValue { Value: long longValue })
                {
                    value = longValue;
                    break;
                }
                if (token is JValue { Value: BigInteger bigValue })
                {
                    return bigValue.Sign < 0 ? min : max;
                }
                if (token is JValue { Value: ulong })
                {
                    // ulong 必然超过 int 上限，直接钳制到上限
                    return max;
                }
                return fallback;
            case JTokenType.String:
                if (!long.TryParse(token.Value<string>()?.Trim(), out value))
                {
                    return fallback;
                }
                break;
            default:
                return fallback;
        }

        // 钳制到允许范围，注意 long 可能超出 int 范围
        if (value < min)
        {
            return min;
        }
        if (value > max)
        {
            return max;
        }
        return (int)value;
    }
}
