using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 移动安全门（Freefall 架构移植）测试：硬危险优先、保守冲刺、水/深渊颜色探测。
/// </summary>
public sealed class LocomotionSafetyGateTests
{
    /// <summary>失焦最高优先：即使其它条件允许冲刺也暂停。</summary>
    [Fact]
    public void Decide_NotInFocus_Pauses()
    {
        var v = LocomotionSafetyGate.Decide(false, MotionStatus.Normal, false, false, false, 100, false, 0);
        Assert.Equal(LocomotionSafetyGate.Verdict.Pause, v);
    }

    /// <summary>空中优先下落攻击，避免取消滑翔摔死。</summary>
    [Fact]
    public void Decide_Fly_Plunges()
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Fly, false, false, false, 100, false, 0);
        Assert.Equal(LocomotionSafetyGate.Verdict.Plunge, v);
    }

    /// <summary>游泳/落水（Fly+水面）走停步改向脱困，而非反复下落攻击。</summary>
    [Fact]
    public void Decide_Swimming_StopReorientNotPlunge()
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Fly, true, false, false, 100, false, 0);
        Assert.Equal(LocomotionSafetyGate.Verdict.StopReorient, v);
    }

    /// <summary>冲刺滞回：已在冲时 30~40m 维持，未冲时 30~40m 不冲。</summary>
    [Theory]
    [InlineData(35.0, true, true)]
    [InlineData(35.0, false, false)]
    public void Decide_SprintHysteresis(double dist, bool sprinting, bool expectSprint)
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Normal, false, false, false, dist, false, 0, sprinting);
        Assert.Equal(expectSprint ? LocomotionSafetyGate.Verdict.Sprint : LocomotionSafetyGate.Verdict.Walk, v);
    }

    /// <summary>高处目标允许攀爬登顶；非高处误入攀爬才退出。</summary>
    [Theory]
    [InlineData(true, LocomotionSafetyGate.Verdict.Walk)]
    [InlineData(false, LocomotionSafetyGate.Verdict.ExitClimb)]
    public void Decide_Climb_HighPlaceAllowsClimb(bool highPlace, LocomotionSafetyGate.Verdict expected)
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Climb, false, false, false, 20, highPlace, 0);
        Assert.Equal(expected, v);
    }

    /// <summary>高处仅攀爬阶段豁免暗区（要翻的墙）；登顶后(Normal)恢复拦截防坠崖；水面仍拦截。</summary>
    [Fact]
    public void Decide_HighPlace_VoidExemptOnlyWhileClimbing()
    {
        // 攀爬中+高处+暗区 → 不拦截（继续爬墙）
        Assert.NotEqual(LocomotionSafetyGate.Verdict.StopReorient,
            LocomotionSafetyGate.Decide(true, MotionStatus.Climb, false, true, false, 20, true, 0));
        // 登顶后(Normal)+高处+暗区 → 拦截（防跑过平台对侧坠崖）
        Assert.Equal(LocomotionSafetyGate.Verdict.StopReorient,
            LocomotionSafetyGate.Decide(true, MotionStatus.Normal, false, true, false, 20, true, 0));
        // 水面仍拦截（非攀爬态）
        Assert.Equal(LocomotionSafetyGate.Verdict.StopReorient,
            LocomotionSafetyGate.Decide(true, MotionStatus.Normal, true, false, false, 20, true, 0));
    }

    /// <summary>近目标(≤8m)豁免深渊/停滞误报，但水面由 allowWater 单独控制，非水域任务仍应拦截。</summary>
    [Fact]
    public void Decide_NearTarget_SuppressesFalseHazard()
    {
        Assert.Equal(LocomotionSafetyGate.Verdict.Walk,
            LocomotionSafetyGate.Decide(true, MotionStatus.Normal, false, true, true, 2, false, 0, false, true));
        // 近目标遇到水面且未开启 allowWater 时仍需拦截
        Assert.Equal(LocomotionSafetyGate.Verdict.StopReorient,
            LocomotionSafetyGate.Decide(true, MotionStatus.Normal, true, false, false, 2, false, 0, false, true, allowWater: false));
        // 远目标仍拦截
        Assert.Equal(LocomotionSafetyGate.Verdict.StopReorient,
            LocomotionSafetyGate.Decide(true, MotionStatus.Normal, false, true, false, 100, false, 0, false, false));
    }

    /// <summary>攀爬优先退出。</summary>
    [Fact]
    public void Decide_Climb_Exits()
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Climb, false, false, false, 100, false, 0);
        Assert.Equal(LocomotionSafetyGate.Verdict.ExitClimb, v);
    }

    /// <summary>前方水/深渊/停滞/危险次数超限都停步改向。</summary>
    [Theory]
    [InlineData(true, false, false, 0)]
    [InlineData(false, true, false, 0)]
    [InlineData(false, false, true, 0)]
    [InlineData(false, false, false, 3)]
    public void Decide_Hazard_StopReorient(bool water, bool voidAhead, bool stalled, int hazard)
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Normal, water, voidAhead, stalled, 100, false, hazard);
        Assert.Equal(LocomotionSafetyGate.Verdict.StopReorient, v);
    }

    /// <summary>高处目标只步行不冲刺；长距离平地才冲刺；近距步行。</summary>
    [Theory]
    [InlineData(100.0, true, false)]
    [InlineData(100.0, false, true)]
    [InlineData(20.0, false, false)]
    public void Decide_SprintGating(double dist, bool highPlace, bool expectSprint)
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Normal, false, false, false, dist, highPlace, 0);
        Assert.Equal(expectSprint ? LocomotionSafetyGate.Verdict.Sprint : LocomotionSafetyGate.Verdict.Walk, v);
    }

    /// <summary>水面/深渊颜色判定（收紧蓝通道优势与色差，排除冷灰草地/阴影误报）。</summary>
    [Fact]
    public void ColorProbes_DetectWaterAndVoid()
    {
        Assert.True(LocomotionSafetyGate.IsWaterColor(new Vec3b(180, 120, 60)));
        Assert.False(LocomotionSafetyGate.IsWaterColor(new Vec3b(105, 95, 80)));
        Assert.False(LocomotionSafetyGate.IsWaterColor(new Vec3b(120, 110, 92)));
        Assert.False(LocomotionSafetyGate.IsWaterColor(new Vec3b(60, 120, 180)));
        Assert.True(LocomotionSafetyGate.IsVoidColor(new Vec3b(20, 20, 20)));
        Assert.False(LocomotionSafetyGate.IsVoidColor(new Vec3b(60, 120, 180)));
    }

    /// <summary>水域任务或已在水中时放行水面拦截（匀速游动，禁止冲刺）。</summary>
    [Fact]
    public void Decide_AllowWater_WalksInsteadOfStoppingOrSprinting()
    {
        var v = LocomotionSafetyGate.Decide(true, MotionStatus.Normal, true, false, false, 100, false, 0, allowWater: true);
        Assert.Equal(LocomotionSafetyGate.Verdict.Walk, v);
    }

    /// <summary>左右底部条带探测（避开中央角色）：侧条带着水才报水；仅中央着色不报。</summary>
    [Fact]
    public void ProbeForward_SamplesSideStrips_NotCenterCharacter()
    {
        int h = 720, w = 1280;
        int y0 = (int)(h * 0.86), y1 = (int)(h * 0.98);
        var left = new Rect((int)(w * 0.08), y0, (int)(w * 0.22), y1 - y0);
        var right = new Rect((int)(w * 0.70), y0, (int)(w * 0.22), y1 - y0);
        var center = new Rect((int)(w * 0.30), y0, (int)(w * 0.40), y1 - y0);

        // 侧条带着水 → 报水
        using var sideWater = new Mat(h, w, MatType.CV_8UC3, new Scalar(20, 20, 20));
        new Mat(sideWater, left).SetTo(new Scalar(180, 120, 60));
        new Mat(sideWater, right).SetTo(new Scalar(180, 120, 60));
        var (sw, _) = LocomotionSafetyGate.ProbeForward(sideWater);
        Assert.True(sw);

        // 仅中央（角色）着水、两侧暗 → 不报水（避免角色衣装误报）
        using var centerWater = new Mat(h, w, MatType.CV_8UC3, new Scalar(20, 20, 20));
        new Mat(centerWater, center).SetTo(new Scalar(180, 120, 60));
        var (cw, _) = LocomotionSafetyGate.ProbeForward(centerWater);
        Assert.False(cw);

        // 全暗 → 报深渊
        using var dark = new Mat(h, w, MatType.CV_8UC3, new Scalar(20, 20, 20));
        var (_, dv) = LocomotionSafetyGate.ProbeForward(dark);
        Assert.True(dv);
    }

    /// <summary>左右两侧均满足水面才判定被水包围；仅单侧见水（站在岸边）返回 false。</summary>
    [Fact]
    public void IsSurroundedByWater_RequiresBothSideStrips()
    {
        int h = 720, w = 1280;
        int y0 = (int)(h * 0.86), y1 = (int)(h * 0.98);
        var left = new Rect((int)(w * 0.08), y0, (int)(w * 0.22), y1 - y0);
        var right = new Rect((int)(w * 0.70), y0, (int)(w * 0.22), y1 - y0);

        using var oneSide = new Mat(h, w, MatType.CV_8UC3, new Scalar(40, 80, 40));
        new Mat(oneSide, left).SetTo(new Scalar(180, 120, 60));
        Assert.False(LocomotionSafetyGate.IsSurroundedByWater(oneSide));

        using var bothSides = new Mat(h, w, MatType.CV_8UC3, new Scalar(40, 80, 40));
        new Mat(bothSides, left).SetTo(new Scalar(180, 120, 60));
        new Mat(bothSides, right).SetTo(new Scalar(180, 120, 60));
        Assert.True(LocomotionSafetyGate.IsSurroundedByWater(bothSides));
    }

    /// <summary>回归 009.jpg 蒙德夜晚青石板桥面（仅单侧反光偏蓝）不应误判为水面；022.jpg 真实果酒湖应准确报水。</summary>
    [Fact]
    public void ProbeForward_NightBridgeStoneNotWater_RealLakeIsWater()
    {
        int h = 720, w = 1280;
        int y0 = (int)(h * 0.86), y1 = (int)(h * 0.98);
        var left = new Rect((int)(w * 0.08), y0, (int)(w * 0.22), y1 - y0);
        var right = new Rect((int)(w * 0.70), y0, (int)(w * 0.22), y1 - y0);

        // 009.jpg 蒙德桥面：左 BGR=(106,96,49)，右 BGR=(168,119,58)
        using var bridge = new Mat(h, w, MatType.CV_8UC3, new Scalar(80, 80, 60));
        new Mat(bridge, left).SetTo(new Scalar(106, 96, 49));
        new Mat(bridge, right).SetTo(new Scalar(168, 119, 58));
        var (bridgeWater, _) = LocomotionSafetyGate.ProbeForward(bridge);
        Assert.False(bridgeWater);

        // 022.jpg 果酒湖：双侧深水 BGR=(169,139,21)
        using var lake = new Mat(h, w, MatType.CV_8UC3, new Scalar(80, 80, 60));
        new Mat(lake, left).SetTo(new Scalar(169, 139, 21));
        new Mat(lake, right).SetTo(new Scalar(169, 139, 22));
        var (lakeWater, _) = LocomotionSafetyGate.ProbeForward(lake);
        Assert.True(lakeWater);

        // 单侧高置信度深水仍应拦截
        using var sideDeep = new Mat(h, w, MatType.CV_8UC3, new Scalar(40, 80, 40));
        new Mat(sideDeep, right).SetTo(new Scalar(169, 139, 21));
        var (sideDeepWater, _) = LocomotionSafetyGate.ProbeForward(sideDeep);
        Assert.True(sideDeepWater);
    }
}