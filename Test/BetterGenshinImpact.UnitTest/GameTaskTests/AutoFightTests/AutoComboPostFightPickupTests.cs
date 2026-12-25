using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoFight;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 验证自动连招战斗结束后的战后拾取门控逻辑。
/// </summary>
public sealed class AutoComboPostFightPickupTests
{
    private static AutoFightParam CreateParam(
        bool finishDetect = true,
        bool pickDrops = false,
        bool kazuha = false)
    {
        var param = (AutoFightParam)RuntimeHelpers.GetUninitializedObject(typeof(AutoFightParam));
        param.FightFinishDetectEnabled = finishDetect;
        param.PickDropsAfterFightEnabled = pickDrops;
        param.KazuhaPickupEnabled = kazuha;
        return param;
    }

    [Fact]
    public void ShouldRunPostFightPickup_EnabledAndFinishedNormally_ReturnsTrue()
    {
        Assert.True(AutoComboRunTask.ShouldRunPostFightPickup(true, false, CreateParam(pickDrops: true)));
        Assert.True(AutoComboRunTask.ShouldRunPostFightPickup(true, false, CreateParam(kazuha: true)));
        Assert.True(AutoComboRunTask.ShouldRunPostFightPickup(true, false, CreateParam(pickDrops: true, kazuha: true)));
    }

    [Fact]
    public void ShouldRunPostFightPickup_NotFinishedOrCancelledOrExternalFinishOrDisabled_ReturnsFalse()
    {
        var bothOn = CreateParam(pickDrops: true, kazuha: true);
        Assert.False(AutoComboRunTask.ShouldRunPostFightPickup(false, false, bothOn));
        Assert.False(AutoComboRunTask.ShouldRunPostFightPickup(true, true, bothOn));
        Assert.False(AutoComboRunTask.ShouldRunPostFightPickup(true, false, CreateParam(finishDetect: false, pickDrops: true, kazuha: true)));
        Assert.False(AutoComboRunTask.ShouldRunPostFightPickup(true, false, CreateParam(finishDetect: true, pickDrops: false, kazuha: false)));
    }
}
