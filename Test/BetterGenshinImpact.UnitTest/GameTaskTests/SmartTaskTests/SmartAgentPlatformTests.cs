using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Llm;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.Service;
using SmartAutoFightSkill = BetterGenshinImpact.GameTask.SmartTask.Skills.AutoFightSkill;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// AgentGI 平台核心能力单元测试：统一 LLM 配置与双模型路由、通用 Profile 驱动运行时、
/// 人工接管（HITL）恢复、原生独立任务桥接防递归以及原神攻略 Playbook 清洗与对齐。
/// </summary>
public sealed class SmartAgentPlatformTests
{
    [Fact]
    public void UnifiedLlmConfig_FallsBackToLlmConfigAndSupportsDualModelRouting()
    {
        var config = new AllConfig();
        config.SmartTaskConfig.Provider = "Anthropic";
        config.SmartTaskConfig.Endpoint = "";
        config.SmartTaskConfig.ApiKey = "legacy-key";
        config.SmartTaskConfig.ModelName = "claude-sonnet-4";

        // 1. 显式配置 SmartTaskConfig（Anthropic 留空 Endpoint 默认官方地址）
        Assert.Null(SmartLlmClient.ValidateConfiguration(config, null));
        Assert.Equal("claude-sonnet-4", SmartLlmClient.ResolveModelName(config, SmartModelTier.Planner));
        Assert.Equal("claude-sonnet-4", SmartLlmClient.ResolveModelName(config, SmartModelTier.FastExecutor));

        // 2. 开启双模型路由并填写快视觉模型后，FastExecutor 走快模型，Planner 走强模型
        config.SmartTaskConfig.ModelName = "claude-opus-4";
        config.SmartTaskConfig.FastVisionModelName = "claude-haiku-4";
        config.SmartTaskConfig.EnableDualModelRouting = true;

        Assert.Equal("claude-opus-4", SmartLlmClient.ResolveModelName(config, SmartModelTier.Planner));
        Assert.Equal("claude-haiku-4", SmartLlmClient.ResolveModelName(config, SmartModelTier.FastExecutor));

        // 3. 关闭双模型路由时统一回退强模型
        config.SmartTaskConfig.EnableDualModelRouting = false;
        Assert.Equal("claude-opus-4", SmartLlmClient.ResolveModelName(config, SmartModelTier.FastExecutor));
    }

    [Fact]
    public void SmartLlmClient_FastVisionModelOnDifferentProvider_RoutesToFastProviderEndpoint()
    {
        var config = new AllConfig();
        config.LlmConfig.Providers.Add(new LlmProvider
        {
            Id = "planner_provider",
            Name = "主规划供应商",
            Api = LlmApi.OpenAi,
            Endpoint = "http://127.0.0.1:11434/v1",
            Models = [new LlmModel { Name = "planner-model" }]
        });
        config.LlmConfig.Providers.Add(new LlmProvider
        {
            Id = "fast_provider",
            Name = "快视觉供应商",
            Api = LlmApi.Anthropic,
            Endpoint = "http://127.0.0.1:11435",
            Models = [new LlmModel { Name = "fast-model" }]
        });
        config.SmartTaskConfig.SelectedModel = new LlmModelReference("planner_provider", "planner-model");
        config.SmartTaskConfig.FastVisionModel = new LlmModelReference("fast_provider", "fast-model");
        config.SmartTaskConfig.EnableDualModelRouting = true;

        var plannerConn = SmartLlmClient.ResolveConnectionForTest(config, SmartLlmClient.ResolveModelName(config, SmartModelTier.Planner));
        Assert.Equal(LlmApi.OpenAi, plannerConn.Api);
        Assert.Equal("http://127.0.0.1:11434/v1", plannerConn.Endpoint);
        Assert.Equal("planner-model", plannerConn.Model);

        var fastConn = SmartLlmClient.ResolveConnectionForTest(config, SmartLlmClient.ResolveModelName(config, SmartModelTier.FastExecutor));
        Assert.Equal(LlmApi.Anthropic, fastConn.Api);
        Assert.Equal("http://127.0.0.1:11435", fastConn.Endpoint);
        Assert.Equal("fast-model", fastConn.Model);
    }

    [Fact]
    public void ModelRoutingPolicy_EscalatesOnStartFailureStallResumeAndAuditBoundary()
    {
        Assert.Equal(SmartModelTier.Planner,
            SmartModelRoutingPolicy.SelectTier(true, new SmartModelRoutingContext(0, false, false, false, 0)));
        Assert.Equal(SmartModelTier.FastExecutor,
            SmartModelRoutingPolicy.SelectTier(true, new SmartModelRoutingContext(1, false, false, false, 1)));
        Assert.Equal(SmartModelTier.Planner,
            SmartModelRoutingPolicy.SelectTier(true, new SmartModelRoutingContext(2, true, false, false, 2)));
        Assert.Equal(SmartModelTier.Planner,
            SmartModelRoutingPolicy.SelectTier(true, new SmartModelRoutingContext(2, false, true, false, 2)));
        Assert.Equal(SmartModelTier.Planner,
            SmartModelRoutingPolicy.SelectTier(true, new SmartModelRoutingContext(2, false, false, true, 2)));
        Assert.Equal(SmartModelTier.Planner,
            SmartModelRoutingPolicy.SelectTier(true, new SmartModelRoutingContext(9, false, false, false, SmartModelRoutingPolicy.MaxFastStepsBeforeAudit)));
    }

    [Fact]
    public async Task SmartAgentRuntime_DualModelAndFinishTask_CompletesCleanly()
    {
        var profile = new SmartAgentProfile(
            ProfileId: "test_profile",
            Goal: "测试双模型执行闭环",
            SystemPrompt: "test",
            AllowedTools: ["update_plan", "click_point", "finish_task"],
            MaxSteps: 10,
            MaxMinutes: 5,
            EnableDualModelRouting: true);

        var runtime = new SmartAgentRuntime(profile, NullLogger.Instance);
        var seenTiers = new List<SmartModelTier>();
        var callIndex = 0;

        var result = await runtime.RunAsync(
            decide: (step, prompt, tier, ct) =>
            {
                seenTiers.Add(tier);
                callIndex++;
                SmartDecision d = callIndex switch
                {
                    1 => new SmartDecision("update_plan", new JObject { ["plan"] = "先点击目标再结束" }, "规划"),
                    2 => new SmartDecision("click_point", new JObject { ["x"] = 500, ["y"] = 500 }, "点击"),
                    _ => new SmartDecision("finish_task", new JObject { ["status"] = "completed", ["summary"] = "全部完成" }, "结束")
                };
                return Task.FromResult<(SmartDecision?, string?, string?)>((d, "{}", null));
            },
            execute: (decision, ct) => Task.FromResult(new SmartToolResult(true, "ok", "clicked")),
            log: null,
            ct: CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("全部完成", result.Message);
        Assert.Equal(3, result.Steps);
        Assert.Equal(SmartModelTier.Planner, seenTiers[0]);
        Assert.Equal(SmartModelTier.FastExecutor, seenTiers[1]);
    }

    [Fact]
    public async Task SmartAgentRuntime_StallStopsSafelyWithPartialResult()
    {
        var profile = new SmartAgentProfile(
            ProfileId: "stall_test",
            Goal: "测试卡滞自动熔断",
            SystemPrompt: "test",
            AllowedTools: ["click_point", "finish_task"],
            MaxSteps: 10,
            MaxMinutes: 5,
            MaxStepsWithoutProgress: 2,
            EnableDualModelRouting: true);

        var runtime = new SmartAgentRuntime(profile, NullLogger.Instance);
        var result = await runtime.RunAsync(
            decide: (step, prompt, tier, ct) => Task.FromResult<(SmartDecision?, string?, string?)>(
                (new SmartDecision("click_point", new JObject { ["x"] = 100, ["y"] = 100 }, "卡住"), "{}", null)),
            execute: (decision, ct) => Task.FromResult(new SmartToolResult(false, "no_effect", "界面无变化")),
            log: null,
            ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Contains("防卡死熔断", result.Message);
    }

    [Fact]
    public async Task SmartAgentRuntime_DuplicateActionGuard_SuppressesExecutionAndEscalatesToPlanner()
    {
        var profile = new SmartAgentProfile(
            ProfileId: "dup_guard_test",
            Goal: "测试重复动作拦截",
            SystemPrompt: "test",
            AllowedTools: ["click_point", "finish_task"],
            MaxSteps: 10,
            MaxMinutes: 5,
            MaxStepsWithoutProgress: 10,
            EnableDualModelRouting: true);

        var runtime = new SmartAgentRuntime(profile, NullLogger.Instance);
        var executedCount = 0;
        var call = 0;
        SmartModelTier? tierAfterSuppress = null;

        var result = await runtime.RunAsync(
            decide: (step, prompt, tier, ct) =>
            {
                call++;
                if (call <= 3)
                {
                    return Task.FromResult<(SmartDecision?, string?, string?)>(
                        (new SmartDecision("click_point", new JObject { ["x"] = 400, ["y"] = 400 }, "重复点"), "{}", null));
                }

                tierAfterSuppress = tier;
                return Task.FromResult<(SmartDecision?, string?, string?)>(
                    (new SmartDecision("finish_task", new JObject { ["status"] = "completed", ["summary"] = "拦截后成功切换" }, "结束"), "{}", null));
            },
            execute: (decision, ct) =>
            {
                executedCount++;
                return Task.FromResult(new SmartToolResult(true, "ok", "clicked"));
            },
            log: null,
            ct: CancellationToken.None);

        Assert.True(result.Success);
        // 第 3 次相同点击被守卫拦截，实际只执行了前 2 次
        Assert.Equal(2, executedCount);
        Assert.Equal(SmartModelTier.Planner, tierAfterSuppress);
    }

    [Fact]
    public async Task RunSoloTaskSkill_BlocksRecursiveSmartTaskIds()
    {
        var skill = new RunSoloTaskSkill();
        var res = await skill.ExecuteAsync(
            null!,
            new AllConfig(),
            new SmartSkillSession(),
            new JObject { ["task_id"] = "smart_universal_agent" },
            CancellationToken.None);

        Assert.False(res.Success);
        Assert.Equal("blocked_recursive", res.Code);
    }

    [Fact]
    public void QuestPlaybookToolkit_StripsDialogueBloatAndMatchesTracker()
    {
        var rawWiki = """
            ==任务流程==
            # 前往[[蒙德城|蒙德]]寻找[[凯瑟琳]]
            # 击败 {{Enemy|丘丘暴徒|x=2}}
            ==任务剧情==
            {{Dialogue Start}}
            派蒙：这里有好多好多废话对话，完全不应该浪费 token！
            {{Dialogue End}}
            ==画廊==
            <gallery>
            File:Test.png|截图
            </gallery>
            [[Category:魔神任务]]
            """;

        var cleaned = QuestPlaybookToolkit.StripWikitextBloat(rawWiki);
        Assert.Contains("蒙德", cleaned);
        Assert.Contains("丘丘暴徒", cleaned);
        Assert.DoesNotContain("废话对话", cleaned);
        Assert.DoesNotContain("Category", cleaned);

        var playbook = new QuestPlaybook(
            SchemaVersion: "1.0",
            QuestId: "1001",
            Title: "测试任务",
            Source: new PlaybookSource("bwiki", "local-test", DateTimeOffset.UtcNow),
            StartLocation: "蒙德",
            PrereqQuests: [],
            Steps:
            [
                new PlaybookStep("s1", PlaybookVerb.Navigate, "前往风起地与温迪对话", null, null, "tracker_changed", 60, ["s2"]),
                new PlaybookStep("s2", PlaybookVerb.Combat, "击败来袭的丘丘人营地", null, null, "tracker_changed", 120, [])
            ]);

        Assert.Empty(QuestPlaybookToolkit.Validate(playbook));

        var matched = QuestPlaybookToolkit.MatchStepByTrackerText(playbook, "击败来袭的丘丘人", new HashSet<string> { "s1" });
        Assert.NotNull(matched);
        Assert.Equal("s2", matched!.Id);
    }

    [Fact]
    public void FetchQuestPlaybookSkill_ExtractsWikitextFromMediaWikiJson()
    {
        var url = FetchQuestPlaybookSkill.BuildApiUrl(false, "工作迫近");
        Assert.Contains("formatversion=2", url);
        Assert.Contains("action=query", url);

        var json = """
            {
              "query": {
                "pages": [
                  {
                    "title": "工作迫近",
                    "revisions": [
                      { "slots": { "main": { "content": "==任务流程==\n# 找凯瑟琳对话" } } }
                    ]
                  }
                ]
              }
            }
            """;

        var wikitext = FetchQuestPlaybookSkill.ExtractWikitextFromMediaWikiJson(json);
        Assert.Equal("==任务流程==\n# 找凯瑟琳对话", wikitext);

        var missingJson = """{"query":{"pages":[{"missing":true}]}}""";
        Assert.Null(FetchQuestPlaybookSkill.ExtractWikitextFromMediaWikiJson(missingJson));
    }

    [Fact]
    public void ScanForTargetSkill_MatchesBracketedNameplateAndComputesCenterAlignment()
    {
        var candidates = new[]
        {
            new ScanForTargetSkill.ScanOcrCandidate(180, 260, "阿特拉"),
            new ScanForTargetSkill.ScanOcrCandidate(720, 240, "「小王子」"),
            new ScanForTargetSkill.ScanOcrCandidate(880, 240, "小王子的牌桌提示")
        };

        Assert.True(ScanForTargetSkill.TryFindMatchingCandidate(candidates, "小王子", out var hit));
        Assert.NotNull(hit);
        Assert.Equal("「小王子」", hit!.Text);
        Assert.Equal(720, hit.NormX);

        Assert.Equal(0, ScanForTargetSkill.ComputeCenterAlignTurnX(510));
        Assert.True(ScanForTargetSkill.ComputeCenterAlignTurnX(720) > 0);
        Assert.True(ScanForTargetSkill.ComputeCenterAlignTurnX(220) < 0);

        // 单字 OCR 噪声（如“小”）不应误匹配多字目标名“小王子”
        var noiseOnly = new[] { new ScanForTargetSkill.ScanOcrCandidate(500, 300, "小") };
        Assert.False(ScanForTargetSkill.TryFindMatchingCandidate(noiseOnly, "小王子", out _));
    }

    [Fact]
    public void TrackCommissionSkill_ClassifyTrackButtonText_DistinguishesTrackAndCancelTrack()
    {
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.Click, TrackCommissionSkill.ClassifyTrackButtonText("追踪"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.Click, TrackCommissionSkill.ClassifyTrackButtonText("F 追踪"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.Click, TrackCommissionSkill.ClassifyTrackButtonText("Track"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.AlreadyTracked, TrackCommissionSkill.ClassifyTrackButtonText("取消追踪"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.AlreadyTracked, TrackCommissionSkill.ClassifyTrackButtonText("停止追踪"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.AlreadyTracked, TrackCommissionSkill.ClassifyTrackButtonText("Stop Tracking"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.AlreadyTracked, TrackCommissionSkill.ClassifyTrackButtonText("Stop Track"));
        Assert.Equal(TrackCommissionSkill.TrackButtonAction.None, TrackCommissionSkill.ClassifyTrackButtonText("冰凉凉的大团危机！"));
    }

    [Fact]
    public void CommissionListParser_FiltersRegionHeadersAndEncounterPointNoise()
    {
        string[] lines =
        [
            "蒙德",
            "每日委托奖励 0/4",
            "冰凉凉的大团危机！",
            "原粹树脂消耗",
            "长效历练点",
            "查看详情",
            "临危受命"
        ];

        var list = CommissionListParser.Parse(lines, string.Join("\n", lines), "每日委托奖励", "今日奖励已领取");

        Assert.True(list.Recognized);
        Assert.Equal(0, list.DoneCount);
        Assert.Equal(["冰凉凉的大团危机！", "临危受命"], list.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void SmartDecisionParser_ParsesDeepSeekDsmlInvokeFormat()
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "click_point", "track_commission" };
        var dsml = """<｜DSML｜ invoke name="click_point"><｜DSML｜ parameter name="args" string="false">{"x": 966, "y": 232}</｜DSML｜ parameter><｜DSML｜ parameter name="reason" string="true">点击退出猫尾酒馆</｜DSML｜ parameter></｜DSML｜ invoke>""";

        var decision = SmartDecisionParser.Parse(dsml, allowed);

        Assert.NotNull(decision);
        Assert.Equal("click_point", decision!.Tool);
        Assert.Equal(966, decision.Args["x"]!.Value<int>());
        Assert.Equal(232, decision.Args["y"]!.Value<int>());
        Assert.Equal("点击退出猫尾酒馆", decision.Reason);
    }

    [Fact]
    public async Task SmartAgentLoop_ConsecutiveFallbackStall_TripsCircuitBreakerInsteadOfInfiniteLoop()
    {
        var loop = new SmartAgentLoop(new SmartAgentLimits(MaxLlmCalls: 0, MaxMinutes: 0, LlmTimeoutSeconds: 20, PlanOnly: false), NullLogger.Instance);
        var commissions = new CommissionList(
            true,
            0,
            4,
            [new CommissionEntry(0, "冰凉凉的大团危机！", "冰凉凉的大团危机！")],
            "每日委托奖励 0/4");

        var result = await loop.RunAsync(
            req => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = commissions,
                StepsUsed = req.Steps,
                LastTool = req.LastToolResult == null ? null : "track_commission"
            },
            _ => Task.FromResult<(SmartDecision?, string?)>((null, null)),
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "已点击")),
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("熔断", result.Message);
        Assert.True(result.Steps <= 20);
    }

    [Fact]
    public async Task SmartAgentLoop_BudgetExhaustedFallbackStall_TripsEarlyCircuitBreaker()
    {
        var loop = new SmartAgentLoop(new SmartAgentLimits(MaxLlmCalls: 0, MaxMinutes: 0, LlmTimeoutSeconds: 20, PlanOnly: false), NullLogger.Instance);
        var commissions = new CommissionList(
            true,
            3,
            4,
            [new CommissionEntry(0, "极速前进", "极速前进")],
            "每日委托奖励 3/4");

        var result = await loop.RunAsync(
            req => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = commissions,
                StepsUsed = req.Steps,
                LastTool = req.LastToolResult == null ? null : "track_commission"
            },
            _ => Task.FromResult<(SmartDecision?, string?)>((null, null)),
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "已点击")),
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("熔断", result.Message);
        Assert.True(result.Steps <= 10);
    }

    [Fact]
    public async Task SmartAgentLoop_UnlimitedLlmCallsWithoutCommissionProgress_TripsGlobalStallBreaker()
    {
        var loop = new SmartAgentLoop(new SmartAgentLimits(MaxLlmCalls: -1, MaxMinutes: 0, LlmTimeoutSeconds: 20, PlanOnly: false), NullLogger.Instance);
        var commissions = new CommissionList(
            true,
            0,
            4,
            [new CommissionEntry(0, "冰凉凉的大团危机！", "冰凉凉的大团危机！")],
            "每日委托奖励 0/4");

        var result = await loop.RunAsync(
            req => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = commissions,
                StepsUsed = req.Steps
            },
            _ => Task.FromResult<(SmartDecision?, string?)>(
                (new SmartDecision("click_point", new JObject { ["x"] = 500, ["y"] = 500 }, "重试"), "{\"tool\":\"click_point\"}")),
            (_, _) => Task.FromResult(new SmartToolResult(true, "ok", "已点击")),
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("无进展熔断", result.Message);
        Assert.True(result.LlmCalls >= 45);
    }

    [Fact]
    public void AutoComboCacheStore_BuildTeamKeyAndSave_OrderIndependentAndReadable()
    {
        var teamA = new[] { "白术", "夜兰", "枫原万叶", "雷电将军" };
        var teamB = new[] { "雷电将军", "白术", "枫原万叶", "夜兰" };

        Assert.True(AutoComboCacheStore.IsSameTeam(teamA, teamB));
        Assert.Equal(AutoComboCacheStore.BuildTeamKey(teamA), AutoComboCacheStore.BuildTeamKey(teamB));

        var tempDir = Path.Combine(Path.GetTempPath(), "AgentGI_ComboCacheTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = AutoComboCacheStore.Save(
                teamA,
                "deepseek-v4.1-flash-1214",
                "Sequence\n  Attack",
                "Fallback",
                [new AutoComboCacheStore.RecordedToolCall { Name = "BuildTree", Arguments = new JObject() }],
                [],
                DateTimeOffset.Now,
                cacheDirectory: tempDir);

            Assert.True(File.Exists(path));
            var text = File.ReadAllText(path);
            Assert.Contains("deepseek-v4.1-flash-1214", text);
            Assert.Contains("MainTreeAscii", text);
            Assert.Contains("BuildTree", text);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task CommissionKnowledgeBase_MatchesBuiltinDistillsOnlineAndPersistsLocally()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"AgentGI_CommKnowledge_{Guid.NewGuid():N}.json");
        var fetchCalls = 0;
        try
        {
            var kb = new CommissionKnowledgeBase(
                storePath: tempFile,
                onlineFetcher: (title, _) =>
                {
                    fetchCalls++;
                    return Task.FromResult<string?>("前往风起地消灭来袭的丘丘人营地\n注意高台上的远程射手");
                });

            // 1. 内置固定池零联网命中（含别名）
            var tower = await kb.ResolveAsync("攀高危险", "摧毁丘丘人哨塔 0/2", null, null, null, NullLogger.Instance, CancellationToken.None);
            Assert.NotNull(tower);
            Assert.Equal(CommissionCategory.DestroyStructure, tower!.Category);
            Assert.True(tower.NeedsCloseApproach);
            Assert.Equal(0, fetchCalls);

            // 2. 未知委托自动联网蒸馏并落盘；第二次查直接命中本地缓存不重复联网
            var unknownFirst = await kb.ResolveAsync("未知新委托测试", null, null, null, null, NullLogger.Instance, CancellationToken.None);
            Assert.NotNull(unknownFirst);
            Assert.Equal("bwiki_cached", unknownFirst!.Source);
            Assert.Equal(1, fetchCalls);
            Assert.True(File.Exists(tempFile));

            var unknownSecond = await kb.ResolveAsync("未知新委托测试", null, null, null, null, NullLogger.Instance, CancellationToken.None);
            Assert.NotNull(unknownSecond);
            Assert.Equal(1, fetchCalls);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public void CommissionPathMatcher_PrioritizesTitleAndCoordinateMatchWithinThreshold()
    {
        var candidates = new[]
        {
            new CommissionPathMatcher.PathCandidate("a.json", "攀高危险-风起地", "Teyvat", -800, 2200),
            new CommissionPathMatcher.PathCandidate("b.json", "其他采集路径", "Teyvat", -805, 2205),
            new CommissionPathMatcher.PathCandidate("c.json", "攀高危险-渊下宫", "Enkanomiya", -800, 2200)
        };

        // 标题+坐标同时命中优先于纯坐标匹配
        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "攀高危险", -820, 2210, "Teyvat");
        Assert.NotNull(hit);
        Assert.Equal("a.json", hit!.FilePath);

        // 距离过远不误匹配
        var farMiss = CommissionPathMatcher.MatchBestCandidate(candidates, "攀高危险", 1000, -1000, "Teyvat");
        Assert.Null(farMiss);
    }

    [Fact]
    public void CommissionPathMatcher_PrefersCompleteRouteWithTeleportStart_OverCloserContinuationSegment()
    {
        var candidates = new[]
        {
            new CommissionPathMatcher.PathCandidate("餐品订单-6.json", "餐品订单-6", "Teyvat", -838.5, 1825.3, HasTeleportStart: false),
            new CommissionPathMatcher.PathCandidate("餐品订单-5.json", "餐品订单-5", "Teyvat", -840.0, 1825.5, HasTeleportStart: true)
        };

        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "餐品订单", -838.2, 1824.9, "Teyvat");
        Assert.NotNull(hit);
        Assert.Equal("餐品订单-5.json", hit!.FilePath);
    }

    [Fact]
    public void CommissionPathMatcher_FallsBackToContinuationSegment_WhenNoTeleportStartCandidate()
    {
        var candidates = new[]
        {
            new CommissionPathMatcher.PathCandidate("餐品订单-6.json", "餐品订单-6", "Teyvat", -838.5, 1825.3, HasTeleportStart: false)
        };

        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "餐品订单", -838.2, 1824.9, "Teyvat");
        Assert.NotNull(hit);
        Assert.Equal("餐品订单-6.json", hit!.FilePath);
    }

    [Fact]
    public void FindMatchingTask_SkipsExcludedFailedPathFiles()
    {
        var cfgProp = typeof(BetterGenshinImpact.Service.ConfigService).GetProperty("Config", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var prevCfg = cfgProp.GetValue(null);
        if (prevCfg is null) cfgProp.SetValue(null, new BetterGenshinImpact.Core.Config.AllConfig());
        var dir = Path.Combine(Path.GetTempPath(), "AgentGI_PathExclude_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const string bad = """
            {"info":{"name":"餐品订单-6","type":"collect","map_name":"Teyvat","bgi_version":"0.45.0"},
             "positions":[{"id":1,"x":-838.5,"y":1825.3,"type":"target","move_mode":"walk"}]}
            """;
            const string good = """
            {"info":{"name":"餐品订单-5","type":"collect","map_name":"Teyvat","bgi_version":"0.45.0"},
             "positions":[{"id":1,"x":-912.7,"y":1795.1,"type":"teleport","move_mode":"walk"},
                          {"id":2,"x":-840.0,"y":1825.5,"type":"path","move_mode":"dash"}]}
            """;
            var badPath = Path.Combine(dir, "bad.json");
            File.WriteAllText(badPath, bad);
            File.WriteAllText(Path.Combine(dir, "good.json"), good);

            var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { badPath };
            var hit = CommissionPathMatcher.FindMatchingTask("餐品订单", new OpenCvSharp.Point2f(-838.2f, 1824.9f), "Teyvat", new[] { dir }, exclude);
            Assert.NotNull(hit);
            Assert.Equal("餐品订单-5", hit!.Info?.Name);
        }
        finally
        {
            Directory.Delete(dir, true);
            cfgProp.SetValue(null, prevCfg);
        }
    }

    [Fact]
    public void KnowledgeAlias_RudolfObjective_ResolvesToCommissionAndCityPath()
    {
        // 目标文本"与鲁道夫对话"经知识库别名解析为委托"惊喜大礼"
        var k = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, "与鲁道夫对话");
        Assert.NotNull(k);
        Assert.Equal("惊喜大礼", k!.Title);

        // 社区城市路径（蒙德城大教堂）可被标题命中
        var candidates = new List<CommissionPathMatcher.PathCandidate>
        {
            new("蒙德城__去往蒙德大教堂.json", "惊喜大礼-蒙德城-1", "Teyvat", -700, 2300)
        };
        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "惊喜大礼", -685.9, 2355, "Teyvat");
        Assert.NotNull(hit);
    }

    [Fact]
    public void FindMatchingTask_LoadsRealCommunityFiles_IncludingBom_AndSkipsCorrupt()
    {
        var cfgProp = typeof(BetterGenshinImpact.Service.ConfigService).GetProperty("Config", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var prevCfg = cfgProp.GetValue(null);
        if (prevCfg is null) cfgProp.SetValue(null, new BetterGenshinImpact.Core.Config.AllConfig());
        var dir = Path.Combine(Path.GetTempPath(), "bgi-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const string body = """
            {"info":{"name":"惊喜大礼-蒙德城-1","type":"collect","map_name":"Teyvat","bgi_version":"0.45.0"},
             "positions":[{"id":1,"x":-685.1,"y":2355.0,"type":"teleport","move_mode":"walk"},
                          {"id":2,"x":-686.0,"y":2354.0,"type":"target","move_mode":"walk"}]}
            """;
            // 带 BOM 副本（社区真实文件常见）与正常副本，均应被加载
            File.WriteAllText(Path.Combine(dir, "bom.json"), body, new System.Text.UTF8Encoding(true));
            File.WriteAllText(Path.Combine(dir, "normal.json"), body, new System.Text.UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "corrupt.json"), "{ not json");

            var hit = CommissionPathMatcher.FindMatchingTask("惊喜大礼", new OpenCvSharp.Point2f(-686f, 2354f), "Teyvat", new[] { dir });
            Assert.NotNull(hit);
            Assert.True(hit!.Positions.Count > 0);
        }
        finally { Directory.Delete(dir, true); cfgProp.SetValue(null, prevCfg); }
    }

    [Fact]
    public void FindMatchingTask_MarjorieObjective_PicksMarjorieFile_NotCathedral()
    {
        var cfgProp = typeof(BetterGenshinImpact.Service.ConfigService).GetProperty("Config", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var prevCfg = cfgProp.GetValue(null);
        if (prevCfg is null) cfgProp.SetValue(null, new BetterGenshinImpact.Core.Config.AllConfig());
        var dir = Path.Combine(Path.GetTempPath(), "bgi-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string MakePath(string name, double x, double y) =>
                $$"""{"info":{"name":"{{name}}","map_name":"Teyvat"},"positions":[{"x":{{x}},"y":{{y}},"type":"target"}]}""";
            File.WriteAllText(Path.Combine(dir, "cathedral.json"), MakePath("惊喜大礼-蒙德城-1", -685.1, 2355.0));
            File.WriteAllText(Path.Combine(dir, "marjorie.json"), MakePath("惊喜大礼-蒙德城-2", -905.5, 2247.5));

            // 目标玛乔丽带少量偏差，必须选玛乔丽文件而非容差内的教堂文件
            var hit = CommissionPathMatcher.FindMatchingTask("惊喜大礼", new OpenCvSharp.Point2f(-903f, 2245f), "Teyvat", new[] { dir });
            Assert.NotNull(hit);
            Assert.Equal("marjorie.json", hit!.FileName);
        }
        finally { Directory.Delete(dir, true); cfgProp.SetValue(null, prevCfg); }
    }

    [Fact]
    public void CommissionPathMatcher_PicksClosestEndpoint_NotStaleNpcPath()
    {
        // 鲁道夫(-685,2355)与玛乔丽(-905,2247)相距~244；目标为玛乔丽时必须选玛乔丽路径，而非容差内的鲁道夫路径
        var candidates = new List<CommissionPathMatcher.PathCandidate>
        {
            new("蒙德城__去往蒙德大教堂.json", "惊喜大礼-蒙德城-1", "Teyvat", -685.1, 2355.0),
            new("蒙德城__惊喜大礼-1.json", "惊喜大礼-蒙德城-1", "Teyvat", -905.5, 2247.5)
        };
        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "惊喜大礼", -905.5, 2247.5, "Teyvat");
        Assert.NotNull(hit);
        Assert.Equal("蒙德城__惊喜大礼-1.json", hit!.FilePath);
    }

    [Fact]
    public void CommissionPathMatcher_TitleMatch_RelaxedTo250_CoordinateOnlyStill35()
    {
        var candidates = new List<CommissionPathMatcher.PathCandidate>
        {
            new("a.json", "持盾的危机-千风神殿-1", "Teyvat", -1737.9, 2179)
        };
        // 大地图中心与路径终点偏差 150：标题命中放宽到 250 应命中
        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "持盾的危机", -1737.5, 2329, "Teyvat");
        Assert.NotNull(hit);
        // 无标题纯坐标 150 > 35 应拒
        Assert.Null(CommissionPathMatcher.MatchBestCandidate(candidates, null, -1737.5, 2329, "Teyvat"));
    }

    [Fact]
    public void Fallback_AllCandidatesFailed_DoesNotTeleportToFailedPoint()
    {
        var obs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("消灭所有魔物 0/5", 500, 0.5, 0.4),
            LastTool = "read_commissions",
            LastToolCode = "ok",
            NearbyTeleports =
            [
                new TeleportCandidateSummary(0, "a", "锚点A", "蒙德", 0, 0, 200, "北 200", true),
                new TeleportCandidateSummary(1, "b", "锚点B", "蒙德", 0, 0, 300, "东 300", true)
            ]
        };
        var d = SmartFallbackPolicy.Decide(obs);
        Assert.NotNull(d);
        Assert.NotEqual("teleport_near_objective", d!.Tool);
    }

    [Fact]
    public void MapBearingAndCandidateTeleportSelection_SkipsFailedWaypointAndFallsBackOnFailedExplicit()
    {
        // 原神坐标系：+Y 向北，+X 向西
        Assert.StartsWith("正北", GameObserver.FormatBearing(0, 0, 0, 100));
        Assert.StartsWith("正西", GameObserver.FormatBearing(0, 0, 100, 0));
        Assert.StartsWith("正东", GameObserver.FormatBearing(0, 0, -100, 0));

        var points = new[]
        {
            new GiTpPosition { Id = "tp_river_wrong_bank", Name = "对岸锚点", Country = "蒙德", Position = [100, 0, 0], TranPosition = [100, 0, 0] },
            new GiTpPosition { Id = "tp_same_bank", Name = "同岸高处锚点", Country = "蒙德", Position = [-150, 0, 0], TranPosition = [-150, 0, 0] }
        };
        var failed = new HashSet<string>(StringComparer.Ordinal) { "tp_river_wrong_bank" };
        var summaries = TeleportNearObjectiveSkill.BuildCandidateSummaries(points, 0, 0, failed);

        var autoPick = TeleportNearObjectiveSkill.SelectCandidateTeleport(summaries, -1);
        Assert.NotNull(autoPick);
        Assert.Equal("tp_same_bank", autoPick!.Id);

        // 显式请求已受阻候选时确定性回退到未受阻候选，避免重复传送走不通的点
        var explicitPick = TeleportNearObjectiveSkill.SelectCandidateTeleport(summaries, 0);
        Assert.Equal("tp_same_bank", explicitPick!.Id);

        // 地形受阻时自动标记当前传送点并推荐下一个未失败候选点
        var session = new SmartSkillSession { LastTeleportId = "tp_same_bank" };
        session.CandidateTeleports.AddRange(summaries);
        var hint = WalkTowardObjectiveSkill.MarkCurrentTeleportBlockedAndBuildHint(session, 120, 118);
        Assert.Contains("tp_same_bank", session.FailedTeleportIds);
        Assert.NotEmpty(hint);
    }

    [Fact]
    public void AutoFightSkill_EnablesOverworldTargetingAndGatesDistanceAndReposition()
    {
        var cfg = new AutoFightConfig
        {
            EnableCombatTargeting = false
        };
        cfg.FinishDetectConfig.RotateFindEnemyEnabled = false;

        // AutoFightParam 基类依赖全局配置根获取游戏语言；单元测试环境未初始化 DI，这里兜底注入默认配置
        if (ConfigService.Config == null)
        {
            typeof(ConfigService).GetProperty(nameof(ConfigService.Config))!.SetValue(null, new AllConfig());
        }

        var param = SmartAutoFightSkill.BuildOverworldFightParam("根据队伍自动选择", cfg, 18);
        Assert.True(param.EnableCombatTargeting);
        Assert.True(param.FinishDetectConfig.RotateFindEnemyEnabled);
        Assert.True(param.FightFinishDetectEnabled);
        Assert.Equal(cfg.PickDropsAfterFightEnabled, param.PickDropsAfterFightEnabled);
        Assert.Equal(18, param.Timeout);

        Assert.True(SmartAutoFightSkill.ShouldPreApproach(22.0, 14.0));
        Assert.False(SmartAutoFightSkill.ShouldPreApproach(9.0, 14.0));

        // 内部判结束但第二座哨塔仍在 16m 外 -> 应触发自动跟进
        Assert.True(SmartAutoFightSkill.ShouldRepositionAfterSlice(true, false, false, 16.0, 10.0));
        // 距离很近（5m）打完收工 -> 不再无谓跟进
        Assert.False(SmartAutoFightSkill.ShouldRepositionAfterSlice(true, false, false, 5.0, 10.0));
        // 分片超时且进度停滞且目标在 18m 外 -> 应触发自动跟进
        Assert.True(SmartAutoFightSkill.ShouldRepositionAfterSlice(true, true, true, 18.0, 14.0));
    }

    [Fact]
    public void LivePerceptionBus_PublishesMotionAndHazardForReflexGate()
    {
        var now = DateTimeOffset.UtcNow;
        var bus = new LivePerceptionBus(new SmartSkillSession());

        // 眼睛直接产出运动状态/水/悬崖/标记Y，供手 10Hz 反射
        bus.PublishVisionUpdate(SmartUiState.MainUi, false, 960, 1920, now,
            MotionStatus.Fly, true, false, 300, true);
        var snap = bus.Latest;
        Assert.Equal(MotionStatus.Fly, snap.Motion);
        Assert.True(snap.WaterAhead);
        Assert.False(snap.VoidAhead);
        Assert.Equal(300, snap.MarkerCenterY);
        Assert.True(snap.EnemyVisible);

        // 离开主界面清空危险/运动/敌人，避免过时反射
        bus.PublishVisionUpdate(SmartUiState.Talk, false, null, 1920, now, MotionStatus.Fly, true, true, 300, true);
        Assert.Equal(MotionStatus.Normal, bus.Latest.Motion);
        Assert.False(bus.Latest.WaterAhead);
        Assert.False(bus.Latest.VoidAhead);
        Assert.Null(bus.Latest.MarkerCenterY);
        Assert.False(bus.Latest.EnemyVisible);
    }

    [Fact]
    public void LivePerceptionBus_AndOverworldWaypointFilter_AndDownhillMarkerContinuity()
    {
        // 1. 后台实时感知总线：视觉快环与异步 OCR 原子合并，离开主界面自动清空过时 F/标记
        var now = DateTimeOffset.UtcNow;
        var session = new SmartSkillSession();
        var bus = new LivePerceptionBus(session);
        bus.PublishVisionUpdate(SmartUiState.MainUi, true, 960, 1920, now);
        bus.PublishOcrUpdate(new TrackerObservation("与莎拉对话", 46, null, null), new MapCoordinate(-870, 2270), now);

        var snap = bus.Latest;
        Assert.Equal(SmartUiState.MainUi, snap.UiState);
        Assert.True(snap.InteractionPromptVisible);
        Assert.Equal(46, snap.Tracker?.DistanceMeters);
        Assert.Equal(-870, snap.PlayerPosition?.X);
        Assert.True(snap.IsVisionFresh(TimeSpan.FromSeconds(1), now));
        Assert.True(snap.IsOcrFresh(TimeSpan.FromSeconds(1), now));

        // 单帧 Unknown 波动（如技能特效遮挡派蒙）应保留已有 OCR 追踪，避免误清空
        bus.PublishVisionUpdate(SmartUiState.Unknown, false, null, 1920, now);
        Assert.Equal(46, bus.Latest.Tracker?.DistanceMeters);
        Assert.True(bus.Latest.IsOcrFresh(TimeSpan.FromSeconds(1), now));

        // 明确切到对话界面时同步清空 Tracker 与 OcrUpdatedUtc，杜绝“新鲜的 null”
        bus.PublishVisionUpdate(SmartUiState.Talk, true, 960, 1920, now);
        Assert.Equal(SmartUiState.Talk, bus.Latest.UiState);
        Assert.False(bus.Latest.InteractionPromptVisible);
        Assert.Null(bus.Latest.MarkerCenterX);
        Assert.Null(bus.Latest.Tracker);
        Assert.False(bus.Latest.IsOcrFresh(TimeSpan.FromSeconds(1), now));

        // 2. 候选传送点优先过滤秘境，保留大世界锚点与七天神像
        var rawPoints = new[]
        {
            new GiTpPosition { Id = "d1", Name = "待解「弈局」", Type = "BlessDomain", Position = [0, 0, 0] },
            new GiTpPosition { Id = "wp1", Name = "风起地锚点", Type = "TeleportWaypoint", Position = [10, 0, 10] },
            new GiTpPosition { Id = "g1", Name = "七天神像", Type = "Goddess", Position = [20, 0, 20] }
        };
        var filtered = TeleportNearObjectiveSkill.FilterOverworldWaypoints(rawPoints, 5);
        Assert.Equal(["wp1", "g1"], filtered.Select(p => p.Id).ToArray());

        // 3. 下坡紫标短暂沉底但距离未反增时短时续跑；超时或距离拉大（跑过头）立即停步
        Assert.True(WalkTowardObjectiveSkill.ShouldKeepRunningWhenMarkerBrieflyLost(true, 500, 189, 173, 173));
        Assert.False(WalkTowardObjectiveSkill.ShouldKeepRunningWhenMarkerBrieflyLost(true, 1900, 189, 173, 173));
        Assert.False(WalkTowardObjectiveSkill.ShouldKeepRunningWhenMarkerBrieflyLost(true, 500, 189, 178, 173));
        Assert.False(WalkTowardObjectiveSkill.ShouldKeepRunningWhenMarkerBrieflyLost(false, 500, 189, 173, 173));
    }

    [Fact]
    public void SmartDailyCommissionTask_ResolveBudget_UsesPositiveValuesOrFallsBackToAbsoluteDefaults()
    {
        var configured = SmartDailyCommissionTask.ResolveBudget(new SmartTaskConfig { MaxMinutes = 30, MaxLlmCalls = 50 });
        Assert.Equal((30, 50), configured);

        // 0 / 负数不再表示“无限”，统一回退到默认绝对上限，避免任务无限运行或无限调用 LLM
        var fallback = SmartDailyCommissionTask.ResolveBudget(new SmartTaskConfig { MaxMinutes = 0, MaxLlmCalls = -1 });
        Assert.Equal((SmartDailyCommissionTask.DefaultMaxMinutes, SmartDailyCommissionTask.DefaultMaxLlmCalls), fallback);
    }

    [Fact]
    public void WalkTowardObjectiveSkill_TerrainBlocked_MarksLastTeleportUnconditionally()
    {
        var session = new SmartSkillSession { LastTeleportId = "tp1" };
        session.CandidateTeleports.Add(new TeleportCandidateSummary(0, "tp1", "锚点1", "蒙德", 10, 20, 30, "北", false));

        // 地形受阻时无条件标记最近传送点（即使距离 OCR 缺失），避免回退选回同点死循环
        WalkTowardObjectiveSkill.MarkCurrentTeleportBlockedAndBuildHint(session, null, null);
        Assert.Contains("tp1", session.FailedTeleportIds);
        Assert.True(session.CandidateTeleports[0].Failed);
    }

    /// <summary>
    /// 追踪进度解析：取首个 “已完成/总数”，总数为 0 或缺失视为无进度。
    /// </summary>
    [Theory]
    [InlineData("丘丘人的一小步 消灭所有魔物 3/8", 3, 8)]
    [InlineData("消灭所有魔物7/8", 7, 8)]
    [InlineData("消灭所有魔物 8 / 8", 8, 8)]
    public void TrackerReader_ParseProgress_ReadsCurrentAndTotal(string text, int current, int total)
    {
        Assert.Equal((current, total), TrackerReader.ParseProgress(text));
    }

    /// <summary>
    /// 没有进度或总数为 0 时不返回进度。
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("前往目标 394m")]
    [InlineData("进度 0/0")]
    public void TrackerReader_ParseProgress_ReturnsNullWhenMissing(string? text)
    {
        Assert.Null(TrackerReader.ParseProgress(text));
    }

    /// <summary>
    /// 战斗类目标进度未满时视为未完成；满进度或非战斗类不算。
    /// </summary>
    [Fact]
    public void TrackerReader_IsCombatProgressIncomplete_OnlyForUnfinishedCombat()
    {
        Assert.True(TrackerReader.IsCombatProgressIncomplete(new TrackerObservation("丘丘人的一小步 消灭所有魔物 7/8", null, null, null)));
        Assert.False(TrackerReader.IsCombatProgressIncomplete(new TrackerObservation("丘丘人的一小步 消灭所有魔物 8/8", null, null, null)));
        Assert.False(TrackerReader.IsCombatProgressIncomplete(null));
    }

    /// <summary>
    /// 进入委托区域圈后追踪栏无距离：战斗类判定为已在圈内；有距离则不是。
    /// </summary>
    [Fact]
    public void WalkTowardObjective_IsInsideObjectiveArea_RequiresCombatTextWithoutDistance()
    {
        Assert.True(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("消灭所有魔物 0/8", null, null, null)));
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("消灭所有魔物 0/8 48m", 48, null, null)));
        // 挑战进行中但紫色标记仍可见（如移动中的史莱姆气球）时不能判定已在圈内，必须继续追着标记走
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("摧毁史莱姆气球 中断挑战", null, 0.5, 0.4)));
        // 挑战进行中标记缺失属于检测漏帧，不能判定为已进圈而停止追击气球
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("摧毁史莱姆气球 中断挑战", null, null, null)));
        // 固定场地挑战标记消失后可以判定进圈，避免环视 360° 后误报 lost_marker
        Assert.True(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("击退所有敌人 中断挑战", null, null, null)));
        // 追击类挑战即使有距离也必须继续追标记
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("摧毁史莱姆气球 12m", 12, 0.5, 0.3)));
        // 限时跑酷/倒计时挑战（含“消灭魔物会获得额外时间”）绝不能被误判为战斗圈而拒走
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("剩余时间：29秒 消灭魔物会获得额外时间", null, null, null)));
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(new TrackerObservation("剩余时间：44秒 消灭魔物会获得额外时间 中断挑战", null, null, null)));
        Assert.False(WalkTowardObjectiveSkill.IsInsideObjectiveArea(null));
    }

    /// <summary>
    /// 跑酷/限时类路径大地图标在起点（首个 target 点）而非末点：即使标题失配，起点距目标 ≤35m 也必须命中。
    /// </summary>
    [Theory]
    [InlineData("极速前进")]
    [InlineData("圆滚滚的易爆品")]
    public void CommissionPathMatcher_MatchesStartTargetPoint_WhenEndPointIsFar(string title)
    {
        var candidates = new List<CommissionPathMatcher.PathCandidate>
        {
            new(
                @"D:\paths\极速前进-苍风高地-1.json",
                "极速前进-苍风高地-1",
                "Teyvat",
                TargetX: -562.89,
                TargetY: 1957.03,
                HasTeleportStart: true,
                StartTargetX: -605.33,
                StartTargetY: 1885.12)
        };

        var matched = CommissionPathMatcher.MatchBestCandidate(candidates, title, -606.6, 1884.7, "Teyvat");

        Assert.NotNull(matched);
        Assert.Equal("极速前进-苍风高地-1", matched!.Name);
    }

    /// <summary>
    /// 旧委托切到另一条内置委托（如易爆品 → 极速前进）或看到“任务完成”时，应清空旧标题/知识库/导航缓存。
    /// </summary>
    [Fact]
    public void GameObserver_SyncSessionCommissionContext_ResetsOnCommissionSwitchOrCompletion()
    {
        var kb = new CommissionKnowledgeBase();
        var session = new SmartSkillSession
        {
            ActiveCommissionTitle = "圆滚滚的易爆品",
            ActiveCommissionKnowledge = kb.ResolveLocalOrFallback("圆滚滚的易爆品", "消灭所有魔物 0/8"),
            ActivePlaybookSummary = "旧攻略摘要",
            ObjectiveWorldPosition = new MapCoordinate(-545, 2610, "Teyvat"),
            LastTeleportId = "tp-old"
        };
        session.FailedTeleportIds.Add("tp-old");
        session.FailedPathFiles.Add("old-path.json");

        // 切换到极速前进：旧状态清空并更新为极速前进
        GameObserver.SyncSessionCommissionContext(session, kb, "极速前进 在限定时间内抵达终点");

        Assert.Equal("极速前进", session.ActiveCommissionTitle);
        Assert.Equal("极速前进", session.ActiveCommissionKnowledge?.Title);
        Assert.Equal(CommissionCategory.TimedChallenge, session.ActiveCommissionKnowledge?.Category);
        Assert.Equal(string.Empty, session.ActivePlaybookSummary);
        Assert.Null(session.ObjectiveWorldPosition);
        Assert.Null(session.LastTeleportId);
        Assert.Empty(session.FailedTeleportIds);
        Assert.Empty(session.FailedPathFiles);

        // 含未完成进度的“任务完成 0/1”不能误清当前委托状态
        session.ActiveCommissionTitle = "极速前进";
        session.ActiveCommissionKnowledge = kb.ResolveLocalOrFallback("极速前进", "极速前进");
        session.ObjectiveWorldPosition = new MapCoordinate(-606.6, 1884.7, "Teyvat");
        GameObserver.SyncSessionCommissionContext(session, kb, "任务完成 0/1");
        Assert.Equal("极速前进", session.ActiveCommissionTitle);
        Assert.NotNull(session.ObjectiveWorldPosition);

        // 看到“任务完成”：全部清空
        GameObserver.SyncSessionCommissionContext(session, kb, "极速前进 任务完成");

        Assert.Equal(string.Empty, session.ActiveCommissionTitle);
        Assert.Null(session.ActiveCommissionKnowledge);
        Assert.Null(session.ObjectiveWorldPosition);
    }

    /// <summary>
    /// 精确踩点模式到达阈值为 0.5m；限时挑战起点识别区分“未开始”与“倒计时中”。
    /// </summary>
    [Fact]
    public void WalkTowardObjective_ExactReachThresholdAndTimedChallengeStart()
    {
        Assert.Equal(0.5, WalkTowardObjectiveSkill.ResolveArriveThreshold(stopOnF: false, exactReach: true));
        Assert.Equal(0.5, WalkTowardObjectiveSkill.ResolveArriveThreshold(stopOnF: true, exactReach: true));
        Assert.Equal(2.0, WalkTowardObjectiveSkill.ResolveArriveThreshold(stopOnF: true, exactReach: false));
        Assert.Equal(5.0, WalkTowardObjectiveSkill.ResolveArriveThreshold(stopOnF: false, exactReach: false));

        Assert.True(WalkTowardObjectiveSkill.IsTimedChallengeStart("极速前进 在限定时间内抵达终点 2m"));
        Assert.False(WalkTowardObjectiveSkill.IsTimedChallengeStart("在限定时间内抵达终点 剩余时间：38秒"));
        Assert.False(WalkTowardObjectiveSkill.IsTimedChallengeStart("消灭所有魔物 3/8"));
    }

    /// <summary>
    /// 涉水放行判定：湖边喂鸭子/播撒小麦等明确水域任务放行，普通战斗不放行。
    /// </summary>
    [Fact]
    public void WalkTowardObjective_IsWaterTraversalAllowed_MatchesWaterCommissionsOnly()
    {
        Assert.True(WalkTowardObjectiveSkill.IsWaterTraversalAllowed("去湖边播撒小麦 45m", "鸽子、鸭子、小孩子"));
        Assert.True(WalkTowardObjectiveSkill.IsWaterTraversalAllowed("喂鸭子", null));
        Assert.False(WalkTowardObjectiveSkill.IsWaterTraversalAllowed("消灭所有魔物 0/5", "邪恶的扩张"));
    }

    /// <summary>
    /// 见敌急刹判定：拆塔类委托距目标 >10m 时忽略杂兵血条，常规战斗 ≤22m 触发，倒计时中绝不急刹。
    /// </summary>
    [Fact]
    public void WalkTowardObjective_ShouldInterruptForVisibleEnemy_RespectsCategoryAndCountdown()
    {
        Assert.False(WalkTowardObjectiveSkill.ShouldInterruptForVisibleEnemy("摧毁丘丘人哨塔 1/2 39m", CommissionCategory.DestroyStructure, 39));
        Assert.False(WalkTowardObjectiveSkill.ShouldInterruptForVisibleEnemy("摧毁丘丘人哨塔 1/2 14m", CommissionCategory.DestroyStructure, 14));
        Assert.True(WalkTowardObjectiveSkill.ShouldInterruptForVisibleEnemy("摧毁丘丘人哨塔 1/2 8m", CommissionCategory.DestroyStructure, 8));
        Assert.True(WalkTowardObjectiveSkill.ShouldInterruptForVisibleEnemy("消灭所有魔物 0/5 15m", CommissionCategory.Combat, 15));
        Assert.False(WalkTowardObjectiveSkill.ShouldInterruptForVisibleEnemy("极速前进 在限定时间内抵达终点 8m", CommissionCategory.Combat, 8));
        Assert.False(WalkTowardObjectiveSkill.ShouldInterruptForVisibleEnemy("剩余时间：36秒 消灭魔物会获得额外时间", CommissionCategory.Combat, 8));
    }

    /// <summary>
    /// 罗盘转角计算：覆盖东/南/西/北四象限、跨 ±180° 最短转向、跨地图返回 null、距目标 &lt;3m 返回 null。
    /// </summary>
    [Theory]
    // 游戏坐标 +X 向西 / +Y 向北：从 (0,0) 到 (-20,0) 是正东（bearing=0°）
    [InlineData(0, 0, -20, 0, 0f, 0)]
    [InlineData(0, 0, -20, 0, -30f, 30)]
    // 正南 (0,-20) → bearing=90°；镜头朝 0°（东）时目标在右手 90°
    [InlineData(0, 0, 0, -20, 0f, 90)]
    // 正西 (20,0) → bearing=180°；镜头朝 170° 时最短向右转 10°，朝 -170° 时最短向左转 -10°
    [InlineData(0, 0, 20, 0, 170f, 10)]
    [InlineData(0, 0, 20, 0, -170f, -10)]
    // 正北 (0,20) → bearing=-90°；镜头朝 0°（东）时目标在左手 -90°
    [InlineData(0, 0, 0, 20, 0f, -90)]
    public void WalkTowardObjective_ComputeCompassTurnDegrees_FourDirectionsAndWrapAround(
        double px, double py, double ox, double oy, float cameraAngle, double expectedTurn)
    {
        var turn = WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(
            new MapCoordinate(px, py, "Teyvat"),
            new MapCoordinate(ox, oy, "Teyvat"),
            cameraAngle);

        Assert.NotNull(turn);
        Assert.Equal(expectedTurn, turn!.Value, 3);
    }

    /// <summary>
    /// 罗盘转角边界：跨地图、任一参数缺失或距目标不足 3m 时返回 null。
    /// </summary>
    [Fact]
    public void WalkTowardObjective_ComputeCompassTurnDegrees_ReturnsNullWhenInvalidOrTooClose()
    {
        Assert.Null(WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(
            new MapCoordinate(0, 0, "Teyvat"),
            new MapCoordinate(20, 0, "Enkanomiya"),
            0f));
        Assert.Null(WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(
            new MapCoordinate(0, 0, "Teyvat"),
            new MapCoordinate(2, 1, "Teyvat"),
            0f));
        Assert.Null(WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(
            new MapCoordinate(0, 0, "Teyvat"),
            new MapCoordinate(20, 0, "Teyvat"),
            null));
    }

    /// <summary>
    /// 罗盘鼠标移动量换算：覆盖 ±6° 死区、最小步长、最大钳制与左右符号。
    /// </summary>
    [Fact]
    public void WalkTowardObjective_ComputeCompassMouseMoveX_DeadzoneAndClamp()
    {
        Assert.Equal(0, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(5.0, 1.0));
        Assert.Equal(0, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(-5.0, 1.0));
        // dpiScale 有 0.5 下限保护：6.0 * 5.0 * 0.5 = 15
        Assert.Equal(15, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(6.0, 0.2));
        Assert.Equal(-15, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(-6.0, 0.2));
        Assert.Equal(420, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(170.0, 1.0));
        Assert.Equal(-420, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(-170.0, 1.0));
        // NaN / 非正数 DPI 安全防护：绝不能转成 int.MinValue → -420 反向满速左旋
        Assert.Equal(0, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(double.NaN, 1.0));
        Assert.Equal(30, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(6.0, double.NaN));
        Assert.Equal(30, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(6.0, 0.0));
        Assert.Equal(30, WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(6.0, -1.0));
    }

    /// <summary>
    /// 相对镜头方向提示文案：覆盖正前方、右前方、正左侧、正后方。
    /// </summary>
    [Fact]
    public void GameObserver_FormatRelativeDirection_ProducesClearChineseCue()
    {
        var origin = new MapCoordinate(0, 0, "Teyvat");
        var east = new MapCoordinate(-20, 0, "Teyvat");

        Assert.Contains("正前方", GameObserver.FormatRelativeDirection(origin, east, 0f));
        Assert.Contains("右前方", GameObserver.FormatRelativeDirection(origin, east, -40f));
        Assert.Contains("正左侧", GameObserver.FormatRelativeDirection(origin, east, 90f));
        Assert.Contains("正后方", GameObserver.FormatRelativeDirection(origin, east, 175f));
    }

    /// <summary>
    /// 感知总线原子快照：主界面发布 CameraAngle，单帧 Unknown 保留前值，明确离开主界面清空为 null。
    /// </summary>
    [Fact]
    public void LivePerceptionBus_PublishVisionUpdate_PropagatesAndClearsCameraAngle()
    {
        var bus = new LivePerceptionBus(new SmartSkillSession());
        var t0 = DateTimeOffset.UtcNow;

        bus.PublishVisionUpdate(SmartUiState.MainUi, false, null, 1920, t0, cameraAngle: 42.5f);
        Assert.Equal(42.5f, bus.Latest.CameraAngle);

        bus.PublishVisionUpdate(SmartUiState.Unknown, false, null, 1920, t0.AddMilliseconds(90), cameraAngle: null);
        Assert.Equal(42.5f, bus.Latest.CameraAngle);

        // 连续 3 帧 Unknown 后同步清空 CameraAngle
        bus.PublishVisionUpdate(SmartUiState.Unknown, false, null, 1920, t0.AddMilliseconds(180), cameraAngle: null);
        bus.PublishVisionUpdate(SmartUiState.Unknown, false, null, 1920, t0.AddMilliseconds(270), cameraAngle: null);
        Assert.Null(bus.Latest.CameraAngle);

        // 回到主界面后单帧 OCR 漏读（null）应保留上次有效 Tracker
        bus.PublishVisionUpdate(SmartUiState.MainUi, false, null, 1920, t0.AddMilliseconds(360), cameraAngle: 15f);
        var tracker = new TrackerObservation("消灭所有魔物 2/5", 12, null, null);
        bus.PublishOcrUpdate(tracker, new MapCoordinate(10, 20), t0.AddMilliseconds(400));
        bus.PublishOcrUpdate(null, null, t0.AddMilliseconds(750));
        Assert.Equal("消灭所有魔物 2/5", bus.Latest.Tracker?.Text);

        bus.PublishVisionUpdate(SmartUiState.BigMap, false, null, 1920, t0.AddMilliseconds(800), cameraAngle: null);
        Assert.Null(bus.Latest.CameraAngle);
    }

    [Fact]
    public void GameObserver_PendingCompletedTitle_RecordsOldCommissionWithoutBlockingNewAutoTracked()
    {
        var session = new SmartSkillSession
        {
            MarkerMode = QuestMarkerMode.CommissionPurple,
            ActiveCommissionTitle = "圆滚滚的易爆品",
            ActiveCommissionKnowledge = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, "圆滚滚的易爆品")
        };
        var kb = new CommissionKnowledgeBase();

        // 模拟游戏在打完后自动切追踪到「极速前进」
        GameObserver.SyncSessionCommissionContext(session, kb, "极速前进 在限定时间内抵达终点 327m");
        Assert.Equal("圆滚滚的易爆品", session.PendingCompletedCommissionTitle);
        Assert.Equal("极速前进", session.ActiveCommissionTitle);

        // 模拟委托完成瞬间闪出「任务完成」字样
        session.ActiveCommissionTitle = "说到做到";
        session.ActiveCommissionKnowledge = null;
        GameObserver.SyncSessionCommissionContext(session, kb, "说到做到！ 任务完成");
        Assert.Equal("说到做到", session.PendingCompletedCommissionTitle);
        Assert.Equal(string.Empty, session.ActiveCommissionTitle);
    }

    [Fact]
    public void CommissionPathMatcher_ContinuationSegments_RejectsFarBranchAndPicksClosestEndpoint()
    {
        var candidates = new[]
        {
            new CommissionPathMatcher.PathCandidate(
                @"C:\paths\说到做到-山腰.json",
                "说到做到-山腰",
                "Teyvat",
                TargetX: -1450.0,
                TargetY: 1920.0,
                HasTeleportStart: false,
                StartTargetX: -1088.0,
                StartTargetY: 1769.0,
                StartX: -1088.0,
                StartY: 1769.0),
            new CommissionPathMatcher.PathCandidate(
                @"C:\paths\说到做到-山脚.json",
                "说到做到-山脚",
                "Teyvat",
                TargetX: -1195.0,
                TargetY: 1640.0,
                HasTeleportStart: false,
                StartTargetX: -1088.0,
                StartTargetY: 1769.0,
                StartX: -1088.0,
                StartY: 1769.0)
        };

        // 玩家刚和查耶维奇对话完，真实目标在 (-1190, 1645)；应拒绝偏 394m 的山腰分支并选中终点更近的山脚
        var hit = CommissionPathMatcher.MatchBestCandidate(candidates, "说到做到", -1190.0, 1645.0, playerX: -1087.5, playerY: 1768.8);
        Assert.NotNull(hit);
        Assert.Equal("说到做到-山脚", hit!.Name);
    }

    [Fact]
    public void BuildPathMatchTitles_DoesNotMixOtherCommissionsWhenActiveOrKnowledgeResolved()
    {
        var list = new CommissionList(
            true,
            2,
            4,
            [
                new CommissionEntry(0, "极速前进", "极速前进"),
                new CommissionEntry(1, "圆滚滚的易爆品", "圆滚滚的易爆品")
            ],
            "每日委托奖励 2/4");

        // 已有活跃标题「极速前进」时不得把候选中的「圆滚滚的易爆品」混入路径匹配
        var withActive = TeleportNearObjectiveSkill.BuildPathMatchTitles("极速前进", "在限定时间内抵达终点 327m", list);
        Assert.Equal(["极速前进"], withActive);

        // 无活跃标题与知识库命中时才回退今日候选，且排除已完成/不可追踪委托
        var untrackable = new HashSet<string>(StringComparer.Ordinal) { SmartSkillSession.NormalizeCommissionName("圆滚滚的易爆品") };
        var fallback = TeleportNearObjectiveSkill.BuildPathMatchTitles(null, "未知追踪文本 50m", list, untrackable);
        Assert.Equal(["极速前进"], fallback);
    }

    [Fact]
    public void CommissionPathMatcher_DiscoverSequentialCombatStages_FindsStagesInOrder_AndMatchesParentDirTitle()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi_seq_stages_{Guid.NewGuid():N}");
        var commissionDir = Path.Combine(tempRoot, "极速前进");
        Directory.CreateDirectory(commissionDir);
        try
        {
            var namedMain = Path.Combine(commissionDir, "极速前进-苍风高地-1.json");
            var rawMain = Path.Combine(commissionDir, "苍风高地-1___path.json");
            var stage2 = Path.Combine(commissionDir, "苍风高地-1__二次战斗寻路.json");
            var stage3 = Path.Combine(commissionDir, "苍风高地-1__三次战斗寻路.json");
            var stage4 = Path.Combine(commissionDir, "苍风高地-1__四次战斗寻路.json");
            foreach (var f in new[] { namedMain, rawMain, stage2, stage3, stage4 })
            {
                File.WriteAllText(f, "{}");
            }

            var fromNamed = CommissionPathMatcher.DiscoverSequentialCombatStages(namedMain);
            Assert.Equal([stage2, stage3, stage4], fromNamed);

            var fromRaw = CommissionPathMatcher.DiscoverSequentialCombatStages(rawMain);
            Assert.Equal([stage2, stage3, stage4], fromRaw);

            // 续段自身不再向下发现
            Assert.Empty(CommissionPathMatcher.DiscoverSequentialCombatStages(stage2));

            // 父目录名「极速前进」应能匹配到文件名不含标题的 苍风高地-1___path.json
            var hit = CommissionPathMatcher.MatchBestCandidate(
                [new CommissionPathMatcher.PathCandidate(rawMain, "路线", "Teyvat", -562.9, 1957.0, HasTeleportStart: true, StartTargetX: -605.3, StartTargetY: 1885.1)],
                "极速前进",
                -606.6,
                1884.7,
                "Teyvat");
            Assert.NotNull(hit);
            Assert.Equal(rawMain, hit!.FilePath);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task SmartAgentLoop_WhenOnlyStuckCommissionRemainsAfterAlreadyCompleted_StopsImmediately()
    {
        var loop = new SmartAgentLoop(new SmartAgentLimits(MaxLlmCalls: 10, MaxMinutes: 0, LlmTimeoutSeconds: 20, PlanOnly: false), NullLogger.Instance);
        var commissions = new CommissionList(
            true,
            3,
            4,
            [
                new CommissionEntry(0, "极速前进", "极速前进"),
                new CommissionEntry(1, "冰凉凉的大团危机！", "冰凉凉的大团危机！"),
                new CommissionEntry(2, "圆滚滚的易爆品", "圆滚滚的易爆品")
            ],
            "每日委托奖励 3/4");
        var untrackable = new HashSet<string>(StringComparer.Ordinal);
        var trackAttempts = 0;

        var result = await loop.RunAsync(
            req => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = commissions,
                ActiveCommissionEntryName = "极速前进",
                UntrackableCommissions = [.. untrackable],
                StepsUsed = req.Steps,
                Tracker = new TrackerObservation("极速前进 在限定时间内抵达终点 92m", 92, 0.5, 0.5)
            },
            _ => Task.FromResult<(SmartDecision?, string?)>((
                new SmartDecision("walk_toward_objective", new JObject { ["seconds"] = 8 }, "重试"),
                "{\"tool\":\"walk_toward_objective\"}")),
            (d, _) =>
            {
                if (d.Tool == "walk_toward_objective")
                {
                    return Task.FromResult(new SmartToolResult(false, "timeout", "超时"));
                }
                if (d.Tool == "track_commission")
                {
                    trackAttempts++;
                    var idx = d.Args["index"]?.Value<int>() ?? -1;
                    var name = commissions.Entries.FirstOrDefault(e => e.Index == idx)?.Name;
                    if (name != null) untrackable.Add(SmartSkillSession.NormalizeCommissionName(name));
                    return Task.FromResult(new SmartToolResult(false, "already_completed", "已完成"));
                }
                return Task.FromResult(new SmartToolResult(true, "ok", "已读取"));
            },
            null,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Partial);
        Assert.Contains("均已卡滞或不可追踪", result.Message);
        Assert.Equal(2, trackAttempts);
        Assert.True(result.Steps <= 15);
    }

    [Fact]
    public void CommissionPathMatcher_DiscoverSequentialStages_CoversAllFourFamiliesAndSkipsBackups()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi_all_families_{Guid.NewGuid():N}");
        try
        {
            // 家族 B：固若金汤（编号续段 + 备份文件过滤）
            var dirB = Path.Combine(tempRoot, "固若金汤");
            Directory.CreateDirectory(dirB);
            var bMain = Path.Combine(dirB, "阿陀河谷-1___path.json");
            var bBackup = Path.Combine(dirB, "阿陀河谷-1___path.backup.json");
            var b2 = Path.Combine(dirB, "阿陀河谷-1__固若金汤-2.json");
            var b3 = Path.Combine(dirB, "阿陀河谷-1__固若金汤-3.json");
            var b4 = Path.Combine(dirB, "阿陀河谷-1__固若金汤-4.json");
            foreach (var f in new[] { bMain, bBackup, b2, b3, b4 })
            {
                File.WriteAllText(f, """{"info":{"name":"t","map_name":"Teyvat"},"positions":[{"x":1,"y":1,"type":"teleport"}]}""");
            }

            Assert.Equal([b2, b3, b4], CommissionPathMatcher.DiscoverSequentialStages(bMain, includeNumberedCombatStages: true).Select(s => s.FilePath));
            Assert.Empty(CommissionPathMatcher.DiscoverSequentialStages(bMain, includeNumberedCombatStages: false));
            Assert.Empty(CommissionPathMatcher.DiscoverSequentialStages(b2, includeNumberedCombatStages: true));
            Assert.Empty(CommissionPathMatcher.DiscoverSequentialStages(bBackup, includeNumberedCombatStages: true));

            // 家族 C：此路不通（-战斗段1..4）
            var dirC = Path.Combine(tempRoot, "此路不通");
            Directory.CreateDirectory(dirC);
            var c1 = Path.Combine(dirC, "苍风高地__此路不通-1-战斗段1.json");
            var c2 = Path.Combine(dirC, "苍风高地__此路不通-1-战斗段2.json");
            var c3 = Path.Combine(dirC, "苍风高地__此路不通-1-战斗段3.json");
            var c4 = Path.Combine(dirC, "苍风高地__此路不通-1-战斗段4.json");
            foreach (var f in new[] { c1, c2, c3, c4 }) File.WriteAllText(f, "{}");
            Assert.Equal([c2, c3, c4], CommissionPathMatcher.DiscoverSequentialStages(c1).Select(s => s.FilePath));
            Assert.Empty(CommissionPathMatcher.DiscoverSequentialStages(c2));

            // 家族 D：-战斗前 → -战斗后 & __战斗后寻路
            var dirD = Path.Combine(tempRoot, "趁鲜花气息逗留");
            Directory.CreateDirectory(dirD);
            var dBefore = Path.Combine(dirD, "蒙德城__趁鲜花气息逗留-4-战斗前.json");
            var dAfter = Path.Combine(dirD, "蒙德城__趁鲜花气息逗留-4-战斗后.json");
            File.WriteAllText(dBefore, "{}");
            File.WriteAllText(dAfter, "{}");
            Assert.Equal([dAfter], CommissionPathMatcher.DiscoverSequentialStages(dBefore).Select(s => s.FilePath));

            var dirD2 = Path.Combine(tempRoot, "测试委托");
            Directory.CreateDirectory(dirD2);
            var d2Main = Path.Combine(dirD2, "风起地-1___path.json");
            var d2After = Path.Combine(dirD2, "风起地-1__战斗后寻路.json");
            File.WriteAllText(d2Main, "{}");
            File.WriteAllText(d2After, "{}");
            Assert.Equal([d2After], CommissionPathMatcher.DiscoverSequentialStages(d2Main).Select(s => s.FilePath));

            // 家族 B 标点归一化兜底（目录去标点、文件名带标点）
            var dirBp = Path.Combine(tempRoot, "圆滚滚的大团骚乱");
            Directory.CreateDirectory(dirBp);
            var bpMain = Path.Combine(dirBp, "风起地-1___path.json");
            var bp2 = Path.Combine(dirBp, "风起地-1__圆滚滚的，大团骚乱-2.json");
            File.WriteAllText(bpMain, "{}");
            File.WriteAllText(bp2, "{}");
            Assert.Equal([bp2], CommissionPathMatcher.DiscoverSequentialStages(bpMain, includeNumberedCombatStages: true).Select(s => s.FilePath));

            // FindMatchingTask 跳过 .backup.json
            File.Delete(bMain);
            File.Delete(b2);
            File.Delete(b3);
            File.Delete(b4);
            Assert.Null(CommissionPathMatcher.FindMatchingTask("固若金汤", new OpenCvSharp.Point2f(1, 1), "Teyvat", [dirB]));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
