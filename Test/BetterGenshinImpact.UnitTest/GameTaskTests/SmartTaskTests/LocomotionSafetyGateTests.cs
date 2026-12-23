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

    /// <summary>近目标(≤8m)豁免环境危险误报（教堂门口/台阶/护栏），避免贴脸 terrain_blocked。</summary>
    [Fact]
    public void Decide_NearTarget_SuppressesFalseHazard()
    {
        Assert.NotEqual(LocomotionSafetyGate.Verdict.StopReorient,
            LocomotionSafetyGate.Decide(true, MotionStatus.Normal, false, true, true, 2, false, 0, false, true));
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

    /// <summary>水面/深渊颜色判定。</summary>
    [Fact]
    public void ColorProbes_DetectWaterAndVoid()
    {
        Assert.True(LocomotionSafetyGate.IsWaterColor(new Vec3b(180, 120, 60)));
        Assert.False(LocomotionSafetyGate.IsWaterColor(new Vec3b(60, 120, 180)));
        Assert.True(LocomotionSafetyGate.IsVoidColor(new Vec3b(20, 20, 20)));
        Assert.False(LocomotionSafetyGate.IsVoidColor(new Vec3b(60, 120, 180)));
    }

    /// <summary>底部中央条带探测：合成水面帧应报水，合成暗帧应报深渊。</summary>
    [Fact]
    public void ProbeForward_DetectsWaterAndVoidStrips()
    {
        using var water = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(180, 120, 60));
        var (w, v) = LocomotionSafetyGate.ProbeForward(water);
        Assert.True(w);
        Assert.False(v);

        using var dark = new Mat(720, 1280, MatType.CV_8UC3, new Scalar(20, 20, 20));
        var (w2, v2) = LocomotionSafetyGate.ProbeForward(dark);
        Assert.False(w2);
        Assert.True(v2);
    }
}