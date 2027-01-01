using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Llm;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.CharacterDevelopment.BuildPlan;

/// <summary>
/// 一次角色培养方案生成的结果：成功时包含解析后的方案，失败时包含面向用户的错误说明。
/// </summary>
/// <param name="Plan">生成的培养方案；失败时为 null。</param>
/// <param name="Error">失败原因；成功时为 null。</param>
/// <param name="RawReply">模型原始回复，仅用于日志排查。</param>
public sealed record CharacterBuildPlannerResult(CharacterBuildPlan? Plan, string? Error, string? RawReply);

/// <summary>
/// 调用 LLM 生成角色培养方案的客户端：服务商、地址与密钥复用“自动连招”的 LLM 配置，
/// 请求前后分别做配置校验与本地白名单解析，任何失败都返回错误说明而不抛出。
/// </summary>
public static class LlmCharacterBuildPlanner
{
    /// <summary>单次请求的默认超时时间。</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    /// 校验生成方案所需配置是否齐全；只读配置，不发起网络请求。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="modelNameOverride">可选的模型覆盖；留空使用自动连招配置里的模型。</param>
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
    /// 请求 LLM 生成角色培养方案并解析为本地模型。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="modelNameOverride">可选的模型覆盖；留空使用自动连招配置里的模型。</param>
    /// <param name="userRequest">玩家填写的角色名与培养目标。</param>
    /// <param name="referenceText">可选的参考资料文本。</param>
    /// <param name="catalog">合法目标目录。</param>
    /// <param name="logger">日志。</param>
    /// <param name="timeout">可选超时覆盖，默认 90 秒。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>生成结果。</returns>
    public static async Task<CharacterBuildPlannerResult> GenerateAsync(AllConfig config, string? modelNameOverride,
        string userRequest, string? referenceText, CharacterBuildPlanCatalog catalog, ILogger logger,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var configError = ValidateConfiguration(config, modelNameOverride);
        if (configError != null)
        {
            return new CharacterBuildPlannerResult(null, configError, null);
        }

        var connection = ResolveConnection(config, modelNameOverride);

        var requestTimeout = timeout ?? DefaultTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(requestTimeout);
        try
        {
            using var client = connection.CreateClient();

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, CharacterBuildPlanPrompt.SystemPrompt),
                new(ChatRole.User, CharacterBuildPlanPrompt.BuildUserPrompt(userRequest, referenceText, catalog)),
            };
            var response = await client.GetResponseAsync(messages, new ChatOptions { Temperature = 0 },
                timeoutCts.Token).ConfigureAwait(false);
            var reply = response.Text;
            logger.LogDebug("角色培养方案 LLM 原始回复：{Reply}", reply);

            var plan = CharacterBuildPlanParser.Parse(reply, catalog, out var parseError);
            return plan is null
                ? new CharacterBuildPlannerResult(null, parseError ?? "模型回复无法解析为培养方案。", reply)
                : new CharacterBuildPlannerResult(plan, null, reply);
        }
        catch (OperationCanceledException e) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException e) when (timeoutCts.IsCancellationRequested)
        {
            return new CharacterBuildPlannerResult(null,
                $"LLM 在 {requestTimeout.TotalSeconds:0} 秒内没有返回方案，请稍后重试。", null);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "角色培养方案 LLM 请求失败");
            return new CharacterBuildPlannerResult(null, $"LLM 请求失败：{e.Message}", null);
        }
    }

    /// <summary>解析统一 LLM 连接并校验；配置不完整或服务商不支持时抛出带说明的异常。</summary>
    private static LlmConnection ResolveConnection(AllConfig config, string? modelNameOverride)
    {
        var connection = AutoComboBuildTask.TryResolveConnection(config, modelNameOverride, allowsFishRelief: false)
            ?? throw new InvalidOperationException("未配置 LLM 模型或服务地址（请在统一模型管理或自动连招卡片中配置）");
        if (connection.Api == LlmApi.FishRelief)
        {
            throw new InvalidOperationException("发鱼站暂不支持生成角色培养方案，请改用 OpenAI 兼容端点或 Anthropic");
        }

        if (string.IsNullOrWhiteSpace(connection.Model))
        {
            throw new InvalidOperationException("未配置 LLM 模型名（请在统一模型管理中填写）");
        }

        _ = connection.ResolveEndpoint();
        return connection;
    }
}
