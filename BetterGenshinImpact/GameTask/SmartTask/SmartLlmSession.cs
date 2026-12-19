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
    /// 日志中原始回复的最大保留长度。
    /// </summary>
    private const int MaxLoggedReplyLength = 500;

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
    /// 允许保留的最大历史对话轮数。
    /// </summary>
    private readonly int _maxHistoryTurns;

    /// <summary>
    /// 完整对话历史：索引 0 固定为 System 消息，其后严格保持 User/Assistant 交替。
    /// </summary>
    private readonly List<ChatMessage> _history;

    /// <summary>
    /// 两次 LLM 调用之间由系统自动执行的步骤（如确定性校验、回退策略），会在下一轮并入 User 消息。
    /// </summary>
    private readonly List<string> _pendingSystemEvents = [];

    /// <summary>
    /// 被滑动窗口裁剪掉的早期轮次摘要，挂在对话前部避免丢失已完成的里程碑。
    /// </summary>
    private readonly List<string> _archivedSummaries = [];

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
    public SmartLlmSession(
        IChatClient client,
        string systemPrompt,
        ILogger logger,
        int maxHistoryTurns = DefaultMaxHistoryTurns)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _maxHistoryTurns = Math.Max(1, maxHistoryTurns);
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

        // 1. 先剥离历史消息中的旧截图，并按滑动窗口裁剪超长历史（保持 System + 严格交替的 User/Assistant），
        //    确保本轮请求就能看到刚归档的早期摘要
        StripImagesFromHistory();
        TrimHistoryIfNeeded();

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
    /// 构造本次发往模型的消息列表：若有被裁剪的早期摘要，动态附加到 System 消息副本中，避免污染持久化历史。
    /// </summary>
    private IReadOnlyList<ChatMessage> BuildRequestMessages()
    {
        if (_archivedSummaries.Count == 0)
        {
            return _history;
        }

        var sb = new StringBuilder(_history[0].Text ?? string.Empty);
        sb.Append("\n\n【早期轮次已压缩摘要】\n");
        foreach (var item in _archivedSummaries)
        {
            sb.Append("- ").Append(item).Append('\n');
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
