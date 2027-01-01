using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 轻量级单委托经验反思总结器：
/// 在委托成功完成或卡滞切走时，用 1 次纯文本 LLM 请求将最近动作轨迹提炼成 1 条可复用中文经验写入本地记忆库。
/// </summary>
public static class SmartAgentMemoryReflector
{
    private const int MaxTipLength = 80;
    private const int MaxTaskTypeLength = 48;
    private static readonly Regex FencePattern = new(@"```(?:json)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string SystemPrompt =
        "你是游戏自动化经验提炼助手。请根据给定的委托执行轨迹（纯文本），提炼出 1 条最值得明天复用的简短中文经验或避坑教训。" +
        "严格只输出一个 JSON 对象：{\"tip\":\"不超过80字的具体可操作经验\",\"task_type\":\"可选的任务类型如combat_high_ground或dialogue_npc\"}";

    /// <summary>
    /// 异步执行一次轻量反思并合并入本地记忆库（best-effort：任何异常仅记 debug，绝不中断主任务）。
    /// </summary>
    public static async Task TryReflectAndSaveAsync(
        AllConfig config,
        string? modelName,
        string? commissionName,
        bool succeeded,
        IReadOnlyList<string>? recentActions,
        string? currentTaskType,
        ILogger logger,
        CancellationToken ct,
        string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(commissionName) || recentActions is not { Count: > 0 })
        {
            return;
        }

        if (SmartLlmClient.ValidateConfiguration(config, modelName) != null)
        {
            return;
        }

        var tail = recentActions.Skip(Math.Max(0, recentActions.Count - 10)).ToArray();
        var userPrompt =
            $"委托名称：{commissionName}\n" +
            $"执行结果：{(succeeded ? "成功完成" : "卡滞跳过")}\n" +
            $"当前任务类型：{currentTaskType ?? "未知"}\n" +
            "最近动作轨迹：\n- " + string.Join("\n- ", tail);

        try
        {
            var res = await SmartLlmClient.AskAsync(
                config,
                modelName,
                SystemPrompt,
                userPrompt,
                jpeg: null,
                timeout: TimeSpan.FromSeconds(12),
                logger,
                ct).ConfigureAwait(false);
            if (res.Error != null || string.IsNullOrWhiteSpace(res.Reply))
            {
                return;
            }

            var (tip, parsedType) = ParseReflectionReply(res.Reply);
            if (!string.IsNullOrWhiteSpace(tip))
            {
                SmartAgentMemoryStore.RecordCommissionOutcome(
                    commissionName,
                    succeeded,
                    string.IsNullOrWhiteSpace(parsedType) ? currentTaskType : parsedType,
                    tip,
                    directory);
                logger.LogInformation("智能记忆库：已沉淀「{Name}」{Kind}经验：{Tip}",
                    commissionName, succeeded ? "成功" : "避坑", tip);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "智能记忆库：反思总结失败（已忽略，不影响主流程）");
        }
    }

    /// <summary>
    /// 解析反思总结回复（优先 JSON 对象，失败时回退提取首行纯文本）。
    /// </summary>
    internal static (string? Tip, string? TaskType) ParseReflectionReply(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return (null, null);
        }

        var cleaned = FencePattern.Replace(reply, string.Empty).Trim();
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                var obj = JObject.Parse(cleaned[start..(end + 1)]);
                var tip = obj["tip"]?.Value<string>()?.Trim();
                var taskType = obj["task_type"]?.Value<string>()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(taskType) && taskType.Length > MaxTaskTypeLength)
                {
                    taskType = taskType[..MaxTaskTypeLength];
                }

                if (!string.IsNullOrWhiteSpace(tip))
                {
                    return (Truncate(tip, MaxTipLength), string.IsNullOrWhiteSpace(taskType) ? null : taskType);
                }
            }
            catch (Exception)
            {
                // JSON 解析失败时回退纯文本提炼
            }
        }

        var firstLine = cleaned
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(firstLine)
            ? (null, null)
            : (Truncate(firstLine, MaxTipLength), null);
    }

    private static string Truncate(string text, int maxLength)
        => text.Length <= maxLength ? text : text[..maxLength];
}
