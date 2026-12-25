using BetterGenshinImpact.GameTask.SmartTask;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 紫色任务追踪标记检测器的纯逻辑测试（用合成图像验证颜色/尺寸/区域过滤）。
/// </summary>
public sealed class QuestMarkerDetectorTests
{
    /// <summary>
    /// 追踪标记紫色（BGR，对应截图采样 RGB 195,154,255）。
    /// </summary>
    private static readonly Scalar MarkerPurpleBgr = new(255, 154, 195);

    /// <summary>
    /// 构造深色背景的合成游戏画面。
    /// </summary>
    private static Mat CreateFrame()
    {
        var mat = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(42, 32, 24));
        return mat;
    }

    /// <summary>
    /// 在指定中心绘制一个菱形色块，模拟追踪目标标记。
    /// </summary>
    private static void DrawDiamond(Mat mat, int centerX, int centerY, int radius)
    {
        var points = new[]
        {
            new Point(centerX, centerY - radius),
            new Point(centerX + radius, centerY),
            new Point(centerX, centerY + radius),
            new Point(centerX - radius, centerY)
        };
        Cv2.FillPoly(mat, [points], MarkerPurpleBgr, LineTypes.AntiAlias);
    }

    [Fact]
    public void DetectPixelCenter_PurpleDiamondInPlayArea_ReturnsCenter()
    {
        using var frame = CreateFrame();
        DrawDiamond(frame, 240, 315, 14);

        var center = QuestMarkerDetector.DetectPixelCenter(frame);

        Assert.NotNull(center);
        Assert.InRange(center!.Value.X, 238, 242);
        Assert.InRange(center.Value.Y, 313, 317);
    }

    [Fact]
    public void DetectPixelCenter_DiamondInsideMinimap_IsIgnored()
    {
        // 小地图内部的紫色图标不是主界面追踪标记
        using var frame = CreateFrame();
        DrawDiamond(frame, 100, 80, 12);

        Assert.Null(QuestMarkerDetector.DetectPixelCenter(frame));
    }

    [Fact]
    public void DetectPixelCenter_TooLargePurpleHudIcon_IsRejected()
    {
        // 元素爆发等右侧 HUD 紫色圆形图标尺寸远大于标记，应被尺寸过滤拒绝
        using var frame = CreateFrame();
        Cv2.Circle(frame, new Point(820, 560), 32, MarkerPurpleBgr, -1);

        Assert.Null(QuestMarkerDetector.DetectPixelCenter(frame));
    }

    [Fact]
    public void DetectPixelCenter_PurpleInCenterCharacterBody_IsIgnored()
    {
        // 屏幕中央角色本体区域（如雷电将军服饰/雷环）内的紫色块应被过滤，避免劫持转向
        using var frame = CreateFrame();
        DrawDiamond(frame, 640, 400, 14);

        Assert.Null(QuestMarkerDetector.DetectPixelCenter(frame));
    }

    [Fact]
    public void DetectPixelCenter_PurpleDiamondInFrontOfCharacter_IsDetected()
    {
        // 角色正前方稍偏左的气球追踪标记（1280x720 下约 543,345）不应被角色屏蔽框误过滤
        using var frame = CreateFrame();
        DrawDiamond(frame, 543, 345, 14);

        var center = QuestMarkerDetector.DetectPixelCenter(frame);

        Assert.NotNull(center);
        Assert.InRange(center!.Value.X, 541, 545);
        Assert.InRange(center.Value.Y, 343, 347);
    }

    [Fact]
    public void DetectPixelCenter_PurpleDiamondAboveHorizonCenter_IsStillDetected()
    {
        // 正前方地平线以上（y < 0.40）的真实远距追踪标记不应被角色屏蔽框误杀
        using var frame = CreateFrame();
        DrawDiamond(frame, 640, 220, 14);

        var center = QuestMarkerDetector.DetectPixelCenter(frame);

        Assert.NotNull(center);
        Assert.InRange(center!.Value.X, 638, 642);
        Assert.InRange(center.Value.Y, 218, 222);
    }

    [Fact]
    public void DetectPixelCenter_PurpleBurstIconInPartyHud_IsIgnored()
    {
        // 模拟八重神子紫色大招图标位于右侧队伍栏左侧（x≈0.82, y≈0.48）
        using var frame = CreateFrame();
        DrawDiamond(frame, 1050, 345, 14);

        Assert.Null(QuestMarkerDetector.DetectPixelCenter(frame));
    }

    [Fact]
    public void DetectPixelCenter_DistantLowSatMarkerAndNearMinimapEdge_IsDetected()
    {
        // 复现 027.jpg：x=0.20, y=0.25 位于收紧前 0.24x0.28 小地图屏蔽误杀区内，且白昼远距低饱和(S≈48,V≈160)
        using var frame = CreateFrame();
        var lowSatPurple = new Scalar(160, 130, 142); // BGR → HSV≈(132,48,160)
        var points = new[]
        {
            new Point(256, 180 - 14),
            new Point(256 + 14, 180),
            new Point(256, 180 + 14),
            new Point(256 - 14, 180)
        };
        Cv2.FillPoly(frame, [points], lowSatPurple, LineTypes.AntiAlias);

        var center = QuestMarkerDetector.DetectPixelCenter(frame);
        Assert.NotNull(center);
        Assert.InRange(center!.Value.X, 254, 258);
        Assert.InRange(center.Value.Y, 178, 182);
    }

    [Fact]
    public void DetectPixelCenter_CircularPurpleIconInPlayArea_IsRejectedByMaxFillRatio()
    {
        // 尺寸合法但填充率接近圆形（≈0.785 > 0.68）的紫色圆斑应被拒绝
        using var frame = CreateFrame();
        Cv2.Circle(frame, new Point(320, 320), 14, MarkerPurpleBgr, -1);

        Assert.Null(QuestMarkerDetector.DetectPixelCenter(frame));
    }

    [Fact]
    public void DetectPixelCenter_EmptyMat_ReturnsNull()
    {
        using var empty = new Mat();
        Assert.Null(QuestMarkerDetector.DetectPixelCenter(empty));
    }

    [Fact]
    public void DetectPixelCenter_IgnoreCharacterBodyMask_DetectsCenterMarkerOnlyWhenEnabled()
    {
        // 近距兜底开启 ignoreCharacterBodyMask 时可检测到角色本体区域内的紫色菱形，默认行为仍过滤
        using var frame = CreateFrame();
        DrawDiamond(frame, 640, 400, 14);

        Assert.Null(QuestMarkerDetector.DetectPixelCenter(frame));
        var center = QuestMarkerDetector.DetectPixelCenter(frame, ignoreCharacterBodyMask: true);
        Assert.NotNull(center);
        Assert.InRange(center!.Value.X, 638, 642);
        Assert.InRange(center.Value.Y, 398, 402);
    }
}
