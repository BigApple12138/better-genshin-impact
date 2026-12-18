using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoSkip.Assist;

/// <summary>
/// 自动剧情卡住或规则未命中时，把当前 OCR 到的对话选项文本交给 LLM 选一个的纯文本兜底客户端。
/// 服务商、地址与密钥复用“自动连招”的 LLM 配置，模型名可由自动剧情配置覆盖。
/// </summary>
internal static class LlmStoryAssistClient
{
    /// <summary>发给 LLM 的固定系统提示词，只要求输出 JSON，避免把游戏内文本当成指令。</summary>
    private const string BaseSystemPrompt =
        "你是《原神》自动剧情的选项选择助手，只负责在给定候选中选出一个选项。\n" +
        "规则：\n" +
        "1. 只能从用户给出的候选选项中选择一个，不要编造选项。\n" +
        "2. 只输出 JSON 对象：{\"option_index\": 序号, \"option_text\": \"选项原文\"}；无法判断时输出 {\"option_index\": -1, \"option_text\": \"\"}。\n" +
        "3. 不要输出解释、Markdown 代码块或任何额外文字。";

    /// <summary>发给 LLM 的请求快照，在截图线程构建，只含不可变数据，供后台任务安全读取。</summary>
    internal sealed record Request(
        string Provider,
        Uri? Endpoint,
        string ApiKey,
        string ModelName,
        string ExtraPrompt,
        string Reason,
        IReadOnlyList<string> Options);

    /// <summary>
    /// 校验自动剧情 LLM 辅助所需配置是否齐全；只读当前配置快照，不发起网络请求。
    /// </summary>
    /// <param name="config">配置根</param>
    /// <param name="assistConfig">自动剧情配置</param>
    /// <returns>配置可用时返回 null，否则返回给用户看的错误说明</returns>
    public static string? ValidateConfiguration(AllConfig config, AutoSkipConfig assistConfig)
    {
        try
        {
            ResolveClientParts(config, assistConfig, out _, out _, out _, out _);
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// 在截图线程把当前 LLM 配置和候选选项固化为请求快照；调用前应先通过 <see cref="ValidateConfiguration"/>。
    /// </summary>
    /// <param name="config">配置根</param>
    /// <param name="assistConfig">自动剧情配置</param>
    /// <param name="reason">触发这次请求的情景说明</param>
    /// <param name="options">当前 OCR 到的选项文本，按画面顺序排列</param>
    /// <returns>不可变请求快照</returns>
    public static Request CreateRequest(AllConfig config, AutoSkipConfig assistConfig, string reason,
        IReadOnlyList<string> options)
    {
        ResolveClientParts(config, assistConfig, out var provider, out var endpoint, out var apiKey, out var modelName);
        return new Request(provider, endpoint, apiKey, modelName, assistConfig.LlmAssistExtraPrompt?.Trim() ?? string.Empty,
            reason, options.ToArray());
    }

    /// <summary>
    /// 执行一次选选项请求；返回的选项文本必定来自传入的候选列表，无法匹配时返回 null。
    /// 取消或网络异常会向上抛出，由等待器统一收敛。
    /// </summary>
    /// <param name="request">请求快照</param>
    /// <param name="logger">日志</param>
    /// <param name="ct">超时与取消令牌</param>
    /// <returns>选中的选项原文；模型放弃或回复无法映射时为 null</returns>
    public static async Task<string?> ChooseOptionAsync(Request request, ILogger logger, CancellationToken ct)
    {
        // 仅用于构造 SDK 客户端的密钥载体，避免后台线程直接读取可被界面修改的配置对象
        var llm = new AutoComboBuildConfig
        {
            Provider = request.Provider,
            PlanningLlmEndpoint = request.Endpoint?.ToString() ?? string.Empty,
            ApiKey = request.ApiKey,
            ModelName = request.ModelName,
        };

        using var client = request.Provider == AutoComboLlmProvider.Anthropic
            ? AutoComboBuildTask.CreateAnthropicChatClient(llm, request.Endpoint, request.ModelName)
            : AutoComboBuildTask.CreateOpenAiCompatibleChatClient(llm, request.Endpoint!, request.ModelName);

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, BuildSystemPrompt(request.ExtraPrompt)),
            new(ChatRole.User, BuildUserPrompt(request.Reason, request.Options)),
        };

        var response = await client.GetResponseAsync(messages, new ChatOptions { Temperature = 0 }, ct)
            .ConfigureAwait(false);
        logger.LogDebug("自动剧情 LLM 辅助原始回复：{Reply}", response.Text);

        var chosen = ParseDecision(response.Text, request.Options);
        if (chosen is null)
        {
            logger.LogWarning("自动剧情 LLM 辅助：模型回复无法映射到候选选项，将回退原规则。回复：{Reply}",
                Truncate(response.Text, 200));
        }

        return chosen;
    }

    /// <summary>构造系统提示词；额外要求只追加在固定规则之后。</summary>
    /// <param name="extraPrompt">用户配置的额外要求，可为空</param>
    /// <returns>系统提示词</returns>
    internal static string BuildSystemPrompt(string extraPrompt)
    {
        if (string.IsNullOrWhiteSpace(extraPrompt))
        {
            return BaseSystemPrompt;
        }

        return BaseSystemPrompt + "\n额外要求：" + extraPrompt.Trim();
    }

    /// <summary>构造用户提示词：情景说明与编号候选选项列表。</summary>
    /// <param name="reason">触发原因（情景）</param>
    /// <param name="options">候选选项文本</param>
    /// <returns>用户提示词</returns>
    internal static string BuildUserPrompt(string reason, IReadOnlyList<string> options)
    {
        var sb = new StringBuilder();
        sb.Append("情景：").Append(reason).Append('\n');
        sb.Append("候选选项：\n");
        for (var i = 0; i < options.Count; i++)
        {
            sb.Append(i).Append(". ").Append(options[i]).Append('\n');
        }

        sb.Append("请从候选中选出一个最合适的选项，并按规定输出 JSON。");
        return sb.ToString();
    }

    /// <summary>
    /// 把模型回复解析为候选选项原文。容忍 Markdown 代码块与前言后语；
    /// 优先按 option_text 精确匹配候选，其次按 option_index 取候选，均无效时返回 null。
    /// </summary>
    /// <param name="reply">模型原始回复</param>
    /// <param name="options">候选选项文本</param>
    /// <returns>选中的候选选项原文；无法映射时为 null</returns>
    internal static string? ParseDecision(string? reply, IReadOnlyList<string> options)
    {
        if (string.IsNullOrWhiteSpace(reply) || options.Count == 0)
        {
            return null;
        }

        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(reply[start..(end + 1)], new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = document.RootElement;
            string? optionText = null;
            if (TryGetPropertyIgnoreCase(root, "option_text", out var textElement)
                && textElement.ValueKind == JsonValueKind.String)
            {
                optionText = CleanOptionText(textElement.GetString());
            }

            // 文本精确匹配最不容易受编号从 0/1 开始理解偏差影响
            if (!string.IsNullOrEmpty(optionText))
            {
                var matchedByText = options.FirstOrDefault(option =>
                    string.Equals(option.Trim(), optionText, StringComparison.Ordinal));
                if (matchedByText is not null)
                {
                    return matchedByText;
                }
            }

            if (TryGetPropertyIgnoreCase(root, "option_index", out var indexElement)
                && TryReadIndex(indexElement, out var index)
                && index >= 0 && index < options.Count)
            {
                return options[index];
            }
        }

        return null;
    }

    /// <summary>解析服务商、端点、密钥与模型名；配置不完整或服务商不支持时抛出带说明的异常。</summary>
    /// <param name="config">配置根</param>
    /// <param name="assistConfig">自动剧情配置</param>
    /// <param name="provider">归一化后的服务商</param>
    /// <param name="endpoint">解析后的服务地址；Anthropic 使用官方地址时为 null</param>
    /// <param name="apiKey">LLM 密钥</param>
    /// <param name="modelName">实际请求的模型名</param>
    private static void ResolveClientParts(AllConfig config, AutoSkipConfig assistConfig, out string provider,
        out Uri? endpoint, out string apiKey, out string modelName)
    {
        var llm = config.AutoComboBuildConfig;
        provider = AutoComboLlmProvider.Normalize(llm.Provider);
        if (provider == AutoComboLlmProvider.FishRelief)
        {
            throw new InvalidOperationException("发鱼站暂不支持自动剧情 LLM 辅助，请改用 OpenAI 兼容端点或 Anthropic");
        }

        modelName = string.IsNullOrWhiteSpace(assistConfig.LlmAssistModelName)
            ? llm.ModelName
            : assistConfig.LlmAssistModelName.Trim();
        if (string.IsNullOrWhiteSpace(modelName))
        {
            throw new InvalidOperationException("未配置 LLM 模型名（可在自动剧情设置或自动连招卡片中填写）");
        }

        endpoint = AutoComboLlmEndpoint.Resolve(llm.PlanningLlmEndpoint, provider, out var isLoopback);
        apiKey = llm.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey) && AutoComboLlmEndpoint.RequiresApiKey(provider, isLoopback))
        {
            throw new InvalidOperationException("未配置 LLM 密钥（请在自动连招卡片中填写）");
        }
    }

    /// <summary>忽略大小写查找 JSON 属性（兼容模型返回的驼峰与蛇形命名）。</summary>
    /// <param name="element">JSON 对象</param>
    /// <param name="name">属性名</param>
    /// <param name="value">找到的属性值</param>
    /// <returns>存在该属性时返回 true</returns>
    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name.Replace("_", string.Empty), name.Replace("_", string.Empty),
                    StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>读取选项序号；支持数字与数字字符串，其他形式视为无效。</summary>
    /// <param name="element">序号属性值</param>
    /// <param name="index">解析出的序号</param>
    /// <returns>成功解析时返回 true</returns>
    private static bool TryReadIndex(JsonElement element, out int index)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out index))
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.String
            && int.TryParse(element.GetString()?.Trim(), out index))
        {
            return true;
        }

        index = -1;
        return false;
    }

    /// <summary>去掉模型偶尔加上的引号与首尾空白。</summary>
    /// <param name="text">原始选项文本</param>
    /// <returns>清理后的文本</returns>
    private static string? CleanOptionText(string? text)
    {
        return text?.Trim().Trim('"', '\'', '“', '”', '「', '」', '`');
    }

    /// <summary>截断过长的日志文本。</summary>
    /// <param name="text">原始文本</param>
    /// <param name="maxLength">最大长度</param>
    /// <returns>截断后的文本</returns>
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text ?? string.Empty;
        }

        return text[..maxLength] + "…";
    }
}
