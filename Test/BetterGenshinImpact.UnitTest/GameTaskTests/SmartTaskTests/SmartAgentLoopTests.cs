using BetterGenshinImpact.GameTask.SmartTask;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能每日委托状态机循环的纯逻辑测试：假观察、假决策与假执行，不访问游戏、网络与真实时间。
/// </summary>
public sealed class SmartAgentLoopTests
{
    /// <summary>
    /// 默认测试预算：12 次 LLM、20 分钟、非试运行。
    /// </summary>
    private static readonly SmartAgentLimits DefaultLimits = new(12, 20, 20, false);

    /// <summary>
    /// 构造测试用观察快照。
    /// </summary>
    private static GameObservation MakeObservation(
        SmartUiState ui = SmartUiState.MainUi,
        CommissionList? commissions = null,
        TrackerObservation? tracker = null,
        bool prompt = false)
    {
        return new GameObservation
        {
            UiState = ui,
            Commissions = commissions,
            Tracker = tracker,
            InteractionPromptVisible = prompt
        };
    }

    /// <summary>
    /// 构造已识别的委托页结果。
    /// </summary>
    private static CommissionList MakeCommissions(int done, int total = 4)
        => new(true, done, total, [], "");

    /// <summary>
    /// 构造决策。
    /// </summary>
    private static SmartDecision MakeDecision(string tool, JObject? args = null, string reason = "测试理由")
        => new(tool, args ?? new JObject(), reason);

    /// <summary>
    /// 构造成功工具结果。
    /// </summary>
    private static SmartToolResult Ok(string code = "ok", string message = "完成")
        => new(true, code, message);

    [Fact]
    public async Task RunAsync_HappyPath_CompletesFourCommissions()
    {
        // 假状态：首次读取与 track 后的校验读取均为 0/4；auto_dialogue 结束后的校验读取变为 4/4
        var readCount = 0;
        var currentCommissions = MakeCommissions(0);
        var tracker = new TrackerObservation("跟随目标", 20, 0.5, 0.4);
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var requests = new List<SmartObservationRequest>();
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("track_commission", new JObject { ["index"] = 0 }),
            MakeDecision("walk_toward_objective", new JObject { ["seconds"] = 8 }),
            MakeDecision("interact"),
            MakeDecision("auto_dialogue", new JObject { ["seconds"] = 30 })
        ]);
        const string rawReply = "{\"tool\":\"planned\",\"args\":{},\"reason\":\"测试\"}";
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            request =>
            {
                requests.Add(request);
                return MakeObservation(commissions: currentCommissions, tracker: tracker);
            },
            _ =>
            {
                var decision = decisions.Dequeue();
                return Task.FromResult<(SmartDecision?, string?)>((decision, rawReply));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                    // 第 1 次（初始）为 0/4，第 2 次（auto_dialogue 结束后的校验）为 4/4；track_commission 后不再强制校验
                    currentCommissions = readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0);
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(result.Partial);
        Assert.False(result.TimedOut);
        Assert.Equal(4, result.DoneCount);
        Assert.Equal(6, result.Steps);
        Assert.Equal(4, result.LlmCalls);
        Assert.Null(result.LogDirectory);
        Assert.Contains("4/4", result.Message);
        Assert.Equal(
        [
            "read_commissions",
            "track_commission",
            "walk_toward_objective",
            "interact",
            "auto_dialogue",
            "read_commissions"
        ], executed);
        Assert.Equal(6, requests.Count);
        Assert.Equal(1, requests[0].Steps);
        Assert.Equal(0, requests[0].LlmCalls);
        Assert.Equal("ok", requests[0].LastToolResult?.Code);

        // 每一步都记日志，校验读取带 [校验] 标记，LLM 步带原始回复
        Assert.Equal(6, logs.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6], logs.Select(entry => entry.Step).ToList());
        Assert.Null(logs[0].LlmReply);
        Assert.Contains("read_commissions", logs[0].Decision);
        Assert.Equal(rawReply, logs[1].LlmReply);
        Assert.Contains("track_commission", logs[1].Decision);
        Assert.Contains("read_commissions", logs[5].Decision);
        Assert.Contains("[校验]", logs[5].Decision);
        Assert.Contains("ok", logs[5].ToolResult);
        Assert.All(logs, entry => Assert.True(entry.ElapsedSeconds >= 0));
    }

    [Fact]
    public async Task RunAsync_NullDecision_FallsBackToReadCommissionsOnMainUi()
    {
        var readCount = 0;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0)),
            _ =>
            {
                decideCalls++;
                return Task.FromResult<(SmartDecision?, string?)>((null, "无效回复"));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(4, result.DoneCount);
        Assert.Equal(2, result.Steps);
        Assert.Equal(1, result.LlmCalls);
        Assert.Equal(1, decideCalls);
        Assert.Equal(["read_commissions", "read_commissions"], executed);
        Assert.Equal(2, logs.Count);
        Assert.Equal("无效回复", logs[1].LlmReply);
        Assert.Contains("read_commissions", logs[1].Decision);
        Assert.Contains("[回退]", logs[1].Decision);
    }

    [Fact]
    public async Task RunAsync_NullDecision_FallsBackToWalkWithSeconds8AndTimesOut()
    {
        var elapsed = TimeSpan.Zero;
        var executed = new List<SmartDecision>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        var tracker = new TrackerObservation("跟随目标", 30, 0.5, 0.4);
        var loop = new SmartAgentLoop(new SmartAgentLimits(1, 1, 20, false), new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(0), tracker: tracker),
            _ =>
            {
                decideCalls++;
                return Task.FromResult<(SmartDecision?, string?)>((null, null));
            },
            (decision, ct) =>
            {
                executed.Add(decision);
                if (decision.Tool == "walk_toward_objective")
                {
                    // 模拟本步耗尽时间预算，下一步循环顶部应超时退出
                    elapsed = TimeSpan.FromMinutes(2);
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None,
            elapsed: () => elapsed,
            logDirectory: "logs/run-fallback");

        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.True(result.TimedOut);
        Assert.Equal(0, result.DoneCount);
        Assert.Equal(2, result.Steps);
        Assert.Equal(1, result.LlmCalls);
        Assert.Equal(1, decideCalls);
        Assert.Equal("logs/run-fallback", result.LogDirectory);
        Assert.Contains("上限", result.Message);
        Assert.Equal(["read_commissions", "walk_toward_objective"], executed.Select(d => d.Tool).ToList());
        Assert.Equal(8, executed[1].Args["seconds"]!.Value<int>());
        Assert.Equal(2, logs.Count);
        Assert.Contains("[回退]", logs[1].Decision);
        Assert.Contains("walk_toward_objective", logs[1].Decision);
    }

    [Fact]
    public async Task RunAsync_LlmCallsCap_StopsCallingDecideAndUsesFallback()
    {
        var readCount = 0;
        var trackerVisible = true;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("track_commission", new JObject { ["index"] = 0 }),
            MakeDecision("walk_toward_objective", new JObject { ["seconds"] = 8 })
        ]);
        var loop = new SmartAgentLoop(new SmartAgentLimits(2, 20, 20, false), new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(
                commissions: readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0),
                tracker: trackerVisible ? new TrackerObservation("跟随目标", 20, 0.5, 0.4) : null),
            _ =>
            {
                decideCalls++;
                return Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "raw"));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }
                else if (decision.Tool == "walk_toward_objective")
                {
                    // 行走结束后追踪标记消失，回退策略应回到读取委托页
                    trackerVisible = false;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, decideCalls);
        Assert.Equal(2, result.LlmCalls);
        Assert.Equal(
        [
            "read_commissions",
            "track_commission",
            "walk_toward_objective",
            "read_commissions"
        ], executed);
        Assert.Equal(4, logs.Count);
        Assert.Equal("raw", logs[2].LlmReply);
        Assert.Contains("walk_toward_objective", logs[2].Decision);
        Assert.Null(logs[3].LlmReply);
        Assert.Contains("[回退]", logs[3].Decision);
        Assert.Contains("read_commissions", logs[3].Decision);
    }

    [Fact]
    public async Task RunAsync_PlanOnly_CallsDecideOnceAndExecutesNoDecisionTool()
    {
        var readCount = 0;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        const string rawReply = "{\"tool\":\"track_commission\",\"args\":{\"index\":1},\"reason\":\"计划\"}";
        var loop = new SmartAgentLoop(new SmartAgentLimits(12, 20, 20, PlanOnly: true), new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(0)),
            _ =>
            {
                decideCalls++;
                return Task.FromResult<(SmartDecision?, string?)>(
                    (MakeDecision("track_commission", new JObject { ["index"] = 1 }), rawReply));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                readCount++;
                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None,
            logDirectory: "logs/run-plan");

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Equal(1, result.Steps);
        Assert.Equal(1, result.LlmCalls);
        Assert.Equal(0, result.DoneCount);
        Assert.Equal("logs/run-plan", result.LogDirectory);
        Assert.Equal(1, decideCalls);
        Assert.Equal(1, readCount);
        Assert.Equal(["read_commissions"], executed);
        Assert.Contains("track_commission", result.Message);
        Assert.Contains("logs/run-plan", result.Message);
        Assert.Equal(2, logs.Count);
        Assert.Equal(rawReply, logs[1].LlmReply);
        Assert.Contains("track_commission", logs[1].Decision);
        Assert.Contains("计划", logs[1].Decision);
        Assert.Contains("plan_only", logs[1].ToolResult);
    }

    [Fact]
    public async Task RunAsync_PlanOnlyWithZeroLlmBudget_SkipsDecideAndShowsFallbackPlan()
    {
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        var loop = new SmartAgentLoop(new SmartAgentLimits(0, 20, 20, PlanOnly: true), new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(0)),
            _ =>
            {
                decideCalls++;
                return Task.FromResult<(SmartDecision?, string?)>((MakeDecision("wait"), null));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Equal(0, result.LlmCalls);
        Assert.Equal(0, decideCalls);
        Assert.Equal(["read_commissions"], executed);
        Assert.Contains("read_commissions", result.Message);
        Assert.Equal(2, logs.Count);
    }

    [Fact]
    public async Task RunAsync_DecisionAndFallbackBothNull_ReturnsFailure()
    {
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation((SmartUiState)999, MakeCommissions(0)),
            _ => Task.FromResult<(SmartDecision?, string?)>((null, "乱码")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None,
            logDirectory: "logs/run-fail");

        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.False(result.TimedOut);
        Assert.Equal(1, result.Steps);
        Assert.Equal(1, result.LlmCalls);
        Assert.Equal(0, result.DoneCount);
        Assert.Equal("logs/run-fail", result.LogDirectory);
        Assert.Contains("无法继续决策", result.Message);
        Assert.Equal(["read_commissions"], executed);
        Assert.Single(logs);
    }

    [Fact]
    public async Task RunAsync_TimeoutWithoutProgress_ReturnsFailed()
    {
        var elapsed = TimeSpan.Zero;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var loop = new SmartAgentLoop(new SmartAgentLimits(12, 1, 20, false), new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(0)),
            _ => Task.FromResult<(SmartDecision?, string?)>((MakeDecision("wait", new JObject { ["seconds"] = 1 }), null)),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "wait")
                {
                    elapsed = TimeSpan.FromMinutes(2);
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None,
            elapsed: () => elapsed,
            logDirectory: "logs/run-timeout");

        Assert.False(result.Success);
        Assert.False(result.Partial);
        Assert.True(result.TimedOut);
        Assert.Equal(0, result.DoneCount);
        Assert.Equal(2, result.Steps);
        Assert.Equal(1, result.LlmCalls);
        Assert.Equal("logs/run-timeout", result.LogDirectory);
        Assert.Contains("上限", result.Message);
        Assert.Equal(["read_commissions", "wait"], executed);
        Assert.Equal(2, logs.Count);
    }

    [Fact]
    public async Task RunAsync_TimeoutWithProgress_ReturnsPartial()
    {
        var elapsed = TimeSpan.Zero;
        var readCount = 0;
        var loop = new SmartAgentLoop(new SmartAgentLimits(12, 1, 20, false), new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(2)),
            _ => Task.FromResult<(SmartDecision?, string?)>((MakeDecision("wait"), null)),
            (decision, ct) =>
            {
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }
                else
                {
                    elapsed = TimeSpan.FromMinutes(2);
                }

                return Task.FromResult(Ok());
            },
            null,
            CancellationToken.None,
            elapsed: () => elapsed,
            logDirectory: "logs/run-partial");

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.True(result.TimedOut);
        Assert.Equal(2, result.DoneCount);
        Assert.Equal(2, result.Steps);
        Assert.Equal(1, readCount);
        Assert.Contains("2/4", result.Message);
        Assert.Equal("logs/run-partial", result.LogDirectory);
    }

    [Fact]
    public async Task RunAsync_PreCancelledToken_ThrowsWithoutExecuting()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(0)),
            _ =>
            {
                decideCalls++;
                return Task.FromResult<(SmartDecision?, string?)>((MakeDecision("wait"), null));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                return Task.FromResult(Ok());
            },
            logs.Add,
            cts.Token));

        Assert.Empty(executed);
        Assert.Empty(logs);
        Assert.Equal(0, decideCalls);
    }

    [Fact]
    public async Task RunAsync_CancelledDuringDecide_ThrowsBeforeExecutingStep()
    {
        using var cts = new CancellationTokenSource();
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decideCalls = 0;
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.RunAsync(
            _ => MakeObservation(commissions: MakeCommissions(0)),
            _ =>
            {
                decideCalls++;
                cts.Cancel();
                return Task.FromResult<(SmartDecision?, string?)>((MakeDecision("wait"), null));
            },
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                return Task.FromResult(Ok());
            },
            logs.Add,
            cts.Token));

        // 初始读取已执行并记日志；决策后、执行 wait 前被取消
        Assert.Equal(["read_commissions"], executed);
        Assert.Single(logs);
        Assert.Equal(1, decideCalls);
    }

    [Fact]
    public async Task RunAsync_EverySixSteps_ExecutesVerificationRead()
    {
        var readCount = 0;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0)),
            _ => Task.FromResult<(SmartDecision?, string?)>((MakeDecision("wait", new JObject { ["seconds"] = 1 }), null)),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(4, result.DoneCount);
        // 初始读取 1 步 + 6 次 wait + 第 6 步后的校验读取 1 步
        Assert.Equal(8, result.Steps);
        Assert.Equal(6, result.LlmCalls);
        Assert.Equal(
        [
            "read_commissions",
            "wait",
            "wait",
            "wait",
            "wait",
            "wait",
            "wait",
            "read_commissions"
        ], executed);
        Assert.Equal(8, logs.Count);
        Assert.Contains("[校验]", logs[7].Decision);
    }

    [Fact]
    public async Task RunAsync_KeyToolEndsInTalkUi_SkipsAutomaticVerification()
    {
        // track_commission 后进入对话界面：自动校验读取委托页应被跳过，避免调用返回主界面按 ESC 退出对话
        var readCount = 0;
        var inTalk = false;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("track_commission", new JObject { ["index"] = 0 }),
            MakeDecision("auto_dialogue", new JObject { ["seconds"] = 30 })
        ]);
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(
                ui: inTalk ? SmartUiState.Talk : SmartUiState.MainUi,
                commissions: readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0)),
            _ => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "raw")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "track_commission")
                {
                    inTalk = true;
                }
                else if (decision.Tool == "auto_dialogue")
                {
                    inTalk = false;
                }
                else if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(4, result.DoneCount);
        // 进入 Talk 界面后由 0-LLM 快反射直接调用 auto_dialogue，仅 track_commission 消耗 1 次 LLM
        Assert.Equal(1, result.LlmCalls);
        // 对话状态跳过了 track 后的校验读取：只在 auto_dialogue 回到主界面后执行一次校验读取
        Assert.Equal(
        [
            "read_commissions",
            "track_commission",
            "auto_dialogue",
            "read_commissions"
        ], executed);
        Assert.Equal(4, result.Steps);
        Assert.Equal(4, logs.Count);
        Assert.Contains("[快反射]", logs[2].Decision);
        Assert.Contains("[校验]", logs[3].Decision);
    }

    [Fact]
    public async Task RunAsync_LlmReadCommissions_ResetsVerificationCounter()
    {
        // LLM 主动 read_commissions 后应重置自动校验计数：不再立刻重复读取，而是再等满 6 步才校验
        var readCount = 0;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("read_commissions"),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 }),
            MakeDecision("wait", new JObject { ["seconds"] = 1 })
        ]);
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(commissions: readCount >= 3 ? MakeCommissions(4) : MakeCommissions(0)),
            _ => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "raw")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(4, result.DoneCount);
        Assert.Equal(10, result.LlmCalls);
        // 初始读取 → 3 次 wait → LLM read_commissions → 6 次 wait → 校验读取
        Assert.Equal(
        [
            "read_commissions",
            "wait",
            "wait",
            "wait",
            "read_commissions",
            "wait",
            "wait",
            "wait",
            "wait",
            "wait",
            "wait",
            "read_commissions"
        ], executed);
        Assert.Equal(12, result.Steps);
        Assert.Equal(12, logs.Count);
        // LLM 读取后紧接的步骤应为 wait 而不是立即重复的校验读取
        Assert.Equal("wait", logs[5].Decision!.Split('(')[0]);
        Assert.Contains("[校验]", logs[11].Decision);
    }

    [Fact]
    public async Task RunAsync_ActiveTimedChallenge_SkipsAutomaticVerification()
    {
        // 限时挑战倒计时进行中（左侧含“剩余时间”），满 6 步或 auto_fight 后都不应插队读取冒险之证打断挑战
        var readCount = 0;
        var inChallenge = true;
        var executed = new List<string>();
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("auto_fight", new JObject { ["seconds"] = 20 }),
            MakeDecision("walk_toward_objective", new JObject { ["seconds"] = 8, ["sprint"] = true }),
            MakeDecision("walk_toward_objective", new JObject { ["seconds"] = 8, ["sprint"] = true })
        ]);
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(
                commissions: readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0),
                tracker: inChallenge
                    ? new TrackerObservation("剩余时间：58秒 抵达终点", 80, 0.5, 0.35)
                    : new TrackerObservation("追踪", 10, 0.5, 0.35)),
            _ => Task.FromResult<(SmartDecision?, string?)>(
                decisions.Count > 0 ? (decisions.Dequeue(), "raw") : (MakeDecision("read_commissions"), "raw")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }
                else if (executed.Count >= 4)
                {
                    inChallenge = false;
                }

                return Task.FromResult(Ok());
            },
            null,
            CancellationToken.None);

        Assert.True(result.Success);
        // auto_fight 紧跟在限时挑战中，没有插入校验 read_commissions，直到最后一步才读委托页完成
        Assert.Equal(
        [
            "read_commissions",
            "auto_fight",
            "walk_toward_objective",
            "walk_toward_objective",
            "read_commissions"
        ], executed);
    }

    [Fact]
    public async Task RunAsync_NearDialogueBypassing_DelaysAutomaticVerificationUntilTwelveSteps()
    {
        // 近距（4m）对话意图绕障时（持续 press_key），满 6 步不应强行打开委托页打断绕行节奏；
        // 直到满 12 步兜底或进入并结束 auto_dialogue 后才触发自动校验。
        var readCount = 0;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decisions = new Queue<SmartDecision>(
            Enumerable.Range(0, 12).Select(_ => MakeDecision("press_key", new JObject { ["key"] = "A", ["hold_ms"] = 600 })));
        var loop = new SmartAgentLoop(new SmartAgentLimits(20, 20, 20, false), new FakeLogger());

        var result = await loop.RunAsync(
            _ => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0),
                Tracker = new TrackerObservation("与鲁道夫对话 4m", 4, 0.25, 0.45),
                TaskIntent = CommissionIntent.Dialogue
            },
            _ => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "raw")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        // 初始 1 次 read_commissions + 连续 12 次 press_key（第 6~11 步均豁免）+ 第 14 步兜底 [校验]
        Assert.Equal(14, executed.Count);
        Assert.Equal("read_commissions", executed[0]);
        Assert.All(executed.Skip(1).Take(12), tool => Assert.Equal("press_key", tool));
        Assert.Equal("read_commissions", executed[13]);
        Assert.Contains("[校验]", logs[13].Decision);
    }

    [Fact]
    public async Task RunAsync_NearDialogueBypassing_VerifiesImmediatelyAfterDialogueEnds()
    {
        // 近距对话绕行未满 12 步时，一旦 auto_dialogue 完成，仍应立刻触发自动校验更新进度
        var readCount = 0;
        var executed = new List<string>();
        var logs = new List<SmartLogEntry>();
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("press_key", new JObject { ["key"] = "A", ["hold_ms"] = 600 }),
            MakeDecision("press_key", new JObject { ["key"] = "W", ["hold_ms"] = 600 }),
            MakeDecision("auto_dialogue", new JObject { ["seconds"] = 30 })
        ]);
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0),
                Tracker = new TrackerObservation("与鲁道夫对话 3m", 3, 0.45, 0.45),
                TaskIntent = CommissionIntent.Dialogue
            },
            _ => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "raw")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                }

                return Task.FromResult(Ok());
            },
            logs.Add,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(["read_commissions", "press_key", "press_key", "auto_dialogue", "read_commissions"], executed);
        Assert.Contains("[校验]", logs[4].Decision);
    }

    [Fact]
    public async Task RunAsync_AutoFightProgressed_DoesNotForceVerificationWhileCombatIncomplete()
    {
        // auto_fight 返回 Success=true, Code="progressed"（如 3/8 未清完）不应视为战斗完成而强插 F1 校验
        var readCount = 0;
        var combatFinished = false;
        var executed = new List<string>();
        var decisions = new Queue<SmartDecision>(
        [
            MakeDecision("auto_fight", new JObject { ["seconds"] = 30 }),
            MakeDecision("auto_fight", new JObject { ["seconds"] = 30 })
        ]);
        var loop = new SmartAgentLoop(DefaultLimits, new FakeLogger());

        var result = await loop.RunAsync(
            _ => MakeObservation(
                commissions: readCount >= 2 ? MakeCommissions(4) : MakeCommissions(0),
                tracker: combatFinished
                    ? new TrackerObservation("消灭所有魔物 8/8", null, null, null)
                    : new TrackerObservation("消灭所有魔物 3/8", null, null, null)),
            _ => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "raw")),
            (decision, ct) =>
            {
                executed.Add(decision.Tool);
                if (decision.Tool == "read_commissions")
                {
                    readCount++;
                    return Task.FromResult(Ok());
                }

                if (executed.Count == 2)
                {
                    return Task.FromResult(Ok("progressed", "战斗有进展：追踪 3/8，继续清剿残余"));
                }

                combatFinished = true;
                return Task.FromResult(Ok("ok", "战斗结束"));
            },
            null,
            CancellationToken.None);

        Assert.True(result.Success);
        // 初始 read_commissions → auto_fight(progressed，不插校验) → auto_fight(ok) → 校验 read_commissions
        Assert.Equal(["read_commissions", "auto_fight", "auto_fight", "read_commissions"], executed);
    }
}
