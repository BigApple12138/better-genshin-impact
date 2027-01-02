using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.Pulonia.Executors;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.CommonTests;

/// <summary>
/// 验证切队后阵亡角色视觉初筛：仅空血条且灰白低饱和度头像命中，满血/残血红血/场上角色/草地背景均不误报。
/// </summary>
public sealed class PartyDeadAvatarDetectorTests
{
    private static readonly Rect[] IndexRects1080P =
    [
        new(1859, 256, 28, 24),
        new(1859, 352, 28, 24),
        new(1859, 448, 28, 24),
        new(1859, 544, 28, 24),
    ];

    private static readonly Rect[] IconRects1080P =
    [
        new(1765, 225, 76, 76),
        new(1765, 315, 76, 76),
        new(1765, 410, 76, 76),
        new(1765, 500, 76, 76),
    ];

    [Fact]
    public void FindSuspectedDeadSlots_AllAlive_ReturnsEmpty()
    {
        using var frame = CreateAliveFrame();

        var dead = PartyDeadAvatarDetector.FindSuspectedDeadSlots(frame, IndexRects1080P, IconRects1080P, activeSlotIndex: 1, assetScale: 1.0);

        Assert.Empty(dead);
    }

    [Fact]
    public void FindSuspectedDeadSlots_LowRedHp_DoesNotTriggerDead()
    {
        using var frame = CreateAliveFrame();
        // 2 号位绘制残血红血条（亮红 BGR），头像保持彩色
        var hp2 = new Rect(1859 - 170, 352 + 24, 18, 8);
        Cv2.Rectangle(frame, new Rect(1859 - 170, 352 + 24, 72, 8), new Scalar(35, 35, 35), -1);
        Cv2.Rectangle(frame, hp2, new Scalar(50, 50, 245), -1);

        var dead = PartyDeadAvatarDetector.FindSuspectedDeadSlots(frame, IndexRects1080P, IconRects1080P, activeSlotIndex: 1, assetScale: 1.0);

        Assert.Empty(dead);
    }

    [Fact]
    public void FindSuspectedDeadSlots_DeadSlotOnly_ReturnsExactSlot()
    {
        using var frame = CreateAliveFrame();
        // 3 号位：暗灰空血槽（混少量暗草地色不应误判为绿血）+ 灰白低饱和度头像
        Cv2.Rectangle(frame, new Rect(1859 - 170, 448 + 24, 72, 8), new Scalar(50, 75, 55), -1);
        Cv2.Rectangle(frame, IconRects1080P[2], new Scalar(120, 120, 120), -1);

        var dead = PartyDeadAvatarDetector.FindSuspectedDeadSlots(frame, IndexRects1080P, IconRects1080P, activeSlotIndex: 1, assetScale: 1.0);

        Assert.Equal([3], dead);
    }

    [Fact]
    public void FindSuspectedDeadSlots_ActiveSlotIgnored_AndColoredAvatarWithEmptyBarIgnored()
    {
        using var frame = CreateAliveFrame();
        // 2 号位为当前场上角色，即使遮挡为空血+灰头像也不应判定为后台阵亡
        Cv2.Rectangle(frame, new Rect(1859 - 170, 352 + 24, 72, 8), new Scalar(40, 40, 40), -1);
        Cv2.Rectangle(frame, IconRects1080P[1], new Scalar(100, 100, 100), -1);

        // 4 号位虽然血条区域被遮成暗色，但头像仍是鲜艳彩色，不应误判阵亡
        Cv2.Rectangle(frame, new Rect(1859 - 170, 544 + 24, 72, 8), new Scalar(40, 40, 40), -1);

        var dead = PartyDeadAvatarDetector.FindSuspectedDeadSlots(frame, IndexRects1080P, IconRects1080P, activeSlotIndex: 2, assetScale: 1.0);

        Assert.Empty(dead);
    }

    [Fact]
    public void FindSuspectedDeadSlots_BrightGrayDeadAvatar_DetectedAndRedHpWithGrayAvatarIgnored()
    {
        using var frame = CreateAliveFrame();
        // 2 号位：空血条 + 高亮度略偏灰阵亡头像（HSV 饱和度约 32，新阈值 40 下应命中）
        Cv2.Rectangle(frame, new Rect(1859 - 170, 352 + 24, 72, 8), new Scalar(45, 45, 45), -1);
        Cv2.Rectangle(frame, IconRects1080P[1], new Scalar(175, 175, 200), -1);

        // 3 号位：仍有红血条，即使头像低饱和度也绝不误判阵亡
        Cv2.Rectangle(frame, new Rect(1859 - 170, 448 + 24, 72, 8), new Scalar(35, 35, 35), -1);
        Cv2.Rectangle(frame, new Rect(1859 - 170, 448 + 24, 18, 8), new Scalar(50, 50, 245), -1);
        Cv2.Rectangle(frame, IconRects1080P[2], new Scalar(130, 130, 130), -1);

        var dead = PartyDeadAvatarDetector.FindSuspectedDeadSlots(frame, IndexRects1080P, IconRects1080P, activeSlotIndex: 1, assetScale: 1.0);
        Assert.Equal([2], dead);
    }

    [Fact]
    public void ShouldCheckDeadAvatarsBeforeStart_CoversCombatAndWorldTasksOnly()
    {
        foreach (var id in new[]
                 {
                     "smart_daily_commission", "auto_domain", "auto_boss",
                     "auto_ley_line_outcrop", "auto_stygian_onslaught",
                     "auto_crystal_fly", "smart_story_quest", "auto_map_unlock", "resin_plan"
                 })
        {
            Assert.True(PartyDeadAvatarDetector.ShouldCheckBeforeSoloTask(id));
            Assert.True(PuloniaSoloTaskExecutor.ShouldCheckDeadAvatarsBeforeStart(id));
        }

        foreach (var excluded in new[] { "claim_mail", "auto_wonderland", "serenitea_pot_rewards", "claim_daily_rewards" })
        {
            Assert.False(PartyDeadAvatarDetector.ShouldCheckBeforeSoloTask(excluded));
            Assert.False(PuloniaSoloTaskExecutor.ShouldCheckDeadAvatarsBeforeStart(excluded));
        }
    }

    private static Mat CreateAliveFrame()
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(60, 80, 65));
        for (var i = 0; i < 4; i++)
        {
            var idx = IndexRects1080P[i];
            var hpRect = new Rect(idx.X - 170, idx.Y + 24, 72, 8);
            // 高亮绿血条 (BGR: 80, 235, 110)
            Cv2.Rectangle(frame, hpRect, new Scalar(80, 235, 110), -1);
            // 鲜艳彩色头像（高饱和度）
            Cv2.Rectangle(frame, IconRects1080P[i], new Scalar(220, 140, 60), -1);
        }

        return frame;
    }
}
