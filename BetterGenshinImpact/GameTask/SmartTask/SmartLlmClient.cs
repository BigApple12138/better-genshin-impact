using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Llm;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 双模型路由层级：强规划/纠偏模型 vs 快视觉执行模型。
/// </summary>
public enum SmartModelTier
{
    /// <summary>
    /// 强模型：用于首步规划、卡滞/死循环纠偏、人工接管恢复与终局校验。
    /// </summary>
    Planner,

    /// <summary>
    /// 快视觉模型：用于常规界面点击与状态确认步骤，降低延迟与 Token 成本。
    /// </summary>
    FastExecutor
}

/// <summary>
/// 一次智能委托 LLM 决策请求的结果：成功时包含模型原始回复，失败时包含面向用户的错误说明。
/// </summary>
/// <param name="Reply">模型原始回复文本；失败时为 null。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
public sealed record SmartLlmResult(string? Reply, string? Error);

/// <summary>
/// 智能每日委托的 LLM 决策客户端：服务商、地址与密钥复用“自动连招”的 LLM 配置，
/// 模型名可由智能委托配置覆盖，支持附带一张 JPEG 截图的多模态请求。
/// 配置错误、超时与其他异常都返回 <see cref="SmartLlmResult.Error"/> 而不抛出，仅用户取消向上抛出。
/// </summary>
public static class SmartLlmClient
{
    /// <summary>
    /// 日志中原始回复的最大保留长度。
    /// </summary>
    private const int MaxLoggedReplyLength = 500;

    /// <summary>
    /// 单次请求允许的最短超时时间（低于此值按此值处理，避免立即超时）。
    /// </summary>
    private static readonly TimeSpan MinRequestTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 单次请求允许的最长超时时间（防止异常大值让 CancelAfter 溢出或长期挂起）。
    /// </summary>
    private static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromSeconds(600);

    /// <summary>
    /// 校验决策请求所需配置是否齐全；只读配置，不发起网络请求。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="modelNameOverride">可选的模型覆盖（通常取智能委托配置的模型名）；留空使用自动连招配置里的模型。</param>
    /// <returns>可用时返回 null，否则返回给用户看的错误说明。</returns>
    public static string? ValidateConfiguration(AllConfig config, string? modelNameOverride)
    {
        try
        {
            _ = ResolveConnection(config, modelNameOverride);
            return null;
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// 创建一个绑定单次任务生命周期的多轮长会话客户端；配置不完整时抛出异常（调用方应先用 <see cref="ValidateConfiguration"/> 校验）。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="modelNameOverride">可选的模型覆盖（通常取智能委托配置的模型名）；留空使用自动连招配置里的模型。</param>
    /// <param name="systemPrompt">固定系统提示词。</param>
    /// <param name="logger">日志。</param>
    /// <param name="maxHistoryTurns">最大保留历史对话轮数。</param>
    /// <param name="enableSemanticCompaction">是否在历史超限时启用 LLM 批量语义压缩。</param>
    /// <returns>可复用的多轮长会话实例。</returns>
    public static SmartLlmSession CreateSession(
        AllConfig config,
        string? modelNameOverride,
        string systemPrompt,
        ILogger logger,
        int maxHistoryTurns = SmartLlmSession.DefaultMaxHistoryTurns,
        bool enableSemanticCompaction = false)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var connection = ResolveConnection(config, modelNameOverride);
        var client = connection.CreateClient();

        return new SmartLlmSession(client, systemPrompt, logger, maxHistoryTurns, enableSemanticCompaction);
    }

    /// <summary>
    /// 发起一次 LLM 决策请求：系统提示词 + 用户提示词，可选附带一张 JPEG 截图。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="modelNameOverride">可选的模型覆盖；留空使用自动连招配置里的模型。</param>
    /// <param name="systemPrompt">固定的系统提示词。</param>
    /// <param name="userPrompt">包含观察 JSON 的用户提示词。</param>
    /// <param name="jpeg">可选的压缩截图 JPEG 字节；为空或长度为 0 时不附带图片。</param>
    /// <param name="timeout">单次请求超时时间。</param>
    /// <param name="logger">日志。</param>
    /// <param name="ct">用户取消令牌。</param>
    /// <returns>请求结果；用户取消时抛出 <see cref="OperationCanceledException"/>。</returns>
    public static async Task<SmartLlmResult> AskAsync(
        AllConfig config,
        string? modelNameOverride,
        string systemPrompt,
        string userPrompt,
        byte[]? jpeg,
        TimeSpan timeout,
        ILogger logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(logger);

        // 1. 解析并校验配置；配置不完整时直接返回错误，不发起网络请求
        LlmConnection connection;
        try
        {
            connection = ResolveConnection(config, modelNameOverride);
        }
        catch (Exception e)
        {
            return new SmartLlmResult(null, e.Message);
        }

        // 2. 链接用户取消令牌并附加超时，用于区分“用户取消”与“请求超时”
        // 超时先钳制到 1~600 秒：负数/零按 1 秒处理，超大值按 600 秒处理，避免 CancelAfter 抛出参数异常
        var requestTimeout = ClampTimeout(timeout);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // CancelAfter 放在 try 内且入参已钳制，确保除用户取消外不会向上抛出异常
            timeoutCts.CancelAfter(requestTimeout);
            using var client = connection.CreateClient();

            // 用户消息先放文本提示词，有截图时再追加图片内容（多模态）
            var content = new List<AIContent> { new TextContent(userPrompt) };
            if (jpeg is { Length: > 0 })
            {
                content.Add(new DataContent(jpeg, "image/jpeg"));
            }

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, systemPrompt),
                new(ChatRole.User, content),
            };

            var response = await client.GetResponseAsync(messages, new ChatOptions { Temperature = 0 },
                timeoutCts.Token).ConfigureAwait(false);
            var reply = response.Text;
            logger.LogDebug("智能每日委托 LLM 原始回复：{Reply}", Truncate(reply, MaxLoggedReplyLength));
            return new SmartLlmResult(reply, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 用户主动取消：向上抛出，由任务循环终止运行
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            // 超时取消：返回错误，交由状态机走确定性回退
            return new SmartLlmResult(null, $"LLM 在 {requestTimeout.TotalSeconds:0} 秒内没有返回，请求超时。");
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "智能每日委托 LLM 请求失败");
            return new SmartLlmResult(null, $"LLM 请求失败：{e.Message}");
        }
    }

    /// <summary>
    /// 把请求超时钳制到允许范围 [1 秒, 600 秒]。
    /// </summary>
    /// <param name="timeout">原始超时时间。</param>
    /// <returns>钳制后的超时时间。</returns>
    internal static TimeSpan ClampTimeout(TimeSpan timeout)
    {
        if (timeout < MinRequestTimeout)
        {
            return MinRequestTimeout;
        }

        return timeout > MaxRequestTimeout ? MaxRequestTimeout : timeout;
    }

    /// <summary>
    /// 按双模型路由层级解析应使用的模型名：未启用双模型路由或快模型留空时回退到主规划模型。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="tier">期望的模型层级。</param>
    /// <param name="explicitOverride">调用方显式指定的模型覆盖（非空时优先）。</param>
    /// <returns>实际应请求的模型名（可能为空，由后续校验兜底）。</returns>
    public static string ResolveModelName(AllConfig config, SmartModelTier tier, string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return explicitOverride.Trim();
        }

        var smart = config.SmartTaskConfig;
        if (tier == SmartModelTier.FastExecutor && smart.EnableDualModelRouting)
        {
            if (smart.FastVisionModel != null)
            {
                var fastUnified = config.LlmConfig.Find(smart.FastVisionModel, allowsFishRelief: false);
                if (fastUnified != null && fastUnified.Reference == smart.FastVisionModel)
                {
                    return fastUnified.Model.Name;
                }
            }

            if (!string.IsNullOrWhiteSpace(smart.FastVisionModelName))
            {
                return smart.FastVisionModelName.Trim();
            }
        }

        if (smart.SelectedModel != null)
        {
            var unified = config.LlmConfig.Find(smart.SelectedModel, allowsFishRelief: false);
            if (unified != null && unified.Reference == smart.SelectedModel)
            {
                return unified.Model.Name;
            }
        }

        if (!string.IsNullOrWhiteSpace(smart.ModelName))
        {
            return smart.ModelName.Trim();
        }

        return config.LlmConfig.Find(config.AutoComboBuildConfig.SelectedModel, allowsFishRelief: false)?.Model.Name?.Trim()
               ?? string.Empty;
    }

    /// <summary>
    /// 供单元测试校验连接与跨供应商路由解析结果（不发起网络请求）。
    /// </summary>
    internal static LlmConnection ResolveConnectionForTest(AllConfig config, string? modelNameOverride = null)
        => ResolveConnection(config, modelNameOverride);

    /// <summary>
    /// 解析统一 LLM 连接：跨供应商快模型命中 <see cref="SmartTaskConfig.FastVisionModel"/> 时直走快模型供应商，
    /// 其次使用 <see cref="SmartTaskConfig.SelectedModel"/>，再兼容旧的 <see cref="AllConfig.SmartTaskConfig"/> 字段，最后回退至自动连招所选统一模型。
    /// </summary>
    private static LlmConnection ResolveConnection(AllConfig config, string? modelNameOverride)
    {
        var smart = config.SmartTaskConfig;
        var modelName = ResolveModelName(config, SmartModelTier.Planner, modelNameOverride);

        LlmConnection? connection = null;
        if (smart.EnableDualModelRouting && smart.FastVisionModel != null && !string.IsNullOrWhiteSpace(modelNameOverride))
        {
            var fastUnified = config.LlmConfig.Find(smart.FastVisionModel, allowsFishRelief: false);
            if (fastUnified != null
                && fastUnified.Reference == smart.FastVisionModel
                && string.Equals(fastUnified.Model.Name, modelNameOverride.Trim(), StringComparison.Ordinal))
            {
                connection = fastUnified.Connect();
            }
        }

        if (connection == null && smart.SelectedModel != null)
        {
            var unified = config.LlmConfig.Find(smart.SelectedModel, allowsFishRelief: false);
            if (unified != null && unified.Reference == smart.SelectedModel)
            {
                var conn = unified.Connect();
                connection = !string.IsNullOrWhiteSpace(modelNameOverride)
                    ? conn with { Model = modelNameOverride.Trim() }
                    : conn;
            }
        }

        connection ??= AutoComboBuildTask.TryResolveConnection(
            config,
            modelNameOverride: string.IsNullOrWhiteSpace(modelName) ? null : modelName,
            allowsFishRelief: false,
            preferSmartConfig: true);

        if (connection == null)
        {
            throw new InvalidOperationException("未配置 LLM 模型名或服务地址（请在 AI 助手或独立任务模型管理中配置）");
        }

        if (connection.Api == LlmApi.FishRelief)
        {
            throw new InvalidOperationException("发鱼站暂不支持智能 Agent，请改用 OpenAI 兼容端点或 Anthropic");
        }

        if (string.IsNullOrWhiteSpace(connection.Model))
        {
            throw new InvalidOperationException("未配置 LLM 模型名（请在 AI 助手或统一模型管理中填写）");
        }

        _ = connection.ResolveEndpoint();
        return connection;
    }

    /// <summary>
    /// 截断过长的日志文本，避免 Debug 日志被完整原始回复撑大。
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <param name="maxLength">最大保留长度。</param>
    /// <returns>截断后的文本。</returns>
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text ?? string.Empty;
        }

        return text[..maxLength] + "…";
    }
}
