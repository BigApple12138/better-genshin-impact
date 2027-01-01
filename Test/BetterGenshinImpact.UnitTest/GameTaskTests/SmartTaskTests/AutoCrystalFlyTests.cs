using System.IO;
using System.Reflection;
using BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;
using BetterGenshinImpact.GameTask.AutoCrystalFly;
using BetterGenshinImpact.GameTask.AutoPick;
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

    [Fact]
    public void ScoreRoute_PrefersUnderwaterFontaineCaveClassicOverNewRegions()
    {
        var highDensity = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-秋分山东东侧.json", true);
        var highDensityRuins = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-卡布狄斯堡遗迹上方.json", true);
        var highDensityAaru = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-须弥-阿如村.json", true);
        var highDensityGuyun = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-璃月-孤云阁.json", true);
        var underwater = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-塔拉塔海谷屏.json", true);
        var fastSingle = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-须弥-道成林.json", true);
        var fontaine = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-新枫丹科学院上方.json", true);
        var sumeru = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-须弥-上风蚀地.json", true);
        var liyueCave = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-璃月-层岩巨渊.json", true);
        var lowYield = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-佩特莉可镇.json", true);
        var mondstadt = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-蒙德-晨曦酒庄旁.json", true);
        var inazuma = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-稻妻-平海砦.json", true);
        var natlan = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-纳塔-奥奇卡纳塔下方.json", true);
        var nodKrai = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-挪德卡莱-叮铃哐啷蛋卷工厂-01.json", true);
        var longRoute = CrystalFlyRoutePlanner.ScoreRoute("晶蝶-稻妻-踏鞴砂-12个.json", true);

        Assert.Equal(130, highDensity);
        Assert.Equal(130, highDensityRuins);
        Assert.Equal(130, highDensityAaru);
        Assert.Equal(130, highDensityGuyun);
        Assert.Equal(120, underwater);
        Assert.Equal(110, fastSingle);
        Assert.Equal(100, fontaine);
        Assert.Equal(40, sumeru);
        Assert.Equal(40, liyueCave);
        Assert.Equal(30, lowYield);
        Assert.Equal(20, mondstadt);
        Assert.Equal(20, inazuma);
        Assert.Equal(0, natlan);
        Assert.Equal(0, nodKrai);
        Assert.Equal(-20, longRoute);
        Assert.Equal(0, CrystalFlyRoutePlanner.ScoreRoute("晶蝶-枫丹-秋分山东东侧.json", false));
    }

    [Fact]
    public void ScoreRoute_PenalizesRealLongJsonByPointCountOrWalkDistance()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_crystalfly_len_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var shortFile = Path.Combine(tempDir, "晶蝶-枫丹-测试短线.json");
            File.WriteAllText(shortFile, """
                {
                  "positions": [
                    { "type": "teleport", "x": 0, "y": 0 },
                    { "type": "path", "x": 30, "y": 40 }
                  ]
                }
                """);

            var longWalkFile = Path.Combine(tempDir, "晶蝶-枫丹-测试长步行.json");
            File.WriteAllText(longWalkFile, """
                {
                  "positions": [
                    { "type": "teleport", "x": 0, "y": 0 },
                    { "type": "path", "x": 200, "y": 0 },
                    { "type": "path", "x": 200, "y": 100 }
                  ]
                }
                """);

            Assert.Equal(100, CrystalFlyRoutePlanner.ScoreRoute(shortFile, true));
            Assert.Equal(70, CrystalFlyRoutePlanner.ScoreRoute(longWalkFile, true));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"D:\User\AutoPathing\食材与炼金\晶蝶\晶蝶-挪德卡莱-叮铃哐啷蛋卷工厂-01.json", "挪德卡莱")]
    [InlineData("晶蝶-纳塔-柴薪之丘 .json", "纳塔")]
    [InlineData("晶蝶-枫丹-塔拉塔海谷屏.json", "枫丹")]
    [InlineData("晶蝶-蒙德-风龙废墟下方.json", "蒙德")]
    [InlineData("晶蝶-璃月-孤云阁.json", "璃月")]
    [InlineData("晶蝶-稻妻-踏鞴砂-12个.json", "稻妻")]
    [InlineData("晶蝶-须弥-阿如村.json", "须弥")]
    [InlineData("晶蝶-璃月-层岩巨渊.json", "层岩巨渊")]
    [InlineData("unknown_route.json", null)]
    public void TryExtractRegion_MatchesKnownRegions(string filePath, string? expected)
    {
        Assert.Equal(expected, CrystalFlyRoutePlanner.TryExtractRegion(filePath));
    }

    [Fact]
    public void TryExtractFailedSwitchRegion_ReadsMessageAndNestedInnerExceptions()
    {
        Assert.Equal("挪德卡莱", CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion("传送失败：切换区域[挪德卡莱]失败"));

        var inner = new Exception("切换区域[挪德卡莱]失败");
        var wrapped = new InvalidOperationException("传送失败", inner);
        Assert.Equal("挪德卡莱", CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion(wrapped.Message, wrapped));

        Assert.Null(CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion("传送失败"));
        Assert.Null(CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion("传送失败", new InvalidOperationException("传送面板未打开")));
    }

    [Fact]
    public void FindMatchedFailedRegion_MatchesSubRegionUnderFailedCountryOnly()
    {
        Assert.Equal("璃月", CrystalFlyRoutePlanner.FindMatchedFailedRegion("晶蝶-璃月-层岩巨渊.json", ["璃月"]));
        Assert.Null(CrystalFlyRoutePlanner.FindMatchedFailedRegion("晶蝶-璃月-孤云阁.json", ["层岩巨渊"]));
        Assert.Equal("挪德卡莱", CrystalFlyRoutePlanner.FindMatchedFailedRegion("晶蝶-挪德卡莱-霜月之坊-01.json", ["挪德卡莱"]));
        Assert.Null(CrystalFlyRoutePlanner.FindMatchedFailedRegion("晶蝶-枫丹-塔拉塔海谷屏.json", ["挪德卡莱"]));
    }

    [Theory]
    [InlineData("七天神像", true)]
    [InlineData("七天神像-风", true)]
    [InlineData("传送锚点", true)]
    [InlineData("烹饪", true)]
    [InlineData("合成", true)]
    [InlineData("坐下", true)]
    [InlineData("调查", true)]
    [InlineData("开启", true)]
    [InlineData("晶核", false)]
    [InlineData("风晶蝶", false)]
    [InlineData("水晶蝶", false)]
    [InlineData("雷晶蝶", false)]
    [InlineData("岩晶蝶", false)]
    [InlineData("晶螺", false)]
    [InlineData("", false)] // 空白帧在调用本函数前已由 AutoPickTrigger 提前拦截，此处确认纯函数自身不误报
    public void AutoPickTrigger_IsFastPickBlockedText_BlocksStatueAndAllowsCrystalFlies(string text, bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, AutoPickTrigger.IsFastPickBlockedText(text));
    }
}
