using System.IO;
using System.Reflection;
using BetterGenshinImpact.GameTask.AutoMapUnlock;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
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
}
