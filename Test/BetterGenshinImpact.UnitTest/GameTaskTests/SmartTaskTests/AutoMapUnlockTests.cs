using System.IO;
using System.Reflection;
using BetterGenshinImpact.GameTask.AutoMapUnlock;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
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
}
