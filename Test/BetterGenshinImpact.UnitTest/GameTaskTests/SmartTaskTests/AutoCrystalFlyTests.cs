using System.IO;
using System.Reflection;
using BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 自动采晶蝶新一条龙任务的路线规划、库存门控、元数据及强化拾取参数测试。
/// </summary>
public sealed class AutoCrystalFlyTests
{
    [Fact]
    public void ShouldSkipForSufficientStock_HandlesBoundariesAndOcrFailure()
    {
        Assert.True(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(true, 60, 60));
        Assert.True(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(true, 60, 125));
        Assert.False(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(true, 60, 59));
        Assert.False(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(true, 60, null));
        Assert.False(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(true, 60, -2));
        Assert.False(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(false, 60, 100));
        Assert.False(CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(true, 0, 100));
    }

    [Fact]
    public void DiscoverRoutes_PrioritizesUnderwaterOverCaveOverLand_AndSkipsCommissions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"bgi_crystalfly_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempRoot, "Commissions", "临危受命"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "枫丹"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "蒙德"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "层岩"));
        try
        {
            File.WriteAllText(Path.Combine(tempRoot, "Commissions", "临危受命", "苍晶区-1.json"), "{}");
            File.WriteAllText(Path.Combine(tempRoot, "蒙德", "风起地晶蝶.json"), "{}");
            File.WriteAllText(Path.Combine(tempRoot, "层岩", "矿洞晶核.json"), "{}");
            File.WriteAllText(Path.Combine(tempRoot, "枫丹", "塔拉塔水下晶蝶.json"), "{}");

            var routes = CrystalFlyRoutePlanner.DiscoverRoutes(
                customDirectory: null,
                autoPathingRoot: tempRoot,
                preferUnderwater: true,
                maxRoutes: 2);

            Assert.Equal(2, routes.Count);
            Assert.Contains("塔拉塔水下晶蝶.json", routes[0]);
            Assert.Contains("矿洞晶核.json", routes[1]);

            // 验证明确水下不惊飞（塔拉塔）高于普通枫丹陆地（佩特莉可镇）
            Assert.True(CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-塔拉塔海谷屏.json", true)
                        > CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-佩特莉可镇.json", true));
            Assert.Equal("pathing/食材与炼金/晶蝶", AutoCrystalFlyTask.CommunityCrystalFlyRepoPath);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void AutoCrystalFlyTask_IsRegisteredForBothOneDragonModes()
    {
        var attr = typeof(AutoCrystalFlyTask).GetCustomAttribute<SoloTaskInfoAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(AutoCrystalFlyTask.TaskId, attr!.Id);
        Assert.Equal(3, attr.OneDragonOrder);

        Assert.Contains("自动采晶蝶", OneDragonTaskItem.BuiltInTaskNames);
        Assert.True(new OneDragonTaskItem("自动采晶蝶").IsBuiltIn);
    }

    [Fact]
    public void AutoPickExternalConfig_DefaultsKeepLegacyBehavior()
    {
        var ext = new AutoPickExternalConfig();
        Assert.False(ext.FastPickNonExcluded);
        Assert.False(ext.PreferYapOcr);
        Assert.False(ext.ForceInteraction);
        Assert.False(ext.ScrollPick);
    }
}
