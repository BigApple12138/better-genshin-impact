using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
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
    /// 前置思考分析的最大保留长度。
    /// </summary>
    private const int MaxThoughtLength = 400;

    /// <summary>
    /// LLM 判定任务类型的最大保留长度。
    /// </summary>
    private const int MaxTaskTypeLength = 48;

    /// <summary>
    /// Markdown 代码围栏标记。
    /// </summary>
    private static readonly Regex CodeFencePattern = new(@"```(?:json)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 兼容 DeepSeek 原生 DSML 工具调用格式：&lt;｜DSML｜ invoke name="..."&gt;...&lt;/｜DSML｜ invoke&gt;。
    /// </summary>
    private static readonly Regex DsmlInvokePattern = new(
        @"<[｜|]DSML[｜|]\s*invoke\s+name=""([^""]+)""[^>]*>(.*?)</[｜|]DSML[｜|]\s*invoke>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    /// <summary>
    /// 匹配 DSML 参数标签：&lt;｜DSML｜ parameter name="..." ...&gt;...&lt;/｜DSML｜ parameter&gt;。
    /// </summary>
    private static readonly Regex DsmlParameterPattern = new(
        @"<[｜|]DSML[｜|]\s*parameter\s+name=""([^""]+)""[^>]*>(.*?)</[｜|]DSML[｜|]\s*parameter>",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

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

        var hasNonWhitelistToolRoot = false;
        try
        {
            // 去掉 Markdown 代码围栏，先截取第一个 { 到最后一个 } 之间的单对象 JSON 尝试解析
            var cleaned = CodeFencePattern.Replace(reply, "");
            var start = cleaned.IndexOf('{');
            var end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                if (TryParseDsmlInvoke(reply, allowedTools, out var dsmlOnly))
                {
                    return dsmlOnly;
                }

                return TrySalvageToolCall(reply, allowedTools);
            }

            try
            {
                var root = JObject.Parse(cleaned[start..(end + 1)]);
                if (TryBuildDecision(root, allowedTools, out var single))
                {
                    return single;
                }

                if (root["tool"] is JValue { Type: JTokenType.String })
                {
                    hasNonWhitelistToolRoot = true;
                }
            }
            catch (JsonException)
            {
                // 模型偶尔连续输出多个 JSON 对象；单对象切片解析失败时按多内容流式解析
            }

            // 兼容模型重复/连续输出多个 JSON 对象：按顺序读取，返回第一个合法决策
            using var stringReader = new StringReader(cleaned);
            using var reader = new JsonTextReader(stringReader) { SupportMultipleContent = true };
            while (true)
            {
                try
                {
                    if (!reader.Read())
                    {
                        break;
                    }
                }
                catch (JsonReaderException)
                {
                    break;
                }

                if (reader.TokenType != JsonToken.StartObject)
                {
                    continue;
                }

                try
                {
                    var root = JObject.Load(reader);
                    if (TryBuildDecision(root, allowedTools, out var decision))
                    {
                        return decision;
                    }
                }
                catch (JsonReaderException)
                {
                    break;
                }
            }

            // 标准 JSON 解析均未命中时，兜底解析 DeepSeek 原生 DSML 工具调用 XML
            if (TryParseDsmlInvoke(reply, allowedTools, out var dsmlDecision))
            {
                return dsmlDecision;
            }

            return hasNonWhitelistToolRoot ? null : TrySalvageToolCall(reply, allowedTools);
        }
        catch (Exception)
        {
            // 非法 JSON、类型异常等一律视为无效决策
            return null;
        }
    }

    private static readonly Regex ToolFieldPattern = new(
        @"""tool""\s*:\s*""(?<tool>[A-Za-z_][A-Za-z0-9_]*)""",
        RegexOptions.Compiled);

    private static readonly Regex ArgsFieldPattern = new(
        @"""args""\s*:\s*",
        RegexOptions.Compiled);

    private static readonly Regex ReasonFieldPattern = new(
        @"""reason""\s*:\s*""(?<reason>(?:\\.|[^""\\])*)""",
        RegexOptions.Compiled);

    private static readonly Regex TaskTypeFieldPattern = new(
        @"""task_type""\s*:\s*""(?<task_type>[A-Za-z0-9_\-]+)""",
        RegexOptions.Compiled);

    private static readonly Regex ThoughtFieldPattern = new(
        @"""thought""\s*:\s*""(?<thought>(?:\\.|[^""\\])*)",
        RegexOptions.Compiled);

    private static SmartDecision? TrySalvageToolCall(string reply, IReadOnlySet<string> allowedTools)
    {
        var allTools = ToolFieldPattern.Matches(reply);
        for (var i = 0; i < allTools.Count; i++)
        {
            var match = allTools[i];
            var tool = match.Groups["tool"].Value;
            if (!allowedTools.Contains(tool))
            {
                continue;
            }

            var sliceStart = match.Index + match.Length;
            var nextToolIdx = i + 1 < allTools.Count ? allTools[i + 1].Index : reply.Length;
            var windowEnd = Math.Min(reply.Length, Math.Min(sliceStart + 1500, nextToolIdx));
            if (windowEnd <= sliceStart)
            {
                continue;
            }

            var slice = reply[sliceStart..windowEnd];
            var args = new JObject();
            var argsMatch = ArgsFieldPattern.Match(slice);
            if (argsMatch.Success)
            {
                var p = argsMatch.Index + argsMatch.Length;
                while (p < slice.Length && char.IsWhiteSpace(slice[p]))
                {
                    p++;
                }

                if (p >= slice.Length || slice[p] != '{')
                {
                    continue;
                }

                if (!TryExtractBalancedObject(slice, p, out var jsonText))
                {
                    continue;
                }

                try
                {
                    if (JObject.Parse(jsonText) is not JObject parsed)
                    {
                        continue;
                    }

                    args = parsed;
                }
                catch (JsonException)
                {
                    continue;
                }
            }

            var prefixStart = i > 0 ? allTools[i - 1].Index + allTools[i - 1].Length : 0;
            prefixStart = Math.Max(prefixStart, Math.Max(0, match.Index - 1000));
            var prefix = match.Index > prefixStart ? reply[prefixStart..match.Index] : string.Empty;

            var reason = "salvage_fallback";
            var reasonMatch = ReasonFieldPattern.Match(slice);
            if (reasonMatch.Success)
            {
                reason = reasonMatch.Groups["reason"].Value;
            }

            var candidate = new JObject
            {
                ["tool"] = tool,
                ["args"] = args,
                ["reason"] = reason
            };

            var taskTypeMatches = TaskTypeFieldPattern.Matches(prefix);
            if (taskTypeMatches.Count > 0)
            {
                candidate["task_type"] = taskTypeMatches[^1].Groups["task_type"].Value;
            }

            var thoughtMatches = ThoughtFieldPattern.Matches(prefix);
            if (thoughtMatches.Count > 0)
            {
                candidate["thought"] = thoughtMatches[^1].Groups["thought"].Value;
            }

            if (TryBuildDecision(candidate, allowedTools, out var decision))
            {
                return decision;
            }
        }

        return null;
    }

    private static bool TryExtractBalancedObject(string text, int openIndex, out string json)
    {
        json = string.Empty;
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = openIndex; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == '{')
            {
                depth++;
            }
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                {
                    json = text[openIndex..(i + 1)];
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 校验并构造单个 JSON 对象的决策：工具名必须是非空字符串且在白名单内，参数要求为对象。
    /// </summary>
    /// <param name="root">待校验的 JSON 对象。</param>
    /// <param name="allowedTools">允许调用的工具白名单。</param>
    /// <param name="decision">解析成功的决策。</param>
    /// <returns>合法返回 true，否则返回 false。</returns>
    private static bool TryBuildDecision(JObject root, IReadOnlySet<string> allowedTools, out SmartDecision? decision)
    {
        decision = null;

        // 工具名必须是字符串、非空且在调用方给定的白名单内
        if (root["tool"] is not JValue { Type: JTokenType.String } toolToken)
        {
            return false;
        }
        var tool = toolToken.Value<string>()?.Trim();
        if (string.IsNullOrEmpty(tool) || !allowedTools.Contains(tool))
        {
            return false;
        }

        // 参数必须是对象，否则视为空参数
        var args = root["args"] as JObject ?? new JObject();

        // 理由、前置思考与任务类型均只作为日志/策略数据，截断避免异常长文本
        var reason = root["reason"] is JValue { Type: JTokenType.String } reasonToken
            ? reasonToken.Value<string>() ?? ""
            : "";
        if (reason.Length > MaxReasonLength)
        {
            reason = reason[..MaxReasonLength];
        }

        var thought = ReadTrimmedOptionalString(root["thought"], MaxThoughtLength);
        var taskType = ReadTrimmedOptionalString(root["task_type"], MaxTaskTypeLength)?.ToLowerInvariant();

        decision = new SmartDecision(tool, args, reason)
        {
            Thought = thought,
            TaskType = taskType
        };
        return true;
    }

    private static string? ReadTrimmedOptionalString(JToken? token, int maxLength)
    {
        if (token is not JValue { Type: JTokenType.String } strToken)
        {
            return null;
        }

        var text = strToken.Value<string>()?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length > maxLength ? text[..maxLength] : text;
    }

    /// <summary>
    /// 解析 DeepSeek 原生 DSML 工具调用格式，兼容 args 嵌套 JSON 与扁平参数两种写法。
    /// </summary>
    private static bool TryParseDsmlInvoke(string reply, IReadOnlySet<string> allowedTools, out SmartDecision? decision)
    {
        decision = null;
        foreach (Match invokeMatch in DsmlInvokePattern.Matches(reply))
        {
            var tool = invokeMatch.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(tool) || !allowedTools.Contains(tool))
            {
                continue;
            }

            var body = invokeMatch.Groups[2].Value;
            var args = new JObject();
            var reason = "";
            string? thought = null;
            string? taskType = null;
            foreach (Match paramMatch in DsmlParameterPattern.Matches(body))
            {
                var paramName = paramMatch.Groups[1].Value.Trim();
                var rawValue = paramMatch.Groups[2].Value.Trim();
                if (string.Equals(paramName, "args", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (JToken.Parse(rawValue) is JObject parsedArgs)
                        {
                            args = parsedArgs;
                        }
                    }
                    catch (JsonException)
                    {
                        // 非合法 JSON 对象时忽略，保持空参数
                    }
                }
                else if (string.Equals(paramName, "reason", StringComparison.OrdinalIgnoreCase))
                {
                    if (rawValue.EndsWith("\"}", StringComparison.Ordinal))
                    {
                        rawValue = rawValue[..^2];
                    }
                    reason = rawValue;
                }
                else if (string.Equals(paramName, "thought", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(rawValue))
                    {
                        thought = rawValue.Length > MaxThoughtLength ? rawValue[..MaxThoughtLength] : rawValue;
                    }
                }
                else if (string.Equals(paramName, "task_type", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(rawValue))
                    {
                        var lowered = rawValue.ToLowerInvariant();
                        taskType = lowered.Length > MaxTaskTypeLength ? lowered[..MaxTaskTypeLength] : lowered;
                    }
                }
                else if (!string.IsNullOrEmpty(paramName))
                {
                    if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                    {
                        args[paramName] = intVal;
                    }
                    else if (double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleVal))
                    {
                        args[paramName] = doubleVal;
                    }
                    else if (bool.TryParse(rawValue, out var boolVal))
                    {
                        args[paramName] = boolVal;
                    }
                    else
                    {
                        args[paramName] = rawValue;
                    }
                }
            }

            if (reason.Length > MaxReasonLength)
            {
                reason = reason[..MaxReasonLength];
            }

            decision = new SmartDecision(tool, args, reason)
            {
                Thought = thought,
                TaskType = taskType
            };
            return true;
        }

        return false;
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
                // JObject 中装箱的整数可能是 int/short/byte/uint 等任意整数类型，Json.NET 解析 JSON 字面量
                // 时还会使用 long 或超大整数 BigInteger/ulong；逐一识别并钳制，避免 Value<long>() 抛出异常
                var rawValue = (token as JValue)?.Value;
                switch (rawValue)
                {
                    case long longValue:
                        value = longValue;
                        break;
                    case int intValue:
                        value = intValue;
                        break;
                    case short shortValue:
                        value = shortValue;
                        break;
                    case sbyte sbyteValue:
                        value = sbyteValue;
                        break;
                    case byte byteValue:
                        value = byteValue;
                        break;
                    case ushort ushortValue:
                        value = ushortValue;
                        break;
                    case uint uintValue:
                        value = uintValue;
                        break;
                    case ulong ulongValue:
                        // ulong 超出 long 范围时必然超过上限，按上限钳制
                        value = ulongValue > long.MaxValue ? long.MaxValue : (long)ulongValue;
                        break;
                    case BigInteger bigValue:
                        // 超出 long 范围的超大整数按符号钳制到 long 边界，后续再钳制到 [min, max]
                        value = bigValue > long.MaxValue ? long.MaxValue
                            : bigValue < long.MinValue ? long.MinValue
                            : (long)bigValue;
                        break;
                    default:
                        return fallback;
                }
                break;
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

    /// <summary>
    /// 从 <paramref name="args"/> 的 <paramref name="name"/> 字段读取非空字符串（去首尾空白）；
    /// 缺失、非字符串或空白时返回 <paramref name="fallback"/>。
    /// </summary>
    public static string String(JObject args, string name, string fallback = "")
    {
        if (args[name] is not JValue { Type: JTokenType.String } token)
        {
            return fallback;
        }

        var value = token.Value<string>()?.Trim();
        return string.IsNullOrEmpty(value) ? fallback : value;
    }

    /// <summary>
    /// 从 <paramref name="args"/> 的 <paramref name="name"/> 字段读取布尔值；
    /// 兼容布尔字面量与 "true"/"false" 字符串，缺失或无法解析时返回 <paramref name="fallback"/>。
    /// </summary>
    public static bool Bool(JObject args, string name, bool fallback = false)
    {
        if (args[name] is not { } token)
        {
            return fallback;
        }

        return token.Type switch
        {
            JTokenType.Boolean => token.Value<bool>(),
            JTokenType.String when bool.TryParse(token.Value<string>()?.Trim(), out var parsed) => parsed,
            _ => fallback
        };
    }
}
