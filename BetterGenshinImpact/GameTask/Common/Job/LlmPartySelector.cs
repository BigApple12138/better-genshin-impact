using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 让 LLM 根据任务内容，从候选队伍中挑选一个队伍。
/// 任何失败（未启用、未配置、网络错误、超时、返回了候选以外的内容）都回退到调用方给的原队伍名，
/// 因此不会让一条龙因为 LLM 不可用而中断。
/// </summary>
public static class LlmPartySelector
{
    /// <summary>
    /// 一个候选队伍
    /// </summary>
    public sealed record PartyCandidate(string Name, string Description);

    /// <summary>
    /// 选择本次任务使用的队伍。
    /// </summary>
    /// <param name="config">配置根</param>
    /// <param name="taskDescription">任务描述，例如“自动秘境：炼狱…”</param>
    /// <param name="fallbackPartyName">原来手填的队伍名（可能是正则，可能为空），LLM 不可用时原样返回</param>
    /// <param name="logger">日志</param>
    /// <param name="ct">取消令牌，用户取消时会抛出 OperationCanceledException</param>
    /// <returns>用于 <c>SwitchPartyTask</c> 的队伍名（作为正则匹配）</returns>
    public static async Task<string> ChooseAsync(
        AllConfig config, string taskDescription, string fallbackPartyName, ILogger logger, CancellationToken ct)
    {
        var selectConfig = config.LlmPartySelectConfig;
        if (!selectConfig.Enabled)
        {
            return fallbackPartyName;
        }

        var candidates = ParseCandidates(selectConfig.Candidates);
        if (candidates.Count == 0)
        {
            logger.LogWarning("LLM 选队已启用但没有配置候选队伍，沿用原队伍名");
            return fallbackPartyName;
        }

        if (candidates.Count == 1)
        {
            logger.LogInformation("LLM 选队：只有一个候选队伍，直接使用 {Name}", candidates[0].Name);
            return Regex.Escape(candidates[0].Name);
        }

        try
        {
            var chosen = await AskLlmAsync(config, selectConfig, candidates, taskDescription, logger, ct);
            if (chosen is null)
            {
                logger.LogWarning("LLM 选队：返回内容不在候选队伍中，沿用原队伍名");
                return fallbackPartyName;
            }

            logger.LogInformation("LLM 选队：任务「{Task}」选择队伍「{Party}」", taskDescription, chosen.Name);
            return Regex.Escape(chosen.Name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogWarning("LLM 选队失败，沿用原队伍名：{Message}", e.Message);
            return fallbackPartyName;
        }
    }

    /// <summary>
    /// 解析候选队伍文本，每行「队伍名|说明」，也接受全角竖线和冒号作分隔符。
    /// </summary>
    public static List<PartyCandidate> ParseCandidates(string text)
    {
        var result = new List<PartyCandidate>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var index = line.IndexOfAny(['|', '｜', '：', ':']);
            var name = (index < 0 ? line : line[..index]).Trim();
            var description = index < 0 ? "" : line[(index + 1)..].Trim();
            if (name.Length > 0 && result.All(c => c.Name != name))
            {
                result.Add(new PartyCandidate(name, description));
            }
        }

        return result;
    }

    /// <summary>
    /// 构造发给 LLM 的系统提示词
    /// </summary>
    public static string BuildSystemPrompt(IReadOnlyList<PartyCandidate> candidates, string extraPrompt)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是《原神》自动化脚本的队伍选择助手。");
        sb.AppendLine("请根据用户给出的任务，从下面的候选队伍中选出最合适的一个。");
        sb.AppendLine();
        sb.AppendLine("候选队伍：");
        foreach (var c in candidates)
        {
            sb.AppendLine(string.IsNullOrEmpty(c.Description) ? $"- {c.Name}" : $"- {c.Name}：{c.Description}");
        }

        sb.AppendLine();
        sb.AppendLine("要求：");
        sb.AppendLine("1. 只能从候选队伍中选择，队伍名必须与候选完全一致。");
        sb.AppendLine("2. 只输出队伍名本身，不要输出任何解释、标点或引号。");
        if (!string.IsNullOrWhiteSpace(extraPrompt))
        {
            sb.AppendLine("3. " + extraPrompt.Trim());
        }

        return sb.ToString();
    }

    /// <summary>
    /// 把 LLM 的回复匹配回候选队伍。先找完全相等的，再找回复里包含的候选名（先取最长名，
    /// 再剔除该名后确认没有同时提到其他候选，避免“不要雷国，用雷国队”或“队1/队10”被误判）。
    /// 匹配不到或同时提到多个候选时返回 null。
    /// </summary>
    public static PartyCandidate? MatchReply(string? reply, IReadOnlyList<PartyCandidate> candidates)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        var text = reply.Trim().Trim('"', '\'', '“', '”', '「', '」', '`', '。', '.', ' ');
        var exact = candidates.FirstOrDefault(c => c.Name == text);
        if (exact is not null)
        {
            return exact;
        }

        var longest = candidates
            .Where(c => reply.Contains(c.Name, StringComparison.Ordinal))
            .OrderByDescending(c => c.Name.Length)
            .FirstOrDefault();
        if (longest is null)
        {
            return null;
        }

        // 剔除最长命中后仍有其他候选名出现，说明回复同时提到了多个候选，无法判断真实意图，回退由调用方处理
        var remaining = reply.Replace(longest.Name, string.Empty, StringComparison.Ordinal);
        return candidates.Any(c => c != longest && remaining.Contains(c.Name, StringComparison.Ordinal)) ? null : longest;
    }

    private static async Task<PartyCandidate?> AskLlmAsync(
        AllConfig config, LlmPartySelectConfig selectConfig, IReadOnlyList<PartyCandidate> candidates,
        string taskDescription, ILogger logger, CancellationToken ct)
    {
        var llm = config.AutoComboBuildConfig;
        var provider = AutoComboLlmProvider.Normalize(llm.Provider);
        var modelName = string.IsNullOrWhiteSpace(selectConfig.ModelName) ? llm.ModelName : selectConfig.ModelName;
        if (string.IsNullOrWhiteSpace(modelName))
        {
            throw new InvalidOperationException("未配置 LLM 模型名（请在“自动连招”卡片或 LLM 选队配置里填写）");
        }

        var endpoint = AutoComboLlmEndpoint.Resolve(llm.PlanningLlmEndpoint, provider, out var isLoopback);
        if (string.IsNullOrWhiteSpace(llm.ApiKey) && AutoComboLlmEndpoint.RequiresApiKey(provider, isLoopback))
        {
            throw new InvalidOperationException("未配置 LLM 密钥");
        }

        // 发鱼站走网关重建提示词与工具，不适用于这里的纯文本问答
        if (provider == AutoComboLlmProvider.FishRelief)
        {
            throw new InvalidOperationException("发鱼站服务商不支持 LLM 选队，请改用 OpenAI 兼容端点或 Anthropic");
        }

        using var client = provider == AutoComboLlmProvider.Anthropic
            ? AutoComboBuildTask.CreateAnthropicChatClient(llm, endpoint, modelName)
            : AutoComboBuildTask.CreateOpenAiCompatibleChatClient(llm, endpoint!, modelName);

        var timeout = TimeSpan.FromSeconds(Math.Clamp(selectConfig.TimeoutSeconds, 5, 300));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, BuildSystemPrompt(candidates, selectConfig.ExtraPrompt)),
            new(ChatRole.User, $"任务：{taskDescription}\n请选择队伍。"),
        };

        try
        {
            var response = await client.GetResponseAsync(messages, new ChatOptions { Temperature = 0 }, timeoutCts.Token);
            logger.LogDebug("LLM 选队原始回复：{Text}", response.Text);
            return MatchReply(response.Text, candidates);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"LLM 在 {timeout.TotalSeconds:0} 秒内没有返回", e);
        }
    }
}
