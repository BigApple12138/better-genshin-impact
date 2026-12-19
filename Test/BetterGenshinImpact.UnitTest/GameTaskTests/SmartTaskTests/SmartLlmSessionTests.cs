using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.SmartTask;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 多轮长会话 LLM 客户端（<see cref="SmartLlmSession"/>）的纯逻辑测试：
/// 验证多轮历史累积、旧截图自动剥离、滑动窗口裁剪、系统事件注入与失败回滚。
/// </summary>
public sealed class SmartLlmSessionTests
{
    /// <summary>
    /// 记录每次请求收到的消息快照并返回预设回复的假客户端。
    /// </summary>
    private sealed class RecordingChatClient : IChatClient
    {
        private readonly Queue<Func<IEnumerable<ChatMessage>, CancellationToken, Task<ChatResponse>>> _handlers = new();

        public List<List<ChatMessage>> ReceivedBatches { get; } = [];

        public void EnqueueReply(string text)
            => _handlers.Enqueue((_, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, text))));

        public void EnqueueFailure(Exception ex)
            => _handlers.Enqueue((_, _) => Task.FromException<ChatResponse>(ex));

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            // 复制当时传入的消息列表，便于断言每轮历史内容与图片数量
            ReceivedBatches.Add(messages.ToList());
            if (_handlers.Count == 0)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tool\":\"wait\",\"args\":{},\"reason\":\"ok\"}")));
            }

            return _handlers.Dequeue()(messages, cancellationToken);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// 空日志实现。
    /// </summary>
    private sealed class NullLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
        }
    }

    [Fact]
    public async Task AskAsync_PreservesMultiTurnHistoryAndStripsOlderImages()
    {
        var client = new RecordingChatClient();
        client.EnqueueReply("{\"tool\":\"track_commission\",\"args\":{\"index\":0},\"reason\":\"turn1\"}");
        client.EnqueueReply("{\"tool\":\"teleport_near_objective\",\"args\":{},\"reason\":\"turn2\"}");
        using var session = new SmartLlmSession(client, "SYSTEM", new NullLogger());

        var img1 = new byte[] { 1, 2, 3 };
        var img2 = new byte[] { 4, 5, 6 };

        var r1 = await session.AskAsync("obs-1", img1, TimeSpan.FromSeconds(5), CancellationToken.None);
        var r2 = await session.AskAsync("obs-2", img2, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(r1.Error);
        Assert.Null(r2.Error);
        Assert.Equal(2, client.ReceivedBatches.Count);

        // 第 2 轮发送时应携带 System + User1(已剥离图片) + Assistant1 + User2(带最新图片)
        var secondBatch = client.ReceivedBatches[1];
        Assert.Equal(4, secondBatch.Count);
        Assert.Equal(ChatRole.System, secondBatch[0].Role);
        Assert.Equal(ChatRole.User, secondBatch[1].Role);
        Assert.Equal(ChatRole.Assistant, secondBatch[2].Role);
        Assert.Equal(ChatRole.User, secondBatch[3].Role);

        // 历史中只有最新一轮带图片，旧截图已自动剥离
        Assert.Empty(secondBatch[1].Contents.OfType<DataContent>());
        Assert.Single(secondBatch[3].Contents.OfType<DataContent>());
        Assert.Equal(1, session.ImageMessageCount);
        Assert.Equal(5, session.HistoryMessageCount);
    }

    [Fact]
    public async Task AskAsync_TrimsOldTurnsWhenExceedingWindowAndKeepsAlternation()
    {
        var client = new RecordingChatClient();
        client.EnqueueReply("{\"tool\":\"wait\",\"args\":{\"seconds\":1},\"reason\":\"r1\"}");
        client.EnqueueReply("{\"tool\":\"wait\",\"args\":{\"seconds\":1},\"reason\":\"r2\"}");
        client.EnqueueReply("{\"tool\":\"wait\",\"args\":{\"seconds\":1},\"reason\":\"r3\"}");
        using var session = new SmartLlmSession(client, "SYSTEM", new NullLogger(), maxHistoryTurns: 2);

        await session.AskAsync("obs-1", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await session.AskAsync("obs-2", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await session.AskAsync("obs-3", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        // 窗口上限 2 轮：最终保留 System + 2 轮 (4 条) = 5 条消息，且第 3 轮的 System 消息副本携带早期裁剪摘要，不污染 User 历史
        Assert.Equal(5, session.HistoryMessageCount);
        var thirdBatch = client.ReceivedBatches[2];
        Assert.Equal(4, thirdBatch.Count);
        Assert.Contains("早期轮次已压缩摘要", thirdBatch[0].Text);
        Assert.Contains("r1", thirdBatch[0].Text);
        Assert.DoesNotContain("早期轮次已压缩摘要", thirdBatch[3].Text);
    }

    [Fact]
    public async Task AskAsync_InjectsPendingSystemEventsAndRollsBackOnFailure()
    {
        var client = new RecordingChatClient();
        client.EnqueueFailure(new InvalidOperationException("network error"));
        client.EnqueueReply("{\"tool\":\"interact\",\"args\":{},\"reason\":\"recovered\"}");
        using var session = new SmartLlmSession(client, "SYSTEM", new NullLogger());

        session.RecordSystemEvent("第 1 步 read_commissions({}) => 成功 ok");

        // 第 1 次失败应回滚 User 消息并保留未送达的系统事件
        var failed = await session.AskAsync("obs-1", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.NotNull(failed.Error);
        Assert.Equal(1, session.HistoryMessageCount);

        // 第 2 次成功时仍应收到系统事件，且历史严格交替
        var ok = await session.AskAsync("obs-2", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Null(ok.Error);
        Assert.Equal(3, session.HistoryMessageCount);
        Assert.Contains("第 1 步 read_commissions({}) => 成功 ok", client.ReceivedBatches[1][1].Text);
    }

    [Fact]
    public async Task AskAsync_SemanticCompaction_SummarizesOldTurnsIntoWorkingMemory()
    {
        var client = new RecordingChatClient();
        client.EnqueueReply("{\"tool\":\"click_point\",\"args\":{\"x\":100,\"y\":200},\"reason\":\"t1\"}");
        client.EnqueueReply("{\"tool\":\"play_tcg_duel\",\"args\":{},\"reason\":\"t2\"}");
        // 第 3 轮触发语义压缩：先消耗压缩请求回复，再消耗第 3 轮正式决策回复
        client.EnqueueReply("目标：清理酒馆挑战。已完成：藏镜仕女。下一步：切换下一个 Boss。");
        client.EnqueueReply("{\"tool\":\"finish_task\",\"args\":{\"reason\":\"all_completed\"},\"reason\":\"t3\"}");

        using var session = new SmartLlmSession(
            client,
            "SYSTEM",
            new NullLogger(),
            maxHistoryTurns: 2,
            enableSemanticCompaction: true);

        await session.AskAsync("obs-1", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        await session.AskAsync("obs-2", null, TimeSpan.FromSeconds(5), CancellationToken.None);
        var r3 = await session.AskAsync("obs-3", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Null(r3.Error);
        Assert.Equal(1, session.CompactionCount);
        Assert.Contains("已完成：藏镜仕女", session.CompactedMemory);

        // 第 3 轮正式请求（索引 3，索引 2 为压缩请求）的 System 副本应携带结构化工作记忆
        var thirdDecisionBatch = client.ReceivedBatches[3];
        Assert.Contains("工作记忆（长会话自动语义压缩）", thirdDecisionBatch[0].Text);
        Assert.Contains("已完成：藏镜仕女", thirdDecisionBatch[0].Text);
    }
}
