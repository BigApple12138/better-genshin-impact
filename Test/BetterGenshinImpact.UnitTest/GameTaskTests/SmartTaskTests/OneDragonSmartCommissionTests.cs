using System.Reflection;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 验证智能每日委托已接入传统一条龙与 Pulonia 新一条龙默认顺序。
/// </summary>
public sealed class OneDragonSmartCommissionTests
{
    [Fact]
    public void BuiltInTaskNames_ContainsSmartDailyCommissionBeforeClaimDailyRewards()
    {
        var names = OneDragonTaskItem.BuiltInTaskNames;
        var smartIndex = -1;
        var claimIndex = -1;
        for (var i = 0; i < names.Count; i++)
        {
            if (names[i] == "智能每日委托") smartIndex = i;
            if (names[i] == "领取每日奖励") claimIndex = i;
        }

        Assert.True(smartIndex >= 0, "BuiltInTaskNames 应包含「智能每日委托」");
        Assert.True(claimIndex >= 0, "BuiltInTaskNames 应包含「领取每日奖励」");
        Assert.True(smartIndex < claimIndex, "「智能每日委托」应排在「领取每日奖励」之前");
        Assert.True(new OneDragonTaskItem("智能每日委托").IsBuiltIn);
    }

    [Fact]
    public void SmartDailyCommissionTask_DeclaresOneDragonOrderOne()
    {
        var attr = typeof(SmartDailyCommissionTask).GetCustomAttribute<SoloTaskInfoAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(1, attr!.OneDragonOrder);
    }
}
