using System.IO;
using System.Reflection;
using BetterGenshinImpact.GameTask.AutoMapUnlock;
using BetterGenshinImpact.GameTask.AutoPathing.MapMarker;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 黑雾区已解锁蓝锚点过滤、自动开图规划器、进度存储与任务元数据测试。
/// </summary>
public sealed class AutoMapUnlockTests
{
    [Fact]
    public void FilterUnlockedBlueWaypoints_KeepsBlueAndPicksNearestToObjectiveAnchor()
    {
        using var canvas = new Mat(new Size(640, 360), MatType.CV_8UC3, new Scalar(25, 22, 18));

        // 左侧灰色未激活锚点（更靠近目标标）
        var greyRect = new Rect(110, 150, 28, 36);
        Cv2.Rectangle(canvas, greyRect, new Scalar(150, 150, 150), -1);

        // 右侧已解锁蓝色锚点 A（离目标标更近）
        var blueNearRect = new Rect(210, 150, 28, 36);
        Cv2.Rectangle(canvas, blueNearRect, new Scalar(235, 195, 65), -1);

        // 更远蓝色锚点 B
        var blueFarRect = new Rect(500, 150, 28, 36);
        Cv2.Rectangle(canvas, blueFarRect, new Scalar(235, 195, 65), -1);

        var filtered = TeleportNearObjectiveSkill.FilterUnlockedBlueWaypoints(canvas, [greyRect, blueNearRect, blueFarRect]);
        Assert.Equal(2, filtered.Count);
        Assert.DoesNotContain(greyRect, filtered);

        var picked = TeleportNearObjectiveSkill.SelectNearestIcon(filtered, canvas.Width, canvas.Height, new Point(150, 168));
        Assert.Equal(blueNearRect, picked);

        // 完全越界矩形应直接返回 false，防止退化细条误命中
        Assert.False(TeleportNearObjectiveSkill.IsUnlockedBlueWaypointIcon(canvas, new Rect(700, 100, 28, 36)));
    }

    [Fact]
    public void DetectUnlockedBlueWaypointsByColor_FindsWhiteBorderedBlueAndIgnoresGreyAndWater()
    {
        using var map = new Mat(new Size(1920, 1080), MatType.CV_8UC3, new Scalar(25, 22, 18));

        // 模拟黑雾中的白边蓝芯已解锁锚点（186, 554）
        Cv2.Ellipse(map, new Point(186, 554), new Size(14, 18), 0, 0, 360, new Scalar(220, 220, 220), -1);
        Cv2.Ellipse(map, new Point(186, 554), new Size(7, 10), 0, 0, 360, new Scalar(235, 195, 65), -1);

        // 模拟灰色未激活神像（1350, 289）
        Cv2.Ellipse(map, new Point(1350, 289), new Size(16, 20), 0, 0, 360, new Scalar(155, 155, 155), -1);

        // 模拟大面积蓝色水域（不应被误判为锚点）
        Cv2.Rectangle(map, new Rect(700, 400, 260, 200), new Scalar(210, 170, 50), -1);

        // 模拟顶部玩家箭头 HUD（应被 HUD 屏蔽带过滤）
        Cv2.Ellipse(map, new Point(1760, 120), new Size(14, 18), 0, 0, 360, new Scalar(220, 220, 220), -1);
        Cv2.Ellipse(map, new Point(1760, 120), new Size(7, 10), 0, 0, 360, new Scalar(235, 195, 65), -1);

        var detected = TeleportNearObjectiveSkill.DetectUnlockedBlueWaypointsByColor(map);
        Assert.Single(detected);
        var center = new Point(detected[0].X + detected[0].Width / 2, detected[0].Y + detected[0].Height / 2);
        Assert.InRange(center.X, 170, 202);
        Assert.InRange(center.Y, 536, 572);
    }

    [Fact]
    public void IsBigMapMostlyFogOfWar_DistinguishesBlackFogFromUnlockedMap()
    {
        using var fogMap = new Mat(new Size(640, 360), MatType.CV_8UC3, new Scalar(32, 26, 20));
        Assert.True(TeleportNearObjectiveSkill.IsBigMapMostlyFogOfWar(fogMap));

        using var brightMap = new Mat(new Size(640, 360), MatType.CV_8UC3, new Scalar(120, 160, 130));
        Assert.False(TeleportNearObjectiveSkill.IsBigMapMostlyFogOfWar(brightMap));
    }

    [Fact]
    public void MapUnlockPlanner_PrioritizesStatuesThenNearestNeighbor_AndSkipsCompleted()
    {
        var points = new[]
        {
            new GiTpPosition { Id = "wp_close", Name = "近锚点", Country = "纳塔", Type = "TeleportWaypoint", Position = [10, 0, 100] },
            new GiTpPosition { Id = "st_far", Name = "远神像", Country = "纳塔", Type = "Goddess", Position = [10, 287.5m, 500] },
            new GiTpPosition { Id = "st_near", Name = "近神像", Country = "纳塔", Type = "Goddess", Position = [10, 198.8m, 120] },
            new GiTpPosition { Id = "st_done", Name = "已开神像", Country = "纳塔", Type = "Goddess", Position = [10, 0, 110] },
            new GiTpPosition { Id = "other_region", Name = "枫丹锚点", Country = "枫丹", Type = "TeleportWaypoint", Position = [10, 0, 50] },
            new GiTpPosition { Id = "domain_skip", Name = "秘境", Country = "纳塔", Type = "BlessDomain", Position = [10, 0, 90] }
        };

        var done = new HashSet<string>(StringComparer.Ordinal) { "st_done" };
        var natlanTargets = MapUnlockPlanner.BuildTargets(points, "纳塔", unlockStatuesFirst: true, includeWaypoints: true, completedIds: done);
        Assert.Equal(["st_near", "st_far", "wp_close"], natlanTargets.Select(t => t.Id).ToArray());
        Assert.Equal(198.8, natlanTargets[0].Z, 1);

        var prompt = MapUnlockPlanner.BuildSystemPrompt([], openChestsAlongWay: true, enableHumanTakeover: true);
        Assert.Contains("严禁仅凭距离误判完成", prompt);
        Assert.Contains("wait(seconds=2)", prompt);
        Assert.Contains("walk_to_coordinate(seconds=6", prompt);

        var allTargets = MapUnlockPlanner.BuildTargets(points, "全部", unlockStatuesFirst: true, includeWaypoints: true, completedIds: done);
        Assert.Equal(4, allTargets.Count);
        Assert.Contains(allTargets, t => t.Id == "other_region");
    }

    [Fact]
    public void MapUnlockProgressStore_RoundTripsAndClears()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_map_unlock_test_{Guid.NewGuid():N}");
        try
        {
            Assert.Empty(MapUnlockProgressStore.LoadUnlockedIds(tempDir));
            MapUnlockProgressStore.MarkUnlocked("1166", tempDir);
            MapUnlockProgressStore.MarkUnlocked("1167", tempDir);
            MapUnlockProgressStore.MarkUnlocked("1166", tempDir);

            var loaded = MapUnlockProgressStore.LoadUnlockedIds(tempDir);
            Assert.Equal(2, loaded.Count);
            Assert.Contains("1166", loaded);
            Assert.Contains("1167", loaded);

            MapUnlockProgressStore.Clear(tempDir);
            Assert.Empty(MapUnlockProgressStore.LoadUnlockedIds(tempDir));

            // 损坏的 progress.json 不应被 MarkUnlocked 静默覆盖
            var progressPath = Path.Combine(tempDir, "progress.json");
            File.WriteAllText(progressPath, "{ corrupt");
            Assert.False(MapUnlockProgressStore.MarkUnlocked("9999", tempDir));
            Assert.Equal("{ corrupt", File.ReadAllText(progressPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AutoMapUnlockTask_HasSoloTaskMetadata()
    {
        var attr = typeof(AutoMapUnlockTask).GetCustomAttribute<SoloTaskInfoAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(AutoMapUnlockTask.TaskId, attr!.Id);
        Assert.Equal("自动开图与探索", attr.DisplayName);
    }

    [Fact]
    public void FilterUnlockedBlueWaypoints_DeduplicatesOverlappingTemplateHitsAndSkipsHud()
    {
        using var canvas = new Mat(new Size(1920, 1080), MatType.CV_8UC3, new Scalar(25, 22, 18));
        var a = new Rect(600, 400, 28, 36);
        var aDup1 = new Rect(602, 401, 27, 35);
        var aDup2 = new Rect(599, 399, 29, 36);
        var hud = new Rect(1760, 100, 28, 36);
        foreach (var r in new[] { a, aDup1, aDup2, hud })
        {
            Cv2.Rectangle(canvas, r, new Scalar(235, 195, 65), -1);
        }

        var filtered = TeleportNearObjectiveSkill.FilterUnlockedBlueWaypoints(canvas, [a, aDup1, aDup2, hud]);

        Assert.Single(filtered);
        Assert.Equal(a, filtered[0]);
    }

    [Fact]
    public void IsDarkFeaturelessMiniMap_DetectsFogRingAndRejectsBrightMinimap()
    {
        using var darkFog = new Mat(new Size(212, 212), MatType.CV_8UC3, new Scalar(22, 24, 28));
        Assert.True(GameObserver.IsDarkFeaturelessMiniMap(darkFog));

        using var normal = darkFog.Clone();
        Cv2.Rectangle(normal, new Rect(30, 30, 152, 152), new Scalar(170, 175, 180), -1);

        Assert.False(GameObserver.IsDarkFeaturelessMiniMap(normal));
    }

    [Fact]
    public void ShouldSkipAfterFailedTeleport_EnforcesGuardUsingCapturedPreResetPosition()
    {
        Assert.False(AutoMapUnlockTask.ShouldSkipAfterFailedTeleport(true, null, 8000, -1400, true, out _));

        Assert.True(AutoMapUnlockTask.ShouldSkipAfterFailedTeleport(false, new MapCoordinate(200, 200, "Teyvat"), 8000, -1400, true, out var farDist));
        Assert.True(farDist > 1800);

        Assert.True(AutoMapUnlockTask.ShouldSkipAfterFailedTeleport(false, null, 8000, -1400, true, out var nullDist));
        Assert.Null(nullDist);

        Assert.False(AutoMapUnlockTask.ShouldSkipAfterFailedTeleport(false, new MapCoordinate(7950, -1420, "Teyvat"), 8000, -1400, true, out var nearDist));
        Assert.True(nearDist < 1800);

        Assert.False(AutoMapUnlockTask.ShouldSkipAfterFailedTeleport(false, null, 8000, -1400, false, out _));
    }

    [Fact]
    public void HasBlueCoreAt_ChecksBlueRatioAndBounds()
    {
        using var canvas = new Mat(new Size(400, 400), MatType.CV_8UC3, new Scalar(20, 22, 25));
        Assert.False(AutoMapUnlockTask.HasBlueCoreAt(canvas, 200, 200));

        Cv2.Rectangle(canvas, new Rect(190, 190, 20, 20), new Scalar(235, 195, 65), -1);
        Assert.True(AutoMapUnlockTask.HasBlueCoreAt(canvas, 200, 200));
        Assert.False(AutoMapUnlockTask.HasBlueCoreAt(canvas, -20, -20));
    }

    [Fact]
    public void IsCombatTrackerSwitchedCommission_IgnoresSpacingAndTitleLineFormatVariations()
    {
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("消灭所有魔物 0/5", "消灭所有魔物0/5 102m"));
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("邪恶的扩张 消灭所有魔物 0/5", "消灭所有魔物0/5 102m"));
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("消灭所有魔物0/5", "邪恶的扩张 消灭所有魔物 0/5"));
        Assert.True(AutoFightSkill.IsCombatTrackerSwitchedCommission("丘丘人的一小步 消灭所有魔物 0/8", "攀高危险 摧毁哨塔 0/2"));
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("绝云间遇险\n消灭所有魔物 0/5", "消灭所有魔物0/5"));
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("绝云间遇险 消灭所有魔物 0/5", "消灭所有魔物0/5 102m"));
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("吹散落叶 0/3", "0/3 45m"));
        Assert.False(AutoFightSkill.IsCombatTrackerSwitchedCommission("与鲁道夫 对话", "与鲁道夫对话 3m"));
    }

    [Fact]
    public void IsMapCenterNearExpectedObjective_RejectsPlayerCenterAndMismatchedDistance()
    {
        var player = new MapCoordinate(1000, 2000, "Teyvat");

        Assert.False(TeleportNearObjectiveSkill.IsMapCenterNearExpectedObjective(null, new MapCoordinate(1000, 2300, "Teyvat"), 300));
        Assert.False(TeleportNearObjectiveSkill.IsMapCenterNearExpectedObjective(player, new MapCoordinate(1000, 2000.5, "Teyvat"), 300));
        Assert.False(TeleportNearObjectiveSkill.IsMapCenterNearExpectedObjective(player, new MapCoordinate(1000, 2300, "Enkanomiya"), 300));
        Assert.False(TeleportNearObjectiveSkill.IsMapCenterNearExpectedObjective(player, new MapCoordinate(1000, 2050, "Teyvat"), 800));
        Assert.True(TeleportNearObjectiveSkill.IsMapCenterNearExpectedObjective(player, new MapCoordinate(1000, 2320, "Teyvat"), 300));
    }

    [Fact]
    public void AutoMapUnlockTask_ReordersRemainingTargetsOffsetsMarkerAndChecksVisualFallback()
    {
        var targets = new List<MapUnlockTarget>
        {
            new("st_done", "前置神像", "纳塔", "Goddess", 0, 0, true),
            new("st_far", "远神像", "纳塔", "Goddess", 2000, 2000, true),
            new("wp_near", "近锚点", "纳塔", "TeleportWaypoint", 105, 105, false),
            new("st_near", "近神像", "纳塔", "Goddess", 300, 100, true)
        };

        var changed = MapUnlockPlanner.ReorderRemainingTargetsByAnchor(targets, 1, 100, 100, unlockStatuesFirst: true);
        Assert.True(changed);
        Assert.Equal(["st_done", "st_near", "st_far", "wp_near"], targets.Select(t => t.Id).ToArray());

        var offset = AutoMapUnlockTask.ComputeMarkerOffsetPoint(300, 100, 100, 100, 32);
        Assert.Equal(268, offset.X, 1);
        Assert.Equal(100, offset.Y, 1);

        var fallbackOffset = AutoMapUnlockTask.ComputeMarkerOffsetPoint(300, 100, null, null, 32);
        Assert.Equal(332, fallbackOffset.X, 1);
        Assert.Equal(100, fallbackOffset.Y, 1);

        Assert.True(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(300, 100, 100, 100, llmAvailable: true));
        Assert.False(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(300, 100, 100, 100, llmAvailable: false));
        Assert.False(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(1500, 100, 100, 100, llmAvailable: true));
        Assert.False(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(300, 100, null, null, llmAvailable: true));
        Assert.False(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(300, 100, 100, 100, llmAvailable: true, failureReason: "character_dead"));
        Assert.False(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(300, 100, 100, 100, llmAvailable: true, failureReason: "target_timeout"));
        Assert.False(AutoMapUnlockTask.ShouldFallbackToVisualAfterMarkerFailure(300, 100, 100, 100, llmAvailable: true, failureMessage: "标记导航失败：游戏已关闭或失去焦点。"));
    }

    [Fact]
    public void MapUnlockPlanner_FiltersUndergroundWaypoints_WhileKeepingAllStatues()
    {
        var points = new[]
        {
            new GiTpPosition { Id = "st_water", Name = "七天神像-火", Country = "纳塔", Type = "Goddess", Position = [-2656, 229.6m, 8578], Areas = ["涌流地", "溶水域"] },
            new GiTpPosition { Id = "st_deep", Name = "七天神像-火", Country = "纳塔", Type = "Goddess", Position = [-2000, -80m, 8600], Areas = ["地下洞窟"] },
            new GiTpPosition { Id = "wp_surface", Name = "地表锚点", Country = "纳塔", Type = "TeleportWaypoint", Position = [-1500, 140m, 8000], Areas = ["坚岩隘谷"] },
            new GiTpPosition { Id = "wp_ruin_surface", Name = "遗迹旁锚点", Country = "纳塔", Type = "TeleportWaypoint", Position = [-1600, 120m, 8100], Areas = ["古老遗迹"] },
            new GiTpPosition { Id = "wp_deep", Name = "地底锚点", Country = "纳塔", Type = "TeleportWaypoint", Position = [466, -609.5m, 10613], Areas = ["奥奇卡纳塔", "噩梦的温床"] },
            new GiTpPosition { Id = "wp_cave", Name = "洞窟锚点", Country = "纳塔", Type = "TeleportWaypoint", Position = [-1800, 40m, 8112], Areas = ["火榴树根系·温热洞窟"] },
            new GiTpPosition { Id = "wp_underwater", Name = "水下锚点", Country = "枫丹", Type = "TeleportWaypoint", Position = [2000, 295m, 4000], Areas = ["枫丹廷区", "神秘的水下遗迹"] },
            new GiTpPosition { Id = "wp_split", Name = "横裂锚点", Country = "纳塔", Type = "TeleportWaypoint", Position = [-1426, 65m, 8269], Areas = ["坚岩隘谷", "硫晶支脉", "山脉的横裂"] }
        };

        var filtered = MapUnlockPlanner.BuildTargets(points, "全部", unlockStatuesFirst: true, includeWaypoints: true, skipUndergroundWaypoints: true);
        Assert.Equal(["st_water", "st_deep", "wp_ruin_surface", "wp_surface"], filtered.Select(t => t.Id).ToArray());

        var unfiltered = MapUnlockPlanner.BuildTargets(points, "全部", unlockStatuesFirst: true, includeWaypoints: true, skipUndergroundWaypoints: false);
        Assert.Equal(8, unfiltered.Count);
    }

    [Fact]
    public void MapMarkerNavigation_SelectZoomLevels_StaysWideInFogMode()
    {
        var fogLevels = MapMarkerNavigation.SelectZoomLevels(4.0, preferWideZoom: true);
        Assert.Equal([2.5, 3.0, 3.5, 4.0, 2.0], fogLevels);
        Assert.All(fogLevels, z => Assert.True(z >= 2.0));

        var normalLevels = MapMarkerNavigation.SelectZoomLevels(4.0, preferWideZoom: false);
        Assert.Equal([2.0, 2.5, 3.0, 3.5, 4.0, 1.75, 1.5, 1.25, 1.0], normalLevels);

        var cappedFog = MapMarkerNavigation.SelectZoomLevels(3.0, preferWideZoom: true);
        Assert.Equal([2.5, 3.0, 2.0], cappedFog);
    }

    [Fact]
    public void AutoPathingRoadIndex_LoadsTeyvatSegmentsAndFiltersTeleportsAndSwim()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_road_index_test_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            File.WriteAllText(Path.Combine(tempDir, "teyvat_ok.json"), """
            {
              "info": { "map_name": "Teyvat", "name": "ok" },
              "positions": [
                { "type": "teleport", "move_mode": "walk", "x": 100.0, "y": 100.0 },
                { "type": "path", "move_mode": "walk", "x": 120.0, "y": 100.0 },
                { "type": "path", "move_mode": "swim", "x": 140.0, "y": 100.0 },
                { "type": "path", "move_mode": "dash", "x": 160.0, "y": 100.0 },
                { "type": "path", "move_mode": "dash", "x": 500.0, "y": 100.0 },
                { "type": "path", "move_mode": "walk", "x": 501.0, "y": 100.0 }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(tempDir, "other_map.json"), """
            {
              "info": { "map_name": "Enkanomiya", "name": "skip" },
              "positions": [
                { "type": "path", "move_mode": "walk", "x": 0.0, "y": 0.0 },
                { "type": "path", "move_mode": "walk", "x": 20.0, "y": 0.0 }
              ]
            }
            """);
            File.WriteAllText(Path.Combine(tempDir, "corrupt.json"), "{ invalid json");

            var segments = AutoPathingRoadIndex.LoadFromDirectories([tempDir]);
            Assert.Equal(2, segments.Count);
            Assert.Contains(new RoadSegment(100, 100, 120, 100), segments);
            Assert.Contains(new RoadSegment(140, 100, 160, 100), segments);

            var hit = AutoPathingRoadIndex.QueryInBounds(segments, 95, 125, 95, 105);
            Assert.Single(hit);
            Assert.Equal(new RoadSegment(100, 100, 120, 100), hit[0]);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TeyvatRoadAStarPlanner_DetoursAroundCliffWall_AndUsesVerifiedHighwayBridge()
    {
        // 往返精度与已知锚点对齐（纳塔 1166 & 蒙德 5）
        var natlanPx = TeyvatRoadAStarPlanner.WorldToPixel256(7745.57, -1395.92);
        var natlanRound = TeyvatRoadAStarPlanner.Pixel256ToWorld(natlanPx.X, natlanPx.Y);
        Assert.Equal(7745.57, natlanRound.X, 4);
        Assert.Equal(-1395.92, natlanRound.Y, 4);

        var mondPx = TeyvatRoadAStarPlanner.WorldToPixel256(-874.22, 1993.73);
        Assert.Equal(4314.555, mondPx.X, 2);
        Assert.Equal(2573.5675, mondPx.Y, 2);

        // 1) 合成地形图：平缓陆地 145，中间垂直峭壁带（y=80..220，宽 9px 高对比阶梯确保梯度 >= 48），在 ROI 内上方 y=55..79 留缺口
        const double originX = 120;
        const double originY = 120;
        using var cliffMap = new Mat(new Size(240, 240), MatType.CV_8UC1, Scalar.All(145));
        for (var y = 80; y < 220; y++)
        {
            for (var x = 116; x <= 124; x++)
            {
                cliffMap.Set(y, x, (byte)((((x - 116) / 2) % 2 == 0) ? 20 : 180));
            }
        }

        var startA = TeyvatRoadAStarPlanner.Pixel256ToWorld(70, 120, originX, originY);
        var goalA = TeyvatRoadAStarPlanner.Pixel256ToWorld(170, 120, originX, originY);
        var detourRoute = TeyvatRoadAStarPlanner.PlanOnCostmap(cliffMap, startA, goalA, [], maxLegMeters: 100, originPxX: originX, originPxY: originY);
        Assert.True(detourRoute.UsedTerrainCostmap);
        Assert.True(detourRoute.RouteLengthMeters > detourRoute.DirectDistanceMeters + 100,
            $"期望绕行总长 > {detourRoute.DirectDistanceMeters + 100:0.0}m，实际 {detourRoute.RouteLengthMeters:0.0}m");
        // 确认路径通过上方缺口（对应像素 y < 80）
        var minPy = detourRoute.Waypoints.Min(wp => TeyvatRoadAStarPlanner.WorldToPixel256(wp.X, wp.Y, originX, originY).Y);
        Assert.True(minPy < 80, $"期望绕过上方缺口 (y < 80)，实际最小 y = {minPy:0.0}");

        // 2) 合成水域阻隔 + 一条实测 AutoPathing 桥路（通过 y=150）
        using var waterMap = new Mat(new Size(240, 240), MatType.CV_8UC1, Scalar.All(145));
        Cv2.Rectangle(waterMap, new Rect(105, 0, 30, 240), Scalar.All(55), -1);
        var bridgeLeft = TeyvatRoadAStarPlanner.Pixel256ToWorld(65, 150, originX, originY);
        var bridgeRight = TeyvatRoadAStarPlanner.Pixel256ToWorld(175, 150, originX, originY);
        var bridgeSegments = new[] { new RoadSegment(bridgeLeft.X, bridgeLeft.Y, bridgeRight.X, bridgeRight.Y) };
        var bridgeRoute = TeyvatRoadAStarPlanner.PlanOnCostmap(waterMap, startA, goalA, bridgeSegments, maxLegMeters: 80, originPxX: originX, originPxY: originY);
        Assert.True(bridgeRoute.HighwayPointCount > 0);
        var maxPy = bridgeRoute.Waypoints.Max(wp => TeyvatRoadAStarPlanner.WorldToPixel256(wp.X, wp.Y, originX, originY).Y);
        Assert.InRange(maxPy, 138, 162);

        // 3) 无底图且无路网时安全回退分段直线
        var fallback = TeyvatRoadAStarPlanner.PlanOnCostmap(null, new Point2d(0, 0), new Point2d(250, 0), [], maxLegMeters: 100);
        Assert.False(fallback.UsedTerrainCostmap);
        Assert.True(fallback.Waypoints.Count >= 3);
        Assert.Equal(250, fallback.Waypoints[^1].X, 1);
    }

    [Fact]
    public void AutoMapUnlockTask_BuildMarkerApproachStops_KeepsClearanceFromTargetIcon()
    {
        var target = new MapUnlockTarget("1166", "七天神像-火", "纳塔", "Goddess", 300, 100, true);
        var anchor = new Point2d(0, 100);

        // 含尾部距目标 < 45m 碎点（应被过滤并替换为约 58m 安全停靠点）
        var rawWaypoints = new[] { new Point2d(100, 100), new Point2d(190, 100), new Point2d(280, 100), new Point2d(300, 100) };
        var stops = AutoMapUnlockTask.BuildMarkerApproachStops(rawWaypoints, anchor, target, finalOffsetMeters: 58.0);
        Assert.Equal(3, stops.Count);
        var finalDist = Math.Sqrt(Math.Pow(stops[^1].X - target.X, 2) + Math.Pow(stops[^1].Y - target.Y, 2));
        Assert.InRange(finalDist, 54, 62);

        // 最后一个中继点已在 [45, 85]m 区间内，不应再追加折返点
        var alreadyClear = new[] { new Point2d(120, 100), new Point2d(235, 100), new Point2d(300, 100) };
        var stopsNoFold = AutoMapUnlockTask.BuildMarkerApproachStops(alreadyClear, anchor, target, finalOffsetMeters: 58.0);
        Assert.Equal([new Point2d(120, 100), new Point2d(235, 100)], stopsNoFold);
    }

    [Fact]
    public void MapMarkerNavigation_StopZoomLevels_RespectsPreferWideZoom()
    {
        var wideStops = MapMarkerNavigation.StopZoomLevels(2.5, preferWideZoom: true).ToArray();
        Assert.Equal([2.5, 2.25, 2.0], wideStops);
        Assert.All(wideStops, z => Assert.True(z >= 2.0));

        var defaultStops = MapMarkerNavigation.StopZoomLevels(2.5).ToArray();
        Assert.Equal(1.0, defaultStops[^1]);
        Assert.True(defaultStops.Length > wideStops.Length);
    }

    [Fact]
    public void AutoMapUnlockTask_ObserveMiniMapCamera_HandlesBgraNonStandardSize()
    {
        using var bgra = new Mat(new Size(300, 300), MatType.CV_8UC4, new Scalar(120, 140, 160, 255));
        using var camera = new MiniMapPreprocessor();

        var (angle, confidence) = AutoMapUnlockTask.ObserveMiniMapCamera(bgra, camera);
        Assert.True(float.IsFinite(angle));
        Assert.True(float.IsFinite(confidence));
    }

    [Fact]
    public void TeyvatRoadAStarPlanner_PrunesTrailingMicroPointsNearGoal()
    {
        // 构造一段略长于 maxLegMeters 的直线，确保终点前不会保留 < 22m 的碎步中继点
        var route = TeyvatRoadAStarPlanner.PlanOnCostmap(null, new Point2d(0, 0), new Point2d(110, 0), [], maxLegMeters: 100);
        Assert.True(route.Waypoints.Count >= 1);
        Assert.Equal(110, route.Waypoints[^1].X, 1);
        for (var i = 0; i < route.Waypoints.Count - 1; i++)
        {
            var dx = route.Waypoints[i].X - route.Waypoints[^1].X;
            var dy = route.Waypoints[i].Y - route.Waypoints[^1].Y;
            Assert.True(Math.Sqrt(dx * dx + dy * dy) >= 22.0);
        }
    }
}
