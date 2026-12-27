using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GuideRoute.Files;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能主线三色标记检测、B 站离线视频路线桥接与主线任务元数据的单元测试。
/// </summary>
public sealed class StoryQuestMarkerAndVideoRouteTests
{
    [Fact]
    public void QuestMarkerDetector_DetectsGoldBluePurpleByMode_AndRespectsHudMasks()
    {
        using var goldFrame = CreateBorderedGoldDiamondFrame(1920, 1080, new Point(900, 320));   // BGR 金色 (H≈22) 带深褐内暗环
        using var blueFrame = CreateDiamondFrame(1920, 1080, new Point(900, 320), new Scalar(255, 190, 40));   // BGR 天蓝 (H≈104)
        using var purpleFrame = CreateDiamondFrame(1920, 1080, new Point(900, 320), new Scalar(255, 130, 185)); // BGR 淡紫 (H≈136)

        // 金色主线标
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(goldFrame, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(goldFrame, mode: QuestMarkerMode.All));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(goldFrame, mode: QuestMarkerMode.CommissionPurple));

        // 蓝色世界/传说标
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(blueFrame, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(blueFrame, mode: QuestMarkerMode.All));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(blueFrame, mode: QuestMarkerMode.CommissionPurple));

        // 紫色委托标
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(purpleFrame, mode: QuestMarkerMode.CommissionPurple));
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(purpleFrame, mode: QuestMarkerMode.All));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(purpleFrame, mode: QuestMarkerMode.StoryGoldAndBlue));

        // HUD / 队伍栏 / 中央角色本体屏蔽
        using var partyHudGold = CreateBorderedGoldDiamondFrame(1920, 1080, new Point(1600, 350));
        using var minimapBlue = CreateDiamondFrame(1920, 1080, new Point(180, 150), new Scalar(255, 190, 40));
        using var trackerStaticGold = CreateBorderedGoldDiamondFrame(1920, 1080, new Point(60, 264)); // 0.031, 0.244
        using var bodyGold = CreateBorderedGoldDiamondFrame(1920, 1080, new Point(960, 720));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(partyHudGold, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(minimapBlue, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(trackerStaticGold, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(bodyGold, ignoreCharacterBodyMask: false, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(bodyGold, ignoreCharacterBodyMask: true, mode: QuestMarkerMode.StoryGoldAndBlue));
    }

    [Fact]
    public void QuestMarkerDetector_RejectsSolidYellowFlower_AndAcceptsDarkBorderedGoldDiamond()
    {
        // 蒙德花坛亮黄花（BGR 近似 H≈26, S≈162, V≈255），置于亮绿灌木背景上（无暗色内环，darkRatio≈0）
        using var flowerFrame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(70, 180, 110));
        var flowerDiamond = new[]
        {
            new Point(640, 682),
            new Point(662, 704),
            new Point(640, 726),
            new Point(618, 704)
        };
        Cv2.FillConvexPoly(flowerFrame, flowerDiamond, new Scalar(93, 232, 255));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(flowerFrame, mode: QuestMarkerMode.StoryGoldAndBlue));

        // 真实风格金色主线菱形（H≈22, S≈214, V≈255，带深色外框/内环）
        using var borderedGold = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(120, 140, 130));
        var outer = new[]
        {
            new Point(900, 300),
            new Point(922, 322),
            new Point(900, 344),
            new Point(878, 322)
        };
        var innerDark = new[]
        {
            new Point(900, 308),
            new Point(914, 322),
            new Point(900, 336),
            new Point(886, 322)
        };
        var innerCore = new[]
        {
            new Point(900, 315),
            new Point(907, 322),
            new Point(900, 329),
            new Point(893, 322)
        };
        Cv2.FillConvexPoly(borderedGold, outer, new Scalar(40, 192, 255));
        Cv2.FillConvexPoly(borderedGold, innerDark, new Scalar(25, 45, 55));
        Cv2.FillConvexPoly(borderedGold, innerCore, new Scalar(40, 192, 255));
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(borderedGold, mode: QuestMarkerMode.StoryGoldAndBlue));
    }

    [Fact]
    public void QuestMarkerDetector_AcceptsSolidDoorEntryGold_RightEdge_AndRejectsYelanHandBlue()
    {
        // 室内/骑士团进门金色标（实心高饱和 H≈23, S≈230, V≈255，无深色内环）
        using var solidDoorGold = CreateDiamondFrame(1920, 1080, new Point(1080, 264), new Scalar(25, 200, 255), halfSize: 20);
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(solidDoorGold, mode: QuestMarkerMode.StoryGoldAndBlue));

        // 位于 x=0.806 处的真实进门金标不再被右侧队伍栏误杀（PartyHudLeftRatio 已收紧至 0.825）
        using var rightEdgeDoorGold = CreateDiamondFrame(1920, 1080, new Point(1548, 558), new Scalar(25, 200, 255), halfSize: 20);
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(rightEdgeDoorGold, mode: QuestMarkerMode.StoryGoldAndBlue));

        // 夜间夜兰手部蓝光 (0.56, 0.52) 应被扩展后的角色本体屏蔽框 (0.43~0.57, 0.48~0.85) 拦截
        using var yelanHandBlue = CreateDiamondFrame(1920, 1080, new Point(1075, 562), new Scalar(255, 160, 30), halfSize: 18);
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(yelanHandBlue, ignoreCharacterBodyMask: false, mode: QuestMarkerMode.StoryGoldAndBlue));
    }

    [Fact]
    public void LivePerceptionBus_ClearsStaleTrackerAfterTwoEmptyOcrReads_AndResetsOnLeaveMainUi()
    {
        var session = new SmartSkillSession();
        using var bus = new LivePerceptionBus(session);
        var t0 = DateTimeOffset.UtcNow;
        var obs = new TrackerObservation("前往骑士团", 13, 0.56, 0.24);

        bus.PublishVisionUpdate(SmartUiState.MainUi, false, 1080, 1920, t0);
        bus.PublishOcrUpdate(obs, new MapCoordinate(10, 20, "Teyvat"), t0, ocrReadAttempted: true);
        Assert.Equal("前往骑士团", bus.Latest.Tracker?.Text);

        // 单次空读防抖：仍保留上一帧有效追踪
        bus.PublishOcrUpdate(null, null, t0.AddMilliseconds(350), ocrReadAttempted: true);
        Assert.Equal("前往骑士团", bus.Latest.Tracker?.Text);

        // 连续第 2 次空读：显式清空陈旧追踪并推进 OCR 时间戳
        var t2 = t0.AddMilliseconds(700);
        bus.PublishOcrUpdate(null, null, t2, ocrReadAttempted: true);
        Assert.Null(bus.Latest.Tracker);
        Assert.Equal(t2, bus.Latest.OcrUpdatedUtc);

        // 离开主界面清空后重回主界面，单次空读不应提前清空
        bus.PublishOcrUpdate(obs, null, t2.AddMilliseconds(100), ocrReadAttempted: true);
        bus.PublishVisionUpdate(SmartUiState.BigMap, false, null, 1920, t2.AddMilliseconds(200));
        Assert.Null(bus.Latest.Tracker);
        bus.PublishVisionUpdate(SmartUiState.MainUi, false, 1080, 1920, t2.AddMilliseconds(300));
        bus.PublishOcrUpdate(obs, null, t2.AddMilliseconds(400), ocrReadAttempted: true);
        bus.PublishOcrUpdate(null, null, t2.AddMilliseconds(700), ocrReadAttempted: true);
        Assert.Equal("前往骑士团", bus.Latest.Tracker?.Text);

        // 验证 TrackerReader 缓存重置方法可安全调用
        var reader = new TrackerReader();
        reader.ResetMarkerDistanceCache();
    }

    [Fact]
    public void TeleportNearObjective_BuildCandidateAttemptOrder_SkipsFailedAndCapsAttempts()
    {
        var candidates = new List<TeleportCandidateSummary>
        {
            new(0, "tp_0", "风息山锚点0", "蒙德", -700, 3000, 200, "正南 200", Failed: true),
            new(1, "tp_1", "风息山锚点1", "蒙德", -460, 2990, 290, "东南 290", Failed: true),
            new(2, "tp_2", "摘星崖锚点2", "蒙德", -800, 3100, 340, "正西 340", Failed: false),
            new(3, "tp_3", "望风山地锚点3", "蒙德", -900, 3200, 410, "西北 410", Failed: false),
            new(4, "tp_4", "千风神殿锚点4", "蒙德", -500, 3300, 450, "东北 450", Failed: false),
            new(5, "tp_5", "蒙德城锚点5", "蒙德", -770, 2240, 900, "正南 900", Failed: false)
        };

        // 默认自动挑选跳过已拉黑的 [0]/[1]，并截断到 maxAttempts=3
        var order = TeleportNearObjectiveSkill.BuildCandidateAttemptOrder(candidates, -1, maxAttempts: 3);
        Assert.Equal(["tp_2", "tp_3", "tp_4"], order.Select(c => c.Id));

        // 显式请求已失败序号 0 时自动顺延到 [2]
        var explicitOrder = TeleportNearObjectiveSkill.BuildCandidateAttemptOrder(candidates, 0, maxAttempts: 2);
        Assert.Equal(["tp_2", "tp_3"], explicitOrder.Select(c => c.Id));

        // 全部候选均已失败时返回空列表，避免重复死磕未激活锚点
        var allFailed = candidates.Select(c => c with { Failed = true }).ToList();
        Assert.Empty(TeleportNearObjectiveSkill.BuildCandidateAttemptOrder(allFailed, -1));
    }

    [Fact]
    public void SmartStoryPrompt_Rule10GuardsAgainstBigMapEmptyTrackerMisread()
    {
        var prompt = SmartStoryPrompt.BuildSystemPrompt(
            SmartStoryQuestTask.BuildStorySkills(null, new SmartHumanTakeoverHub()).Values,
            null,
            enableHumanTakeover: true,
            continueNextChapter: true);

        Assert.Contains("BigMap", prompt);
        Assert.Contains("MainUi", prompt);
    }

    [Fact]
    public void AutoFightSkill_DisablesFinishDetectForDestroyStructures()
    {
        var destroyKnowledge = CommissionKnowledgeBase.BuiltinEntries.First(e => e.Category == CommissionCategory.DestroyStructure);
        Assert.True(AutoFightSkill.ShouldDisableFinishDetect(false, destroyKnowledge, "攀高危险 摧毁丘丘人哨塔 0/2"));
        Assert.True(AutoFightSkill.ShouldDisableFinishDetect(false, null, "摧毁丘丘人哨塔 1/2"));
        Assert.True(AutoFightSkill.ShouldDisableFinishDetect(false, null, "清除障碍物 0/1"));
        Assert.False(AutoFightSkill.ShouldDisableFinishDetect(false, null, "消灭所有魔物 0/5"));
    }

    [Fact]
    public void SmartAgentLoop_AutoTracksCommissionWhenStartTrackerIsNonCommission()
    {
        var commissions = new CommissionList(true, 0, 4, [new CommissionEntry(0, "持盾的危机", "持盾的危机"), new CommissionEntry(1, "攀高危险", "攀高危险")], "持盾的危机|攀高危险");

        // 刚做完主线站在小杜林面前（金色主线文本、无紫色标记、不匹配任何委托）→ 应确定性先切委托
        var mainQuestObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = commissions,
            Tracker = new TrackerObservation("前往艾莉丝指定的地点", 14, null, null)
        };
        Assert.True(SmartAgentLoop.ShouldAutoTrackCommissionAtStart(mainQuestObs));

        // 已有紫色追踪标或已匹配今日委托名时不应重复切换
        var withPurpleObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = commissions,
            Tracker = new TrackerObservation("消灭所有魔物 0/5", 20, 0.52, 0.31)
        };
        Assert.False(SmartAgentLoop.ShouldAutoTrackCommissionAtStart(withPurpleObs));

        var matchedTitleObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            Commissions = commissions,
            Tracker = new TrackerObservation("持盾的危机 消灭所有魔物 0/5", 20, null, null)
        };
        Assert.False(SmartAgentLoop.ShouldAutoTrackCommissionAtStart(matchedTitleObs));
    }

    [Fact]
    public void VideoRoutePathingBridge_BuildsPathWithDownsampleStayAndGapSplits()
    {
        var route = new VideoRouteFile
        {
            FormatVersion = VideoRouteFile.CurrentFormatVersion,
            GeneratorVersion = VideoRouteFile.CurrentGeneratorVersion,
            Video = new VideoRouteFileVideo
            {
                Bvid = "BV1test12345",
                Page = 1,
                Title = "枫丹全宝箱跟跑",
                Author = "测试作者"
            },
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
                            new VideoRouteFilePoint { Time = 1, X = 101.5, Y = 100 },                // 距首点 1.5 < 4，应降采样丢弃
                            new VideoRouteFilePoint { Time = 2, X = 106, Y = 100 },                  // 正常 path 点
                            new VideoRouteFilePoint { Time = 3, EndTime = 6, X = 108, Y = 100 },     // 停留 3s，即使近也应保留为 target
                            new VideoRouteFilePoint { Time = 10, X = 300, Y = 100, Gap = false },    // 跳变 192 > 120，应切 teleport
                            new VideoRouteFilePoint { Time = 15, X = 320, Y = 100 }                  // 末点应为 target
                        ]
                    }
                ]
            }
        };

        var task = VideoRoutePathingBridge.BuildPathingTask(route, 0, teleportFirst: true);
        Assert.Equal("Teyvat", task.Info.MapName);
        Assert.Equal(5, task.Positions.Count);
        Assert.Equal(WaypointType.Teleport.Code, task.Positions[0].Type);
        Assert.Equal(WaypointType.Path.Code, task.Positions[1].Type);
        Assert.Equal(WaypointType.Target.Code, task.Positions[2].Type);
        Assert.Equal(WaypointType.Teleport.Code, task.Positions[3].Type);
        Assert.Equal(WaypointType.Target.Code, task.Positions[4].Type);
    }

    [Fact]
    public void VideoRoutePathingBridge_FindsNearestSegment_AndListsFilteredRoutes()
    {
        var route = new VideoRouteFile
        {
            FormatVersion = VideoRouteFile.CurrentFormatVersion,
            Video = new VideoRouteFileVideo { Bvid = "BV1abc", Page = 1, Title = "须弥森林书路线" },
            Route = new VideoRouteFileRoute
            {
                Segments =
                [
                    new VideoRouteFileSegment { Map = "Teyvat", Points = [new VideoRouteFilePoint { X = 0, Y = 0 }] },
                    new VideoRouteFileSegment { Map = "Enkanomiya", Points = [new VideoRouteFilePoint { X = 500, Y = 500 }] },
                    new VideoRouteFileSegment { Map = "Teyvat", Points = [new VideoRouteFilePoint { X = 1000, Y = 1000 }] }
                ]
            }
        };

        // 同图距离最近应选中索引 2（忽略不同地图的 1）
        Assert.Equal(2, VideoRoutePathingBridge.FindNearestSegmentIndex(route, new MapCoordinate(990, 1005, "Teyvat")));
        Assert.Equal(1, VideoRoutePathingBridge.FindNearestSegmentIndex(route, new MapCoordinate(495, 505, "Enkanomiya")));

        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_route_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "BV1abc_p1.json"), JsonConvert.SerializeObject(route));
            File.WriteAllText(Path.Combine(tempDir, "broken.json"), "{not-valid-json");

            var all = VideoRoutePathingBridge.ListRoutes(tempDir);
            Assert.Single(all);
            Assert.Equal("BV1abc", all[0].Bvid);
            Assert.Single(VideoRoutePathingBridge.ListRoutes(tempDir, "森林书"));
            Assert.Empty(VideoRoutePathingBridge.ListRoutes(tempDir, "不存在的标题"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SmartStoryQuestTask_DeclaresExpectedMetadataAndTools()
    {
        var attr = typeof(SmartStoryQuestTask).GetCustomAttribute<SoloTaskInfoAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(SmartStoryQuestTask.TaskId, attr!.Id);

        var skills = SmartStoryQuestTask.BuildStorySkills(registry: null, new SmartHumanTakeoverHub());
        Assert.Contains("teleport_near_objective", skills.Keys);
        Assert.Contains("walk_toward_objective", skills.Keys);
        Assert.Contains("follow_video_route", skills.Keys);
        Assert.Contains("set_game_time", skills.Keys);
        Assert.Contains("switch_party", skills.Keys);
        Assert.Contains("request_human_takeover", skills.Keys);
        Assert.Contains("auto_dialogue", skills.Keys);
        Assert.Contains("auto_fight", skills.Keys);
    }

    [Fact]
    public void SyncSessionCommissionContext_DoesNotResetStoryQuestState()
    {
        var session = new SmartSkillSession
        {
            MarkerMode = QuestMarkerMode.StoryGoldAndBlue,
            ObjectiveWorldPosition = new MapCoordinate(100, 200, "Teyvat"),
            StatueRecoverCount = 1,
            ActiveCommissionKnowledge = CommissionKnowledgeBase.BuiltinEntries[0]
        };

        GameObserver.SyncSessionCommissionContext(session, new CommissionKnowledgeBase(), "任务完成");

        Assert.NotNull(session.ObjectiveWorldPosition);
        Assert.Equal(1, session.StatueRecoverCount);
    }

    private static Mat CreateBorderedGoldDiamondFrame(int width, int height, Point center, int halfSize = 22)
    {
        var mat = new Mat(height, width, MatType.CV_8UC3, new Scalar(120, 140, 130));
        var outer = new[]
        {
            new Point(center.X, center.Y - halfSize),
            new Point(center.X + halfSize, center.Y),
            new Point(center.X, center.Y + halfSize),
            new Point(center.X - halfSize, center.Y)
        };
        var innerHalf = (int)Math.Round(halfSize * 0.64);
        var coreHalf = (int)Math.Round(halfSize * 0.32);
        var innerDark = new[]
        {
            new Point(center.X, center.Y - innerHalf),
            new Point(center.X + innerHalf, center.Y),
            new Point(center.X, center.Y + innerHalf),
            new Point(center.X - innerHalf, center.Y)
        };
        var innerCore = new[]
        {
            new Point(center.X, center.Y - coreHalf),
            new Point(center.X + coreHalf, center.Y),
            new Point(center.X, center.Y + coreHalf),
            new Point(center.X - coreHalf, center.Y)
        };
        Cv2.FillConvexPoly(mat, outer, new Scalar(40, 192, 255));
        Cv2.FillConvexPoly(mat, innerDark, new Scalar(25, 45, 55));
        Cv2.FillConvexPoly(mat, innerCore, new Scalar(40, 192, 255));
        return mat;
    }

    private static Mat CreateDiamondFrame(int width, int height, Point center, Scalar bgrColor, int halfSize = 18)
    {
        var mat = new Mat(height, width, MatType.CV_8UC3, Scalar.Black);
        var diamond = new[]
        {
            new Point(center.X, center.Y - halfSize),
            new Point(center.X + halfSize, center.Y),
            new Point(center.X, center.Y + halfSize),
            new Point(center.X - halfSize, center.Y)
        };
        Cv2.FillConvexPoly(mat, diamond, bgrColor);
        return mat;
    }

    [Fact]
    public void BilibiliGuideSearcher_ExtractsBvidNormalizesKeywordAndParsesSearchJson()
    {
        var builtUrl = BilibiliGuideSearcher.BuildVideoUrl("BV1YkHPejEy5");
        var builtPageUrl = BilibiliGuideSearcher.BuildVideoUrl("BV1YkHPejEy5", 3);
        Assert.EndsWith("/video/BV1YkHPejEy5/", builtUrl);
        Assert.EndsWith("/video/BV1YkHPejEy5/?p=3", builtPageUrl);

        Assert.Equal("BV1YkHPejEy5", BilibiliGuideSearcher.TryExtractBvid("BV1YkHPejEy5"));
        Assert.Equal("BV1YkHPejEy5", BilibiliGuideSearcher.TryExtractBvid(builtPageUrl));
        Assert.Null(BilibiliGuideSearcher.TryExtractBvid("没有BV号"));

        Assert.Equal("原神 纳塔 隐藏锚点", BilibiliGuideSearcher.NormalizeSearchKeyword("纳塔 隐藏锚点"));
        Assert.Equal("原神 纳塔神像", BilibiliGuideSearcher.NormalizeSearchKeyword("原神 纳塔神像"));

        const string sampleJson = """
        {
          "code": 0,
          "data": {
            "result": [
              {
                "bvid": "BV1YkHPejEy5",
                "title": "<em class=\"keyword\">原神</em> 5.0 纳塔&amp;隐藏锚点",
                "author": "攻略UP",
                "duration": "12:34",
                "play": 128000
              },
              {
                "bvid": "BV1YkHPejEy5",
                "title": "重复BV应去重",
                "author": "攻略UP",
                "duration": "12:34",
                "play": 128000
              },
              {
                "bvid": "BV16zHgekE7R",
                "title": "纳塔阴间锚点",
                "author": "另一个UP",
                "duration": "05:10",
                "play": "45000"
              }
            ]
          }
        }
        """;

        var parsed = BilibiliGuideSearcher.ParseSearchResponse(sampleJson, 5);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("BV1YkHPejEy5", parsed[0].Bvid);
        Assert.Equal("原神 5.0 纳塔&隐藏锚点", parsed[0].Title);
        Assert.Equal(128000, parsed[0].PlayCount);
        Assert.Equal(builtUrl, parsed[0].Url);
        Assert.Equal("BV16zHgekE7R", parsed[1].Bvid);
        Assert.Equal(45000, parsed[1].PlayCount);

        Assert.Empty(BilibiliGuideSearcher.ParseSearchResponse("{\"code\":-412,\"data\":{}}", 5));

        var shortLink = new UriBuilder("https", "b23.tv", 443, "/abc123").Uri.AbsoluteUri;
        var otherHost = new UriBuilder("https", "example.com", 443, "/video/BV1YkHPejEy5").Uri.AbsoluteUri;
        var fileUri = new UriBuilder("file", "", -1, "/C:/Windows/win.ini").Uri.AbsoluteUri;
        Assert.True(BilibiliGuideSearcher.IsAllowedBilibiliUrl(builtUrl));
        Assert.True(BilibiliGuideSearcher.IsAllowedBilibiliUrl(builtPageUrl));
        Assert.True(BilibiliGuideSearcher.IsAllowedBilibiliUrl(shortLink));
        Assert.False(BilibiliGuideSearcher.IsAllowedBilibiliUrl(otherHost));
        Assert.False(BilibiliGuideSearcher.IsAllowedBilibiliUrl("http:invalid"));
        Assert.False(BilibiliGuideSearcher.IsAllowedBilibiliUrl(fileUri));

        var skill = new FollowVideoRouteSkill();
        Assert.Contains("search", skill.Description);
        Assert.Contains("open", skill.Description);
        Assert.Contains("generate", skill.Description);
        Assert.Contains("auto", skill.Description);
    }

    [Fact]
    public async Task FollowVideoRouteSkill_SearchAndUrlValidationWorkWithMockHttp()
    {
        const string okJson = "{\"code\":0,\"data\":{\"result\":[{\"bvid\":\"BV1YkHPejEy5\",\"title\":\"纳塔 5.0 区域开荒一条龙\",\"author\":\"测试UP\",\"duration\":\"15:20\",\"play\":98000}]}}";
        using var okClient = new HttpClient(new StubHttpHandler(HttpStatusCode.OK, okJson));
        var skill = new FollowVideoRouteSkill(httpClient: okClient);
        var session = new SmartSkillSession();

        var searchRes = await skill.ExecuteAsync(null!, new AllConfig(), session, new JObject { ["action"] = "search", ["query"] = "纳塔 开荒" }, CancellationToken.None);
        Assert.True(searchRes.Success);
        Assert.Contains("BV1YkHPejEy5", searchRes.Message);

        var badUrl = new UriBuilder("https", "evil.example.org", 443, "/test").Uri.AbsoluteUri;
        var badUrlRes = await skill.ExecuteAsync(null!, new AllConfig(), session, new JObject { ["action"] = "open", ["url"] = badUrl }, CancellationToken.None);
        Assert.False(badUrlRes.Success);
        Assert.Equal("invalid_url", badUrlRes.Code);

        using var blockedClient = new HttpClient(new StubHttpHandler((HttpStatusCode)412, "{}"));
        var blockedSkill = new FollowVideoRouteSkill(httpClient: blockedClient);
        var blockedRes = await blockedSkill.ExecuteAsync(null!, new AllConfig(), session, new JObject { ["action"] = "search", ["query"] = "纳塔 开荒" }, CancellationToken.None);
        Assert.False(blockedRes.Success);
        Assert.Equal("search_empty", blockedRes.Code);
    }

    private sealed class StubHttpHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
