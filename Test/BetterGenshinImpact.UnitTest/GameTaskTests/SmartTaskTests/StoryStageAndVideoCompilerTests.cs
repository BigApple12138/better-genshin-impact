using System.IO;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GuideRoute.Files;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 主线阶段语义解析、确定性快反射及离线视频固化资产编译器的单元测试。
/// </summary>
public sealed class StoryStageAndVideoCompilerTests
{
    [Fact]
    public void StoryStageAnalyzer_ParsesTimeTalkCombatPuzzleAndCompleted()
    {
        var t1 = StoryStageAnalyzer.Analyze("等到次日 08:00~12:00");
        Assert.Equal(StoryStageKind.AdjustTime, t1.Kind);
        Assert.Equal(8, t1.TargetHour);
        Assert.Equal(0, t1.TargetMinute);

        var t2 = StoryStageAnalyzer.Analyze("等到夜晚");
        Assert.Equal(StoryStageKind.AdjustTime, t2.Kind);
        Assert.Equal(20, t2.TargetHour);

        var t3 = StoryStageAnalyzer.Analyze("等到次日");
        Assert.Equal(StoryStageKind.AdjustTime, t3.Kind);
        Assert.Equal(8, t3.TargetHour);

        var talk1 = StoryStageAnalyzer.Analyze("与纳西妲对话");
        Assert.Equal(StoryStageKind.Talk, talk1.Kind);
        Assert.Equal("纳西妲", talk1.TargetName);

        var talk2 = StoryStageAnalyzer.Analyze("向凯瑟琳回报");
        Assert.Equal(StoryStageKind.Talk, talk2.Kind);
        Assert.Equal("凯瑟琳", talk2.TargetName);

        Assert.Equal(StoryStageKind.Combat, StoryStageAnalyzer.Analyze("消灭所有魔物 2/5").Kind);
        Assert.Equal(StoryStageKind.InvestigateOrPuzzle, StoryStageAnalyzer.Analyze("调查发光的机关").Kind);
        Assert.Equal(StoryStageKind.Completed, StoryStageAnalyzer.Analyze("任务完成").Kind);
    }

    [Fact]
    public void TryBuildReflexDecision_HandlesTalkCutsceneTimeInteractAndFailureFallback()
    {
        var talkObs = new GameObservation { UiState = SmartUiState.Talk };
        Assert.True(SmartStoryQuestTask.TryBuildReflexDecision(
            talkObs, StoryStageAnalyzer.Analyze(null), null, false, 0, out var d1, out _));
        Assert.Equal("auto_dialogue", d1!.Tool);

        // 过场黑屏最多连续等待 3 次
        var unknownObs = new GameObservation { UiState = SmartUiState.Unknown };
        Assert.True(SmartStoryQuestTask.TryBuildReflexDecision(
            unknownObs, StoryStageAnalyzer.Analyze(null), null, false, 2, out var d2, out _));
        Assert.Equal("wait", d2!.Tool);
        Assert.False(SmartStoryQuestTask.TryBuildReflexDecision(
            unknownObs, StoryStageAnalyzer.Analyze(null), null, false, 3, out _, out _));

        // 调时间同一文本仅快反射触发一次
        var timeObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Tracker = new TrackerObservation("等到次日 08:00", null, null, null)
        };
        var timeStage = StoryStageAnalyzer.Analyze(timeObs.Tracker.Text);
        Assert.True(SmartStoryQuestTask.TryBuildReflexDecision(
            timeObs, timeStage, null, false, 0, out var d3, out _));
        Assert.Equal("set_game_time", d3!.Tool);
        Assert.Equal(8, d3.Args.Value<int>("hour"));
        Assert.False(SmartStoryQuestTask.TryBuildReflexDecision(
            timeObs, timeStage, "等到次日 08:00", false, 0, out _, out _));

        // 近距对话 NPC 出现 F 提示
        var npcObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            InteractionPromptVisible = true,
            Tracker = new TrackerObservation("与派蒙对话 3m", 3.0, 0.5, 0.5)
        };
        var npcStage = StoryStageAnalyzer.Analyze(npcObs.Tracker.Text);
        Assert.True(SmartStoryQuestTask.TryBuildReflexDecision(
            npcObs, npcStage, null, false, 0, out var d4, out _));
        Assert.Equal("interact", d4!.Tool);
        Assert.Equal("派蒙", d4.Args.Value<string>("target_name"));

        // 上步失败立即交回强规划 LLM
        Assert.False(SmartStoryQuestTask.TryBuildReflexDecision(
            talkObs, StoryStageAnalyzer.Analyze(null), null, lastToolFailed: true, 0, out _, out _));

        // 菜单类动作（按 J / click_point）后遇到 Unknown 不应误触发过场等待
        Assert.False(SmartStoryQuestTask.TryBuildReflexDecision(
            unknownObs, StoryStageAnalyzer.Analyze(null), null, false, 0, out _, out _,
            lastToolName: "press_key", lastToolKey: "J"));
        Assert.False(SmartStoryQuestTask.TryBuildReflexDecision(
            unknownObs, StoryStageAnalyzer.Analyze(null), null, false, 0, out _, out _,
            lastToolName: "click_point", lastToolKey: null));
        Assert.True(SmartStoryQuestTask.TryBuildReflexDecision(
            unknownObs, StoryStageAnalyzer.Analyze(null), null, false, 0, out var dCutscene, out _,
            lastToolName: "move_character", lastToolKey: null));
        Assert.Equal("wait", dCutscene!.Tool);
        Assert.Equal(20, dCutscene.Args.Value<int>("seconds"));
    }

    [Fact]
    public void AutoFightAndPrompt_SupportCloseEnemyGateOverrideAndChapterContinuation()
    {
        Assert.True(BetterGenshinImpact.GameTask.SmartTask.Skills.AutoFightSkill.ShouldSkipDistanceGate(false, true));
        Assert.True(BetterGenshinImpact.GameTask.SmartTask.Skills.AutoFightSkill.ShouldSkipDistanceGate(true, false));
        Assert.False(BetterGenshinImpact.GameTask.SmartTask.Skills.AutoFightSkill.ShouldSkipDistanceGate(false, false));

        var skills = SmartStoryQuestTask.BuildStorySkills(null, new SmartHumanTakeoverHub());
        var prompt = SmartStoryPrompt.BuildSystemPrompt(skills.Values, null, enableHumanTakeover: true, continueNextChapter: true);
        Assert.Contains("按 J 打开任务列表", prompt);
        Assert.Contains("突发事件", prompt);
        Assert.Contains("跨章节自动连推", prompt);
    }

    [Fact]
    public async Task SmartAgentRuntime_DoesNotSuppressRepeatedProgressedWalks()
    {
        var profile = new SmartAgentProfile(
            ProfileId: "test_progressed",
            Goal: "赶路测试",
            SystemPrompt: "",
            AllowedTools: ["walk_toward_objective", "finish_task"],
            MaxSteps: 8,
            EnableHumanTakeover: false);
        var runtime = new SmartAgentRuntime(profile, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new SmartHumanTakeoverHub());
        var executed = 0;
        var result = await runtime.RunAsync(
            decide: (step, _, _, _) =>
            {
                if (step < 4)
                {
                    return Task.FromResult<(SmartDecision?, string?, string?)>(
                        (new SmartDecision("walk_toward_objective", new Newtonsoft.Json.Linq.JObject { ["seconds"] = 10, ["sprint"] = true }, "推进"), "ok", null));
                }

                return Task.FromResult<(SmartDecision?, string?, string?)>(
                    (new SmartDecision("finish_task", new Newtonsoft.Json.Linq.JObject { ["status"] = "completed", ["summary"] = "done" }, "完成"), "done", null));
            },
            execute: (_, _) =>
            {
                executed++;
                return Task.FromResult(new SmartToolResult(true, "progressed", "距离缩短"));
            },
            log: null,
            ct: CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(4, executed);
    }

    [Fact]
    public void NormalizeTrackerObjective_StripsDistancesAndElevation()
    {
        var a = SmartAgentLoop.NormalizeTrackerObjective("前往艾莉丝指定的地点\n高处 34m");
        var b = SmartAgentLoop.NormalizeTrackerObjective("前往艾莉丝指定的地点\n高处 33m");
        var c = SmartAgentLoop.NormalizeTrackerObjective("前往艾莉丝指定的地点\n低处 72.5m");
        var d = SmartAgentLoop.NormalizeTrackerObjective("前往艾莉丝指定的地点\n高处３３ｍ");
        var e = SmartAgentLoop.NormalizeTrackerObjective("前往艾莉丝指定的地点\n低处 15米");
        var highPlace = SmartAgentLoop.NormalizeTrackerObjective("前往高处的祭坛");
        var next = SmartAgentLoop.NormalizeTrackerObjective("与艾莉丝对话");

        Assert.Equal(a, b);
        Assert.Equal(a, c);
        Assert.Equal(a, d);
        Assert.Equal(a, e);
        Assert.Contains("高处", highPlace);
        Assert.NotEqual(a, next);
    }

    [Fact]
    public async Task SmartAgentRuntime_LowLevelProbeActionsDoNotResetStallCounter()
    {
        Assert.False(SmartAgentRuntime.CountsAsProgress("move_character", new SmartToolResult(true, "ok", "已移动")));
        Assert.True(SmartAgentRuntime.CountsAsProgress("move_character", new SmartToolResult(true, "arrived_target", "到达目标")));
        Assert.False(SmartAgentRuntime.CountsAsProgress("press_key", new SmartToolResult(true, "ok", "已按下 Enter")));
        Assert.False(SmartAgentRuntime.CountsAsProgress("ocr_screen", new SmartToolResult(true, "ok", "12 条")));
        Assert.False(SmartAgentRuntime.CountsAsProgress("scan_for_target", new SmartToolResult(true, "ok", "done")));
        Assert.False(SmartAgentRuntime.CountsAsProgress("fetch_quest_playbook", new SmartToolResult(true, "cache_hit", "攻略")));
        Assert.False(SmartAgentRuntime.CountsAsProgress("wait", new SmartToolResult(true, "ok", "已等待")));
        Assert.True(SmartAgentRuntime.CountsAsProgress("wait", new SmartToolResult(true, "cutscene_ended", "过场结束")));
        Assert.False(SmartAgentRuntime.CountsAsProgress("return_main_ui", new SmartToolResult(true, "already_main_ui", "已在主界面")));
        Assert.True(SmartAgentRuntime.CountsAsProgress("return_main_ui", new SmartToolResult(true, "ok", "已关闭界面并返回主界面")));
        Assert.True(SmartAgentRuntime.CountsAsProgress("walk_toward_objective", new SmartToolResult(true, "progressed", "距离缩短")));

        var profile = new SmartAgentProfile(
            ProfileId: "test_stall_guard",
            Goal: "防盲移绕过卡滞测试",
            SystemPrompt: "",
            AllowedTools: ["move_character", "walk_toward_objective", "finish_task"],
            MaxSteps: 10,
            MaxStepsWithoutProgress: 4,
            EnableHumanTakeover: false);
        var runtime = new SmartAgentRuntime(profile, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new SmartHumanTakeoverHub());
        var result = await runtime.RunAsync(
            decide: (step, _, _, _) =>
            {
                var tool = step % 2 == 0 ? "move_character" : "walk_toward_objective";
                var args = tool == "move_character"
                    ? new Newtonsoft.Json.Linq.JObject { ["direction"] = "forward", ["duration_ms"] = 1000 }
                    : new Newtonsoft.Json.Linq.JObject { ["seconds"] = 8 };
                return Task.FromResult<(SmartDecision?, string?, string?)>((new SmartDecision(tool, args, "试探"), "ok", null));
            },
            execute: (decision, _) => Task.FromResult(
                decision.Tool == "move_character"
                    ? new SmartToolResult(true, "ok", "已向 forward 移动 1000ms")
                    : new SmartToolResult(false, "timeout", "超时")),
            log: null,
            ct: CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("防卡死熔断", result.Message);
        Assert.Equal(4, result.Steps);
    }

    [Fact]
    public void TeleportFallbackConsistency_And_CloseRangeNoBlacklist()
    {
        var fontainePlayer = new MapCoordinate(5492.6, 1440.9, "Teyvat");
        var fontaineObj = new MapCoordinate(5035.5, 1628.9, "Teyvat");

        // 跨国到纳塔 3398m 但旧坐标距离玩家仅 494m → 判定过期
        Assert.False(TeleportNearObjectiveSkill.IsFallbackCoordinateConsistent(fontainePlayer, fontaineObj, 3398));
        // 同图距离吻合 → 判定一致
        Assert.True(TeleportNearObjectiveSkill.IsFallbackCoordinateConsistent(fontainePlayer, fontaineObj, 494));
        // 近距（≤400m）放行
        Assert.True(TeleportNearObjectiveSkill.IsFallbackCoordinateConsistent(fontainePlayer, fontaineObj, 120));

        // 近距 48m 地形阻挡不应拉黑最近正确锚点，且不应推荐 266m 外的远距锚点
        var session = new SmartSkillSession { LastTeleportId = "tp_near" };
        session.CandidateTeleports.Add(new TeleportCandidateSummary(0, "tp_near", "蒙德城锚点", "蒙德", 0, 0, 37, "正西 37", false));
        session.CandidateTeleports.Add(new TeleportCandidateSummary(1, "tp_far", "奔狼领锚点", "蒙德", 0, 0, 266, "正西 266", false));

        var hint = WalkTowardObjectiveSkill.MarkCurrentTeleportBlockedAndBuildHint(session, 48, 48);
        Assert.Empty(session.FailedTeleportIds);
        Assert.DoesNotContain("奔狼领锚点", hint);
        Assert.Contains("切勿传去远处锚点", hint);
    }

    [Fact]
    public void VideoRouteAssetCompiler_SmoothsJitter_SnapsAnchors_AndSavesLoadableAsset()
    {
        var route = new VideoRouteFile
        {
            FormatVersion = VideoRouteFile.CurrentFormatVersion,
            GeneratorVersion = VideoRouteFile.CurrentGeneratorVersion,
            Video = new VideoRouteFileVideo { Bvid = "BV1comp", Page = 1, Title = "水仙十字测试", Author = "UP" },
            Route = new VideoRouteFileRoute
            {
                Segments =
                [
                    new VideoRouteFileSegment
                    {
                        Map = "Teyvat",
                        Points =
                        [
                            new VideoRouteFilePoint { Time = 0, X = 100, Y = 100 },
                            new VideoRouteFilePoint { Time = 1, X = 120, Y = 100.5 },             // 直线微抖，应抽稀
                            new VideoRouteFilePoint { Time = 2, X = 140, Y = 99.8 },              // 直线微抖，应抽稀
                            new VideoRouteFilePoint { Time = 3, X = 160, Y = 100 },               // 明显拐点起点
                            new VideoRouteFilePoint { Time = 4, X = 160, Y = 140, EndTime = 8 },  // 停留 4s，必须保留为 target
                            new VideoRouteFilePoint { Time = 9, X = 200, Y = 140 }                // 末点
                        ]
                    }
                ]
            }
        };

        // 1. 距首点 35 单位的近邻官方锚点应自动插入首位
        var nearAnchor = new GiTpPosition
        {
            Id = "tp_1",
            Name = "测试锚点",
            Type = "TeleportWaypoint",
            Position = [100, 0, 65] // Y=100, X=65
        };
        var (taskWithAnchor, snappedName) = VideoRouteAssetCompiler.BuildSmoothedPathingTask(
            route, 0, snapAnchorAtStart: true, anchorsOverride: [nearAnchor]);
        Assert.Equal("测试锚点", snappedName);
        Assert.Equal(WaypointType.Teleport.Code, taskWithAnchor.Positions[0].Type);
        Assert.Equal(65, taskWithAnchor.Positions[0].X);
        Assert.Equal(100, taskWithAnchor.Positions[0].Y);
        // 抽稀后点数应少于原始 6 点 + 1 锚点 = 7 点
        Assert.True(taskWithAnchor.Positions.Count < 7);
        Assert.Contains(taskWithAnchor.Positions, p => p.X == 160 && p.Y == 140 && p.Type == WaypointType.Target.Code);

        // 2. 距首点 500 单位超阈值时不误插入 Teleport
        var farAnchor = new GiTpPosition
        {
            Id = "tp_far",
            Name = "遥远锚点",
            Type = "TeleportWaypoint",
            Position = [600, 0, 100]
        };
        var (taskNoAnchor, farName) = VideoRouteAssetCompiler.BuildSmoothedPathingTask(
            route, 0, snapAnchorAtStart: true, anchorsOverride: [farAnchor]);
        Assert.Null(farName);
        Assert.Equal(WaypointType.Path.Code, taskNoAnchor.Positions[0].Type);

        // 3. 落盘并回读验证与 PathingTask.BuildFromFilePath 完全互通
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_video_asset_{Guid.NewGuid():N}");
        try
        {
            var assets = VideoRouteAssetCompiler.CompileAndSaveAssets(route, tempDir, [nearAnchor]);
            Assert.Single(assets);
            Assert.True(File.Exists(assets[0].FilePath));

            var reloaded = PathingTask.BuildFromFilePath(assets[0].FilePath);
            Assert.NotNull(reloaded);
            Assert.Equal(assets[0].PointCount, reloaded!.Positions.Count);
            Assert.Equal(65, reloaded.Positions[0].X);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
