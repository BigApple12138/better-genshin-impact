using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托的多轮长会话 LLM 客户端：在单次任务生命周期内复用连接与对话历史，
/// 保证模型持续记住历史决策、参数与尝试轨迹；同时自动剥离旧轮次截图并按滑动窗口裁剪历史，
/// 防止多模态 Token 膨胀导致超时或超限。
/// </summary>
public sealed class SmartLlmSession : IDisposable
{
    /// <summary>
    /// 日志中原始回复的最大保留长度（容纳前置 thought 与 task_type，避免截断 tool/args）。
    /// </summary>
    private const int MaxLoggedReplyLength = 1000;

    /// <summary>
    /// 默认保留的最大历史对话轮数（每轮含 1 条 User 与 1 条 Assistant，共 2 条消息）。
    /// </summary>
    public const int DefaultMaxHistoryTurns = 16;

    /// <summary>
    /// 系统事件摘要最大保留条数，防止回退或校验频繁执行时刷爆提示词。
    /// </summary>
    private const int MaxPendingSystemEvents = 12;

    /// <summary>
    /// 复用的底层聊天客户端。
    /// </summary>
    private readonly IChatClient _client;

    /// <summary>
    /// 日志器。
    /// </summary>
    private readonly ILogger _logger;

    /// <summary>
    /// 语义压缩请求使用的最大工作记忆字符数，避免压缩摘要本身失控膨胀。
    /// </summary>
    private const int MaxCompactedMemoryLength = 1600;

    /// <summary>
    /// 允许保留的最大历史对话轮数。
    /// </summary>
    private readonly int _maxHistoryTurns;

    /// <summary>
    /// 是否在历史超限时调用 LLM 对早期对话做批量语义压缩（失败时自动降级为本地摘要裁剪）。
    /// </summary>
    private readonly bool _enableSemanticCompaction;

    /// <summary>
    /// 完整对话历史：索引 0 固定为 System 消息，其后严格保持 User/Assistant 交替。
    /// </summary>
    private readonly List<ChatMessage> _history;

    /// <summary>
    /// 两次 LLM 调用之间由系统自动执行的步骤（如确定性校验、回退策略），会在下一轮并入 User 消息。
    /// </summary>
    private readonly List<string> _pendingSystemEvents = [];

    /// <summary>
    /// 被滑动窗口裁剪掉的早期轮次摘要（未启用语义压缩或压缩降级时使用）。
    /// </summary>
    private readonly List<string> _archivedSummaries = [];

    /// <summary>
    /// 由 LLM 语义压缩生成的结构化工作记忆（目标、已完成进度、跳过/失败记录、当前计划）。
    /// </summary>
    private string _compactedMemory = string.Empty;

    /// <summary>
    /// 已成功执行语义压缩的次数（供诊断与单元测试使用）。
    /// </summary>
    private int _compactionCount;

    /// <summary>
    /// 是否已释放底层客户端。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 创建多轮长会话。
    /// </summary>
    /// <param name="client">底层多模态聊天客户端，生命周期由本会话托管。</param>
    /// <param name="systemPrompt">固定系统提示词。</param>
    /// <param name="logger">日志器。</param>
    /// <param name="maxHistoryTurns">最大保留历史对话轮数（至少 1 轮）。</param>
    /// <param name="enableSemanticCompaction">是否在超限时启用 LLM 批量语义压缩（默认 false 保持既有单测确定性）。</param>
    public SmartLlmSession(
        IChatClient client,
        string systemPrompt,
        ILogger logger,
        int maxHistoryTurns = DefaultMaxHistoryTurns,
        bool enableSemanticCompaction = false)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxHistoryTurns = Math.Max(1, maxHistoryTurns);
        _enableSemanticCompaction = enableSemanticCompaction;
        _history = [new ChatMessage(ChatRole.System, systemPrompt ?? string.Empty)];
    }

    /// <summary>
    /// 当前会话历史消息数（含 System 消息，供测试与诊断使用）。
    /// </summary>
    public int HistoryMessageCount => _history.Count;

    /// <summary>
    /// 当前会话历史中仍携带图片（<see cref="DataContent"/>）的消息数量（供测试与诊断使用）。
    /// </summary>
    public int ImageMessageCount => _history.Count(m => m.Contents.OfType<DataContent>().Any());

    /// <summary>
    /// 当前语义压缩后的工作记忆正文（未触发压缩时为空字符串）。
    /// </summary>
    public string CompactedMemory => _compactedMemory;

    /// <summary>
    /// 本会话已成功执行的语义压缩次数。
    /// </summary>
    public int CompactionCount => _compactionCount;

    /// <summary>
    /// 记录两次 LLM 调用之间由状态机自动执行的步骤（确定性校验或回退策略），
    /// 将在下一轮请求时作为前置上下文告知模型，避免上下文断层。
    /// </summary>
    /// <param name="summary">单行事件摘要。</param>
    public void RecordSystemEvent(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return;
        }

        _pendingSystemEvents.Add(summary.Trim());
        if (_pendingSystemEvents.Count > MaxPendingSystemEvents)
        {
            _pendingSystemEvents.RemoveRange(0, _pendingSystemEvents.Count - MaxPendingSystemEvents);
        }
    }

    /// <summary>
    /// 在当前长会话中发起下一轮多模态决策请求：
    /// 先剥离旧轮次截图并按窗口裁剪历史，再追加本轮 User 消息；请求成功则写入 Assistant 回复，
    /// 请求失败/超时则回滚本轮 User 消息，确保历史始终保持 User/Assistant 严格交替。
    /// </summary>
    /// <param name="userPrompt">本轮观察与状态提示词。</param>
    /// <param name="jpeg">可选的当前帧 JPEG 截图；仅本轮保留，下一轮自动剥离。</param>
    /// <param name="timeout">单次请求超时时间。</param>
    /// <param name="ct">用户取消令牌。</param>
    /// <returns>请求结果；用户取消时向上抛出 <see cref="OperationCanceledException"/>。</returns>
    public async Task<SmartLlmResult> AskAsync(
        string userPrompt,
        byte[]? jpeg,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        // 1. 先剥离历史消息中的旧截图，并在历史达到窗口上限时执行 LLM 批量语义压缩（或本地降级裁剪）
        StripImagesFromHistory();
        if (_enableSemanticCompaction)
        {
            await CompactHistoryIfNeededAsync(timeout, ct).ConfigureAwait(false);
        }
        else
        {
            TrimHistoryIfNeeded();
        }

        // 2. 合并待告知模型的系统步骤与早期裁剪摘要，构造本轮完整用户文本
        var bufferedEvents = _pendingSystemEvents.Count > 0
            ? new List<string>(_pendingSystemEvents)
            : null;
        var effectivePrompt = BuildEffectiveUserPrompt(userPrompt ?? string.Empty, bufferedEvents);

        // 3. 构造并追加本轮 User 消息（文本在前，最新截图在后）
        var content = new List<AIContent> { new TextContent(effectivePrompt) };
        if (jpeg is { Length: > 0 })
        {
            content.Add(new DataContent(jpeg, "image/jpeg"));
        }

        var userMessage = new ChatMessage(ChatRole.User, content);
        _history.Add(userMessage);
        _pendingSystemEvents.Clear();

        var requestTimeout = SmartLlmClient.ClampTimeout(timeout);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeoutCts.CancelAfter(requestTimeout);
            // 仅在本次发送列表的 System 消息副本上动态附加早期裁剪摘要，不污染持久化历史
            var requestMessages = BuildRequestMessages();
            var response = await _client.GetResponseAsync(
                requestMessages,
                new ChatOptions { Temperature = 0 },
                timeoutCts.Token).ConfigureAwait(false);
            var reasoning = ExtractReasoningText(response);
            if (!string.IsNullOrWhiteSpace(reasoning))
            {
                _logger.LogDebug("智能每日委托 LLM 原生思考摘要：{Reasoning}", Truncate(reasoning, 400));
            }

            var reply = response.Text ?? string.Empty;
            _logger.LogDebug("智能每日委托 LLM 长会话回复（历史 {Count} 条）：{Reply}",
                _history.Count, Truncate(reply, MaxLoggedReplyLength));

            // 4. 回复非空则落入历史；空回复时回滚本轮 User 消息，避免破坏交替结构
            if (string.IsNullOrWhiteSpace(reply))
            {
                RollbackLastUserMessage(userMessage, bufferedEvents);
                return new SmartLlmResult(null, "LLM 返回空回复。");
            }

            _history.Add(new ChatMessage(ChatRole.Assistant, reply));
            return new SmartLlmResult(reply, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            RollbackLastUserMessage(userMessage, bufferedEvents);
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            RollbackLastUserMessage(userMessage, bufferedEvents);
            return new SmartLlmResult(null, $"LLM 在 {requestTimeout.TotalSeconds:0} 秒内没有返回，请求超时。");
        }
        catch (Exception e)
        {
            RollbackLastUserMessage(userMessage, bufferedEvents);
            _logger.LogWarning(e, "智能每日委托 LLM 长会话请求失败");
            return new SmartLlmResult(null, $"LLM 请求失败：{e.Message}");
        }
    }

    /// <summary>
    /// 释放底层聊天客户端。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client.Dispose();
    }

    /// <summary>
    /// 拼接期间系统自动执行事件与本轮观察文本（不含早期裁剪摘要，避免写入持久化历史导致重复叠加）。
    /// </summary>
    private static string BuildEffectiveUserPrompt(string userPrompt, List<string>? systemEvents)
    {
        if (systemEvents == null || systemEvents.Count == 0)
        {
            return userPrompt;
        }

        var sb = new StringBuilder();
        sb.Append("【上一轮之后系统自动执行的步骤】\n");
        foreach (var ev in systemEvents)
        {
            sb.Append("- ").Append(ev).Append('\n');
        }
        sb.Append('\n');
        sb.Append(userPrompt);
        return sb.ToString();
    }

    /// <summary>
    /// 构造本次发往模型的消息列表：若有语义压缩工作记忆或早期摘要，动态附加到 System 消息副本中，避免污染持久化历史。
    /// </summary>
    private IReadOnlyList<ChatMessage> BuildRequestMessages()
    {
        if (string.IsNullOrWhiteSpace(_compactedMemory) && _archivedSummaries.Count == 0)
        {
            return _history;
        }

        var sb = new StringBuilder(_history[0].Text ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(_compactedMemory))
        {
            sb.Append("\n\n【工作记忆（长会话自动语义压缩）】\n");
            sb.AppendLine(_compactedMemory);
        }

        if (_archivedSummaries.Count > 0)
        {
            sb.Append("\n\n【早期轮次已压缩摘要】\n");
            foreach (var item in _archivedSummaries)
            {
                sb.Append("- ").Append(item).Append('\n');
            }
        }

        var messages = new List<ChatMessage>(_history.Count)
        {
            new(ChatRole.System, sb.ToString())
        };
        for (var i = 1; i < _history.Count; i++)
        {
            messages.Add(_history[i]);
        }

        return messages;
    }

    /// <summary>
    /// 当历史轮次达到窗口上限时，批量将最早的一半对话交给 LLM 做结构化语义压缩，
    /// 合并进工作记忆后移除旧消息；压缩异常或超时时自动降级到本地裁剪，绝不中断主任务。
    /// </summary>
    private async Task CompactHistoryIfNeededAsync(TimeSpan timeout, CancellationToken ct)
    {
        var completedTurns = (_history.Count - 1) / 2;
        if (completedTurns < _maxHistoryTurns)
        {
            return;
        }

        var turnsToCompact = Math.Max(1, completedTurns / 2);
        var messagesToCompact = turnsToCompact * 2;
        if (_history.Count < 1 + messagesToCompact)
        {
            return;
        }

        var transcript = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(_compactedMemory))
        {
            transcript.AppendLine("【已有工作记忆】");
            transcript.AppendLine(_compactedMemory);
            transcript.AppendLine();
        }

        if (_archivedSummaries.Count > 0)
        {
            transcript.AppendLine("【早期降级摘要】");
            foreach (var item in _archivedSummaries)
            {
                transcript.Append("- ").AppendLine(item);
            }

            transcript.AppendLine();
        }

        transcript.AppendLine("【待压缩的早期操作记录】");
        for (var i = 1; i <= messagesToCompact; i += 2)
        {
            var turnIndex = (i + 1) / 2;
            var userText = Truncate((_history[i].Text ?? string.Empty).Replace('\n', ' ').Trim(), 260);
            var assistantText = Truncate((_history[i + 1].Text ?? string.Empty).Replace('\n', ' ').Trim(), 200);
            transcript.Append("Turn ").Append(turnIndex).Append(" 状态：").AppendLine(userText);
            transcript.Append("Turn ").Append(turnIndex).Append(" 决策：").AppendLine(assistantText);
        }

        var compactMessages = new List<ChatMessage>
        {
            new(ChatRole.System,
                "你是长会话上下文压缩器。请将「已有工作记忆」与「待压缩的早期操作记录」合并为一份简洁精准的中文工作记忆（不超过 350 字），保留：1.总目标；2.已完成事项；3.失败或跳过的事项及原因；4.当前状态与下一步计划。不要输出 JSON 或寒暄。"),
            new(ChatRole.User, transcript.ToString()),
        };

        var compactTimeout = SmartLlmClient.ClampTimeout(timeout);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            timeoutCts.CancelAfter(compactTimeout);
            var response = await _client.GetResponseAsync(
                compactMessages,
                new ChatOptions { Temperature = 0 },
                timeoutCts.Token).ConfigureAwait(false);
            var summary = (response.Text ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(summary))
            {
                _compactedMemory = Truncate(summary, MaxCompactedMemoryLength);
                _archivedSummaries.Clear();
                _compactionCount++;
                _history.RemoveRange(1, messagesToCompact);
                _logger.LogInformation("长会话语义压缩完成（第 {Count} 次，压缩 {Turns} 轮，剩余历史 {Remain} 条）",
                    _compactionCount, turnsToCompact, _history.Count);
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "长会话语义压缩失败，降级为本地滑动窗口裁剪");
        }

        TrimHistoryIfNeeded();
    }

    /// <summary>
    /// 剥离历史消息中的旧截图，只保留文本内容，避免多轮图片叠加撑爆上下文或拖慢响应。
    /// </summary>
    private void StripImagesFromHistory()
    {
        for (var i = 1; i < _history.Count; i++)
        {
            var msg = _history[i];
            if (!msg.Contents.OfType<DataContent>().Any())
            {
                continue;
            }

            var textOnly = msg.Contents.OfType<TextContent>().Cast<AIContent>().ToList();
            if (textOnly.Count == 0)
            {
                textOnly.Add(new TextContent("（历史截图已省略）"));
            }

            _history[i] = new ChatMessage(msg.Role, textOnly);
        }
    }

    /// <summary>
    /// 当历史轮数达到上限时，成对移除最早的 User/Assistant 消息，并将其决策简要归档，
    /// 保证索引 0 为 System 且后续严格保持 User/Assistant 交替。
    /// </summary>
    private void TrimHistoryIfNeeded()
    {
        // 即将追加新的一轮，所以保留最多 (_maxHistoryTurns - 1) 轮旧对话
        var maxOldMessages = Math.Max(0, (_maxHistoryTurns - 1) * 2);
        while (_history.Count - 1 > maxOldMessages && _history.Count >= 3)
        {
            var droppedAssistant = _history[2].Text;
            if (!string.IsNullOrWhiteSpace(droppedAssistant))
            {
                _archivedSummaries.Add(Truncate(droppedAssistant.Replace('\n', ' ').Trim(), 120));
                if (_archivedSummaries.Count > 10)
                {
                    _archivedSummaries.RemoveAt(0);
                }
            }

            // 成对移除最早的一轮 (User, Assistant)
            _history.RemoveRange(1, 2);
        }
    }

    /// <summary>
    /// 请求失败、超时或取消时回滚本轮追加的 User 消息，并恢复尚未送达的系统事件。
    /// </summary>
    private void RollbackLastUserMessage(ChatMessage userMessage, List<string>? bufferedEvents)
    {
        if (_history.Count > 1 && ReferenceEquals(_history[^1], userMessage))
        {
            _history.RemoveAt(_history.Count - 1);
        }

        if (bufferedEvents is { Count: > 0 })
        {
            _pendingSystemEvents.InsertRange(0, bufferedEvents);
            if (_pendingSystemEvents.Count > MaxPendingSystemEvents)
            {
                _pendingSystemEvents.RemoveRange(0, _pendingSystemEvents.Count - MaxPendingSystemEvents);
            }
        }
    }

    /// <summary>
    /// 提取模型原生推理/思考内容（<see cref="TextReasoningContent"/>），供日志复盘使用。
    /// </summary>
    internal static string ExtractReasoningText(ChatResponse? response)
    {
        if (response?.Messages == null)
        {
            return string.Empty;
        }

        var parts = response.Messages
            .SelectMany(m => m.Contents)
            .OfType<TextReasoningContent>()
            .Select(r => r.Text?.Trim())
            .Where(t => !string.IsNullOrEmpty(t));
        return string.Join("\n", parts);
    }

    /// <summary>
    /// 截断过长文本。
    /// </summary>
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
        {
            return text ?? string.Empty;
        }

        return text[..maxLength] + "…";
    }
}
