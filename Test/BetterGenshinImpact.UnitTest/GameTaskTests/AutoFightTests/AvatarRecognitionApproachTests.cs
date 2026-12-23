using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

/// <summary>
/// 持续索敌同帧受控轻贴近的血条判定单元测试：覆盖分辨率缩放、滞回区间、传奇/Boss 血条与水平偏离门控。
/// </summary>
public sealed class AvatarRecognitionApproachTests
{
    /// <summary>
    /// 远距常规血条且已对准中心（1080P 与 4K 缩放一致）：允许开始贴近且不应立刻停止。
    /// </summary>
    [Theory]
    [InlineData(5, 1.0, 0, 1920)]
    [InlineData(10, 2.0, 120, 3840)]
    public void FarNormalAlignedBar_StartsAndKeepsApproaching(
        int barHeight,
        double assetScale,
        double offsetX,
        int frameWidth)
    {
        Assert.True(AvatarRecognition.ShouldApproachTargetBar(barHeight, assetScale, offsetX, frameWidth, isLegendaryBar: false));
        Assert.False(AvatarRecognition.ShouldStopApproachForBar(barHeight, assetScale, offsetX, frameWidth, isLegendaryBar: false));
    }

    /// <summary>
    /// 近距血条：不触发新贴近，且正在进行的贴近必须停止（近身只松 W，绝不后退）。
    /// </summary>
    [Fact]
    public void CloseNormalBar_DoesNotStartAndStopsApproaching()
    {
        Assert.False(AvatarRecognition.ShouldApproachTargetBar(8, 1.0, 0, 1920, isLegendaryBar: false));
        Assert.True(AvatarRecognition.ShouldStopApproachForBar(8, 1.0, 0, 1920, isLegendaryBar: false));
    }

    /// <summary>
    /// 滞回区间（归一化高度 6.5~7.5）：既不新触发贴近，也不立刻打断已开始的脉冲。
    /// </summary>
    [Fact]
    public void HysteresisBand_NeitherStartsNorImmediatelyStops()
    {
        Assert.False(AvatarRecognition.ShouldApproachTargetBar(7, 1.0, 0, 1920, isLegendaryBar: false));
        Assert.False(AvatarRecognition.ShouldStopApproachForBar(7, 1.0, 0, 1920, isLegendaryBar: false));
    }

    /// <summary>
    /// 传奇/Boss 顶部血条高度不代表距离：禁止触发贴近，且正在贴近时立刻停止。
    /// </summary>
    [Fact]
    public void LegendaryBossBar_NeverApproachesAndAlwaysStops()
    {
        Assert.False(AvatarRecognition.ShouldApproachTargetBar(5, 1.0, 0, 1920, isLegendaryBar: true));
        Assert.True(AvatarRecognition.ShouldStopApproachForBar(5, 1.0, 0, 1920, isLegendaryBar: true));
    }

    /// <summary>
    /// 血条偏离画面中心过远：暂不贴近，等待视角转向对准后再前移。
    /// </summary>
    [Fact]
    public void OffCenterBar_DoesNotStartApproaching()
    {
        Assert.False(AvatarRecognition.ShouldApproachTargetBar(5, 1.0, 400, 1920, isLegendaryBar: false));
    }
}
