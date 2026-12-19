using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能酒馆挑战的策略解析、提示词构造、决策循环与结果映射单元测试。
/// </summary>
public class SmartTavernChallengeTests
{
    /// <summary>
    /// 策略名为空时应返回失败与明确中文提示。
    /// </summary>
    [Fact]
    public void TryResolveStrategyContent_EmptyStrategyName_ReturnsFalse()
    {
        var config = new AllConfig();
        config.AutoGeniusInvokationConfig.StrategyName = "   ";

        var ok = PlayTcgDuelSkill.TryResolveStrategyContent(config, null, out _, out var content, out var error);

        Assert.False(ok);
        Assert.Equal(string.Empty, content);
        Assert.Contains("未选择", error);
    }

    /// <summary>
    /// 策略文件存在且非空时应正确读取正文并支持策略名覆盖。
    /// </summary>
    [Fact]
    public void TryResolveStrategyContent_ValidFile_LoadsContent()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "bgi_tavern_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var filePath = Path.Combine(tempDir, "8.雷神柯莱刻晴[推荐].txt");
            File.WriteAllText(filePath, "角色定义：\n雷电将军\n柯莱\n刻晴\n");

            var config = new AllConfig();
            config.AutoGeniusInvokationConfig.StrategyName = "8.雷神柯莱刻晴[推荐]";

            var ok = PlayTcgDuelSkill.TryResolveStrategyContent(
                config, null, out var strategyName, out var content, out var error, tempDir);

            Assert.True(ok);
            Assert.Equal("8.雷神柯莱刻晴[推荐]", strategyName);
            Assert.Contains("雷电将军", content);
            Assert.Equal(string.Empty, error);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    /// <summary>
    /// 用户提示词应包含策略名、是否包含认真胜负、已完成/跳过 Boss 名单及截图提示。
    /// </summary>
    [Fact]
    public void BuildUserPrompt_IncludesStateAndAllowedTools()
    {
        var snapshot = new SmartTavernStateSnapshot
        {
            StrategyName = "8.雷神柯莱刻晴[推荐]",
            IncludeSeriousShowdown = true,
            MatchesPlayed = 2,
            MaxMatches = 10,
            MatchesSucceeded = 1,
            CompletedBosses = ["藏镜仕女的旅程"],
            SkippedBosses = ["魔偶剑鬼"],
        };

        var prompt = SmartTavernPrompt.BuildUserPrompt(
            snapshot,
            ["click_point", "play_tcg_duel", "record_boss_result", "finish_task"],
            hasScreenshot: true);

        Assert.Contains("8.雷神柯莱刻晴[推荐]", prompt);
        Assert.Contains("藏镜仕女的旅程", prompt);
        Assert.Contains("魔偶剑鬼", prompt);
        Assert.Contains("play_tcg_duel", prompt);
        Assert.Contains("已附带当前游戏画面截图", prompt);
    }

    /// <summary>
    /// 完整正常流程：点击前往挑战 → 自动打牌 → 记录 Boss 完成 → 显式 finish_task 结束。
    /// </summary>
    [Fact]
    public async Task Loop_NormalFlow_CompletesAndRecordsBoss()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 20, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);

        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("click_point", new JObject { ["x"] = 790, ["y"] = 845 }, "点击前往挑战"),
            new SmartDecision("play_tcg_duel", new JObject(), "进入牌局自动打牌"),
            new SmartDecision("record_boss_result", new JObject { ["boss"] = "藏镜仕女的旅程", ["outcome"] = "completed", ["note"] = "3/3" }, "记录通关"),
            new SmartDecision("finish_task", new JObject { ["reason"] = "all_completed", ["summary"] = "全部酒馆挑战已满星" }, "全部完成"),
        });

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}")),
            (decision, _) => Task.FromResult(decision.Tool == "play_tcg_duel"
                ? new SmartToolResult(true, "duel_finished", "对局结束")
                : new SmartToolResult(true, "ok", "已点击")),
            CancellationToken.None);

        Assert.Equal(SmartTavernLoopOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.MatchesPlayed);
        Assert.Equal(1, result.MatchesSucceeded);
        Assert.Contains("藏镜仕女的旅程", result.CompletedBosses);
        Assert.Empty(result.SkippedBosses);
        Assert.Equal("全部酒馆挑战已满星", result.Summary);
    }

    /// <summary>
    /// 达到最大对局场数后，若模型尝试再次调用 play_tcg_duel 应被拦截并以 MaxMatchesReached 正常结束。
    /// </summary>
    [Fact]
    public async Task Loop_ExceedingMaxMatches_BlocksExtraDuel()
    {
        var limits = new SmartTavernLimits(MaxMatches: 1, MaxLlmCalls: 20, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);

        var systemEvents = new List<string>();
        var duelCalls = 0;

        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("play_tcg_duel", new JObject(), "第1场打牌"),
            new SmartDecision("play_tcg_duel", new JObject(), "试图再打第2场"),
        });

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}")),
            (decision, _) =>
            {
                if (decision.Tool == "play_tcg_duel")
                {
                    duelCalls++;
                }

                return Task.FromResult(new SmartToolResult(true, "duel_finished", "对局结束"));
            },
            CancellationToken.None,
            recordSystemEvent: systemEvents.Add);

        Assert.Equal(SmartTavernLoopOutcome.MaxMatchesReached, result.Outcome);
        Assert.Equal(1, duelCalls);
        Assert.Equal(1, result.MatchesPlayed);
        Assert.Contains(systemEvents, e => e.Contains("最大挑战场数上限"));
    }

    /// <summary>
    /// 连续两次自动打牌失败时应记录系统提醒，并允许通过 record_boss_result(skipped) 跳过当前 Boss。
    /// </summary>
    [Fact]
    public async Task Loop_ConsecutiveDuelFailures_RecordsSystemEventAndAllowsSkip()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 20, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);

        var systemEvents = new List<string>();
        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("play_tcg_duel", new JObject(), "第1次尝试"),
            new SmartDecision("play_tcg_duel", new JObject(), "第2次尝试"),
            new SmartDecision("record_boss_result", new JObject { ["boss"] = "魔偶剑鬼", ["outcome"] = "skipped", ["note"] = "连败2次" }, "跳过"),
            new SmartDecision("finish_task", new JObject { ["reason"] = "no_unfinished" }, "无其余未完成关卡"),
        });

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}")),
            (_, _) => Task.FromResult(new SmartToolResult(false, "duel_timeout", "单局超时")),
            CancellationToken.None,
            recordSystemEvent: systemEvents.Add);

        Assert.Equal(SmartTavernLoopOutcome.Completed, result.Outcome);
        Assert.Equal(2, result.MatchesPlayed);
        Assert.Equal(0, result.MatchesSucceeded);
        Assert.Contains("魔偶剑鬼", result.SkippedBosses);
        Assert.Contains(systemEvents, e => e.Contains("连续失败或超时 2 次"));
    }

    /// <summary>
    /// 连续 3 次决策为空/解析失败时应触发退避等待并以 NoDecision 干净终止，不会死循环。
    /// </summary>
    [Fact]
    public async Task Loop_ThreeConsecutiveNullDecisions_BacksOffAndStopsWithNoDecision()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 20, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);
        var backoffCount = 0;

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>((null, "invalid")),
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "")),
            CancellationToken.None,
            retryDelayAsync: (_, _) =>
            {
                backoffCount++;
                return Task.CompletedTask;
            });

        Assert.Equal(SmartTavernLoopOutcome.NoDecision, result.Outcome);
        Assert.Equal(3, result.LlmCallsUsed);
        Assert.Equal(0, result.StepsUsed);
        Assert.Equal(2, backoffCount);
    }

    /// <summary>
    /// 策略名包含路径穿越或目录分隔符时应被拒绝，防止读取策略目录外文件。
    /// </summary>
    [Theory]
    [InlineData(@"..\secret")]
    [InlineData(@"sub\deck")]
    [InlineData(@"C:\Windows\win.ini")]
    public void TryResolveStrategyContent_PathTraversal_ReturnsFalse(string maliciousName)
    {
        var config = new AllConfig();
        config.AutoGeniusInvokationConfig.StrategyName = "1.莫娜砂糖琴";

        var ok = PlayTcgDuelSkill.TryResolveStrategyContent(
            config, maliciousName, out _, out var content, out var error);

        Assert.False(ok);
        Assert.Equal(string.Empty, content);
        Assert.Contains("非法", error);
    }

    /// <summary>
    /// 同一 Boss 从跳过改为完成时应保持 completed_bosses 与 skipped_bosses 互斥。
    /// </summary>
    [Fact]
    public async Task Loop_RecordBossResult_KeepsCompletedAndSkippedMutuallyExclusive()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 20, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);

        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("record_boss_result", new JObject { ["boss"] = "藏镜仕女的旅程", ["outcome"] = "skipped" }, "暂时跳过"),
            new SmartDecision("record_boss_result", new JObject { ["boss"] = "藏镜仕女的旅程", ["outcome"] = "completed" }, "补打通关"),
            new SmartDecision("finish_task", new JObject { ["reason"] = "all_completed" }, "结束"),
        });

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}")),
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "")),
            CancellationToken.None);

        Assert.Contains("藏镜仕女的旅程", result.CompletedBosses);
        Assert.DoesNotContain("藏镜仕女的旅程", result.SkippedBosses);
    }

    /// <summary>
    /// MaxLlmCalls 小于等于 0 时不限制总 LLM 调用次数，由完成条件、最大场数或无进展熔断决定终止。
    /// </summary>
    [Fact]
    public async Task Loop_UnlimitedLlmCalls_RunsUntilFinishTask()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 0, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);
        SmartTavernStateSnapshot? capturedSnapshot = null;

        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("wait", new JObject { ["seconds"] = 1 }, "等待加载"),
            new SmartDecision("click_point", new JObject { ["x"] = 790, ["y"] = 845 }, "前往挑战"),
            new SmartDecision("finish_task", new JObject { ["reason"] = "all_completed" }, "全部完成"),
        });

        var result = await loop.RunAsync(
            (snapshot, _) =>
            {
                capturedSnapshot = snapshot;
                return Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}"));
            },
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "")),
            CancellationToken.None);

        Assert.Equal(SmartTavernLoopOutcome.Completed, result.Outcome);
        Assert.Equal(3, result.LlmCallsUsed);
        Assert.Null(capturedSnapshot?.MaxLlmCalls);
    }

    /// <summary>
    /// 即使不限制总 LLM 次数，连续多步未进入新牌局或推进 Boss 进度也应触发无进展熔断，防止死循环烧费。
    /// </summary>
    [Fact]
    public async Task Loop_TooManyStepsWithoutProgress_TripsStuckBreaker()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 0, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>(
                (new SmartDecision("click_point", new JObject { ["x"] = 935, ["y"] = 560 }, "原地空点"), "{}")),
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "已点击")),
            CancellationToken.None,
            maxStepsWithoutProgress: 4);

        Assert.Equal(SmartTavernLoopOutcome.NoDecision, result.Outcome);
        Assert.Equal(4, result.StepsUsed);
        Assert.Contains("卡死", result.Summary);
    }

    /// <summary>
    /// 连续重复点击相同坐标时应向长会话注入自纠偏提示，且 update_plan 能写入状态快照。
    /// </summary>
    [Fact]
    public async Task Loop_DuplicateClicks_InjectsSelfCorrectionNudgeAndSupportsUpdatePlan()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 0, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);
        var systemEvents = new List<string>();
        string? observedPlan = null;

        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("update_plan", new JObject { ["plan"] = "先打藏镜仕女，再切下一个 Boss" }, "制定计划"),
            new SmartDecision("click_point", new JObject { ["x"] = 790, ["y"] = 845 }, "第1次点"),
            new SmartDecision("click_point", new JObject { ["x"] = 790, ["y"] = 845 }, "第2次点"),
            new SmartDecision("click_point", new JObject { ["x"] = 790, ["y"] = 845 }, "第3次点"),
            new SmartDecision("finish_task", new JObject { ["reason"] = "all_completed" }, "结束"),
        });

        var result = await loop.RunAsync(
            (snapshot, _) =>
            {
                if (!string.IsNullOrEmpty(snapshot.CurrentPlan))
                {
                    observedPlan = snapshot.CurrentPlan;
                }

                return Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}"));
            },
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "已点击")),
            CancellationToken.None,
            recordSystemEvent: systemEvents.Add);

        Assert.Equal(SmartTavernLoopOutcome.Completed, result.Outcome);
        Assert.Equal("先打藏镜仕女，再切下一个 Boss", observedPlan);
        Assert.Contains(systemEvents, e => e.Contains("ocr_screen"));
    }

    /// <summary>
    /// OcrScreenSkill 坐标归一化与格式化应保持从上到下、从左到右输出。
    /// </summary>
    [Fact]
    public void OcrScreenSkill_NormalizesAndFormatsCoordinates()
    {
        var (nx, ny) = OcrScreenSkill.MapPixelToNormalized(960, 540, 1920, 1080);
        Assert.InRange(nx, 499, 501);
        Assert.InRange(ny, 499, 501);

        var formatted = OcrScreenSkill.FormatOcrItems(
            [(790, 845, "前往挑战"), (680, 360, "0/3")],
            maxItems: 10);
        Assert.StartsWith("[680,360] 0/3", formatted);
        Assert.Contains("[790,845] 前往挑战", formatted);
    }

    /// <summary>
    /// 同一 Boss 重复调用或在 completed/skipped 之间反复来回切换 record_boss_result 时，不应重置无进展计数，最终应触发卡死熔断。
    /// </summary>
    [Fact]
    public async Task Loop_RepeatedOrFlipFlopRecordBossResult_TripsStuckBreaker()
    {
        var limits = new SmartTavernLimits(MaxMatches: 5, MaxLlmCalls: 0, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(limits, NullLogger.Instance);
        var toggle = false;

        var result = await loop.RunAsync(
            (_, _) =>
            {
                toggle = !toggle;
                var outcome = toggle ? "skipped" : "completed";
                return Task.FromResult<(SmartDecision?, string?)>(
                    (new SmartDecision("record_boss_result", new JObject { ["boss"] = "魔偶剑鬼", ["outcome"] = outcome }, "反复改写状态"), "{}"));
            },
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "")),
            CancellationToken.None,
            maxStepsWithoutProgress: 4);

        Assert.Equal(SmartTavernLoopOutcome.NoDecision, result.Outcome);
        Assert.Equal(5, result.StepsUsed);
        Assert.Contains("卡死", result.Summary);
    }

    /// <summary>
    /// click_point 在 15 网格内小幅抖动连续点击同一死按钮时，SmartDuplicateActionGuard 仍应识别为重复动作并给出纠偏提示。
    /// </summary>
    [Fact]
    public void DuplicateActionGuard_ClickJitterWithinBucket_TriggersNudge()
    {
        var guard = new SmartDuplicateActionGuard(repeatThreshold: 3);

        Assert.Null(guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 781, ["y"] = 841 }, "第1次")));
        Assert.Null(guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 785, ["y"] = 846 }, "第2次微抖")));
        var nudge = guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 789, ["y"] = 849 }, "第3次微抖"));

        Assert.NotNull(nudge);
        Assert.Contains("ocr_screen", nudge);
    }

    /// <summary>
    /// 在两个动作之间反复往返（A→B→A→B，例如误点菜单项与关闭面板循环）时，SmartDuplicateActionGuard 应触发纠偏提示。
    /// </summary>
    [Fact]
    public void DuplicateActionGuard_TwoStepPingPongCycle_TriggersNudge()
    {
        var guard = new SmartDuplicateActionGuard(repeatThreshold: 3);

        Assert.Null(guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 772, ["y"] = 384 }, "误点牌手等级")));
        Assert.Null(guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 972, ["y"] = 228 }, "关闭面板")));
        Assert.Null(guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 776, ["y"] = 388 }, "再次误点牌手等级")));
        var nudge = guard.Observe(new SmartDecision("click_point", new JObject { ["x"] = 976, ["y"] = 232 }, "再次关闭面板"));

        Assert.NotNull(nudge);
        Assert.Contains("2 步往返死循环", nudge);
        Assert.Contains("ocr_screen", nudge);
    }

    /// <summary>
    /// 系统提示词应明确禁止在小王子菜单误用 auto_dialogue，并明确区分 0/1 认真胜负卡片。
    /// </summary>
    [Fact]
    public void SystemPrompt_ContainsSeriousShowdownAndMenuOcrRules()
    {
        Assert.Contains("严禁在与小王子对话选菜单时调用 auto_dialogue", SmartTavernPrompt.SystemPrompt);
        Assert.Contains("ocr_screen", SmartTavernPrompt.SystemPrompt);
        Assert.Contains("0/1", SmartTavernPrompt.SystemPrompt);
        Assert.Contains("红盾星标", SmartTavernPrompt.SystemPrompt);
    }

    /// <summary>
    /// 结果映射应正确区分成功、达到上限部分完成与无进度失败。
    /// </summary>
    [Fact]
    public void MapLoopResult_MapsOutcomesCorrectly()
    {
        var completed = new SmartTavernLoopResult(SmartTavernLoopOutcome.Completed, "完成", 2, 2, 10, 10, ["A"], []);
        var limitWithProgress = new SmartTavernLoopResult(SmartTavernLoopOutcome.LimitReached, "超时", 1, 1, 10, 10, [], []);
        var limitNoProgress = new SmartTavernLoopResult(SmartTavernLoopOutcome.LimitReached, "超时", 0, 0, 10, 10, [], []);

        Assert.Equal(SoloTaskResultKind.Succeeded, SmartTavernChallengeTask.MapLoopResult(completed, "完成").Kind);
        Assert.Equal(SoloTaskResultKind.Partial, SmartTavernChallengeTask.MapLoopResult(limitWithProgress, "超时").Kind);
        Assert.Equal(SoloTaskResultKind.Failed, SmartTavernChallengeTask.MapLoopResult(limitNoProgress, "超时").Kind);
    }
}
