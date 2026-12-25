using System.IO;
using System.Reflection;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GuideRoute.Files;
using Newtonsoft.Json;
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
        using var goldFrame = CreateDiamondFrame(1920, 1080, new Point(900, 320), new Scalar(0, 215, 255));   // BGR 金色 (H≈25)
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
        using var partyHudGold = CreateDiamondFrame(1920, 1080, new Point(1600, 350), new Scalar(0, 215, 255));
        using var minimapBlue = CreateDiamondFrame(1920, 1080, new Point(180, 150), new Scalar(255, 190, 40));
        using var bodyGold = CreateDiamondFrame(1920, 1080, new Point(960, 720), new Scalar(0, 215, 255));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(partyHudGold, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(minimapBlue, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(bodyGold, ignoreCharacterBodyMask: false, mode: QuestMarkerMode.StoryGoldAndBlue));
        Assert.NotNull(QuestMarkerDetector.DetectPixelCenter(bodyGold, ignoreCharacterBodyMask: true, mode: QuestMarkerMode.StoryGoldAndBlue));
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
}
