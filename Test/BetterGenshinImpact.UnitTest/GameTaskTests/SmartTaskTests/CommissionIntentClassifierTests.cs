using BetterGenshinImpact.GameTask.SmartTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 每日委托任务意图分类器的纯逻辑测试。
/// </summary>
public sealed class CommissionIntentClassifierTests
{
    [Theory]
    [InlineData("持盾的危机 消灭所有魔物 0/5", CommissionIntent.Combat)]
    [InlineData("攀高危险 摧毁丘丘人哨塔 1/2", CommissionIntent.Combat)]
    [InlineData("圆滚滚的大团骚乱 击败所有史莱姆", CommissionIntent.Combat)]
    [InlineData("剩余时间：60秒 消灭所有魔物 0/5", CommissionIntent.Combat)]
    [InlineData("极速前进 在限定时间内抵达终点", CommissionIntent.TimedChallenge)]
    [InlineData("剩余时间：62秒 抵达终点", CommissionIntent.TimedChallenge)]
    [InlineData("剩余时间：44秒 消灭魔物会获得额外时间", CommissionIntent.TimedChallenge)]
    [InlineData("与凯瑟琳对话", CommissionIntent.Dialogue)]
    [InlineData("向艾琳回报", CommissionIntent.Dialogue)]
    [InlineData("调查发光点", CommissionIntent.Interact)]
    [InlineData("清扫风车旁的落叶", CommissionIntent.Interact)]
    [InlineData("跟随目标", CommissionIntent.Unknown)]
    [InlineData("", CommissionIntent.Unknown)]
    [InlineData(null, CommissionIntent.Unknown)]
    public void Classify_TrackerText_ReturnsExpectedIntent(string? trackerText, CommissionIntent expected)
    {
        Assert.Equal(expected, CommissionIntentClassifier.Classify(trackerText));
    }

    [Theory]
    [InlineData("剩余时间：58秒", true)]
    [InlineData("剩余时间：60秒 消灭所有魔物 0/5", true)]
    [InlineData("挑战剩余 45 秒", true)]
    [InlineData("在时间结束前抵达终点", true)]
    [InlineData("限定时间内抵达终点", false)]
    [InlineData("极速前进 436m", false)]
    [InlineData("持盾的危机 消灭所有魔物 0/5", false)]
    [InlineData(null, false)]
    public void IsActiveTimedChallenge_ReturnsExpected(string? trackerText, bool expected)
    {
        Assert.Equal(expected, CommissionIntentClassifier.IsActiveTimedChallenge(trackerText));
    }

    [Theory]
    [InlineData("持盾的危机 消灭所有魔物 0/5", true)]
    [InlineData("摧毁丘丘人哨塔 1/2", true)]
    [InlineData("攀高危险 前往丘丘人营地", false)]
    [InlineData("跟随目标", false)]
    [InlineData(null, false)]
    public void HasActiveCombatObjective_ReturnsExpected(string? trackerText, bool expected)
    {
        Assert.Equal(expected, CommissionIntentClassifier.HasActiveCombatObjective(trackerText));
    }
}
