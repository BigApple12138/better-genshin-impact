using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GuideRoute.Pointer;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 第一、第二阶段全托管能力的单元测试：双模型路由、通知事件注册、自动切队策略、
/// 会话重置、接管超时策略解析以及无底图小地图位移检测。
/// </summary>
public sealed class SmartDualModelAndSurvivalTests
{
    [Fact]
    public void NotificationEvents_IncludeSmartTaskEvents()
    {
        var codes = NotificationEvent.GetAll().Select(e => e.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("smart.start", codes);
        Assert.Contains("smart.end", codes);
        Assert.Contains("smart.takeover", codes);
    }

    [Theory]
    [InlineData("abort", SmartTakeoverResolution.Abort)]
    [InlineData("ABORT", SmartTakeoverResolution.Abort)]
    [InlineData("skip", SmartTakeoverResolution.SkipStep)]
    [InlineData("", SmartTakeoverResolution.SkipStep)]
    [InlineData(null, SmartTakeoverResolution.SkipStep)]
    public void ResolveTakeoverTimeoutAction_MapsProperly(string? raw, SmartTakeoverResolution expected)
    {
        Assert.Equal(expected, SmartTaskConfig.ResolveTakeoverTimeoutAction(raw));
    }

    [Fact]
    public void SelectCommissionModelTier_RoutesCorrectly()
    {
        var mainObs = new GameObservation { UiState = SmartUiState.MainUi, StepsUsed = 2 };

        // 未启用或试运行始终走强模型
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(false, false, mainObs, 0, 0));
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, true, mainObs, 0, 0));

        // 常规主界面推进走快视觉模型
        Assert.Equal(SmartModelTier.FastExecutor,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, mainObs, 2, 0));

        // 首步走强模型
        var firstObs = new GameObservation { UiState = SmartUiState.MainUi, StepsUsed = 0 };
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, firstObs, 0, 0));

        // 上步失败走强模型
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, mainObs, 1, 0, lastToolFailed: true));

        // StuckWarning 走强模型
        var stuckObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            StepsUsed = 2,
            StuckWarning = "连续卡滞"
        };
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, stuckObs, 1, 0));

        // 非主界面走强模型
        var menuObs = new GameObservation { UiState = SmartUiState.HandbookCommission, StepsUsed = 2 };
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, menuObs, 1, 0));

        // 完成数增加走强模型
        var doneIncObs = new GameObservation
        {
            UiState = SmartUiState.MainUi,
            StepsUsed = 2,
            Commissions = new CommissionList(true, 1, 4, [], "")
        };
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, doneIncObs, 1, 0));

        // 连续 8 步快模型后强模型校准
        Assert.Equal(SmartModelTier.Planner,
            SmartDailyCommissionTask.SelectCommissionModelTier(true, false, mainObs, SmartModelRoutingPolicy.MaxFastStepsBeforeAudit, 0));
    }

    [Fact]
    public void ShouldAutoSelectPartyForFight_MatchesSensitiveTargetsAndDeduplicates()
    {
        // 命中狂风之核关键词
        var hit = AutoFightSkill.ShouldAutoSelectPartyForFight(
            enableAutoPartySwitch: true,
            llmPartySelectEnabled: true,
            commissionTitle: "紧急事件",
            trackerText: "消灭狂风之核 0/1",
            alreadySwitchedKey: null,
            out var key,
            out var hint);
        Assert.True(hit);
        Assert.NotEmpty(key);
        Assert.Contains("狂风之核", hint);

        // 同一委托去重不再触发
        var repeat = AutoFightSkill.ShouldAutoSelectPartyForFight(
            enableAutoPartySwitch: true,
            llmPartySelectEnabled: true,
            commissionTitle: "紧急事件",
            trackerText: "消灭狂风之核 0/1",
            alreadySwitchedKey: key,
            out _,
            out _);
        Assert.False(repeat);

        // 开关关闭不触发
        Assert.False(AutoFightSkill.ShouldAutoSelectPartyForFight(
            true, false, "紧急事件", "消灭狂风之核 0/1", null, out _, out _));
        Assert.False(AutoFightSkill.ShouldAutoSelectPartyForFight(
            false, true, "紧急事件", "消灭狂风之核 0/1", null, out _, out _));

        // 普通丘丘人不触发频繁切队
        Assert.False(AutoFightSkill.ShouldAutoSelectPartyForFight(
            true, true, "丘丘人的一小步", "消灭所有魔物 0/8", null, out _, out _));
    }

    [Fact]
    public void SessionReset_ClearsCommissionPartyAndReviveCount_PreservesActivePartyName()
    {
        var session = new SmartSkillSession
        {
            ActivePartyName = "对空队",
            PartySwitchedForCommissionKey = "紧急事件",
            StatueRecoverCount = 2
        };

        session.ResetForCompletedOrSwitchedCommission();

        Assert.Equal("对空队", session.ActivePartyName);
        Assert.Null(session.PartySwitchedForCommissionKey);
        Assert.Equal(0, session.StatueRecoverCount);
    }

    [Fact]
    public void MiniMapMotionDetector_DetectsStaticAndShiftedTexture_AndDisposesIdempotently()
    {
        using var baseTex = CreateHighTextureMap(MiniMapPairMatcher.Size);
        using var shiftedTex = ShiftImage(baseTex, dx: 12, dy: 0);

        using var detector = new MiniMapMotionDetector();
        var first = detector.UpdateFromGray212(baseTex);
        Assert.False(first.Matched);

        var staticSample = detector.UpdateFromGray212(baseTex);
        Assert.True(staticSample.Matched);
        Assert.True(staticSample.DisplacementPixels < MiniMapMotionDetector.StallDisplacementPixels,
            $"静止帧位移应小于 {MiniMapMotionDetector.StallDisplacementPixels}px，实际 {staticSample.DisplacementPixels:0.##}px");

        var shiftedSample = detector.UpdateFromGray212(shiftedTex);
        Assert.True(shiftedSample.Matched);
        Assert.InRange(shiftedSample.DisplacementPixels, 9.0, 15.0);

        detector.Reset();
        var afterReset = detector.UpdateFromGray212(shiftedTex);
        Assert.False(afterReset.Matched);

        detector.Dispose();
        detector.Dispose();
    }

    [Fact]
    public void BuildPathMatchTitles_ResolvesTimmieAliasAndCandidateEntries()
    {
        var list = new CommissionList(true, 3, 4,
            [new CommissionEntry(0, "鸽子、鸭子、小孩子", "鸽子、鸭子、小孩子")],
            "");
        var titles = TeleportNearObjectiveSkill.BuildPathMatchTitles(null, "与提米对话 104m", list);

        Assert.Contains("鸽子、鸭子、小孩子", titles);
        Assert.Equal("鸽子、鸭子、小孩子", titles[0]);
    }

    private static Mat CreateHighTextureMap(int size)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, new Scalar(120));
        var rng = new Random(42);
        for (var i = 0; i < 60; i++)
        {
            var x = rng.Next(25, size - 25);
            var y = rng.Next(25, size - 25);
            var radius = rng.Next(4, 10);
            var shade = rng.Next(2) == 0 ? new Scalar(25) : new Scalar(235);
            Cv2.Circle(mat, new Point(x, y), radius, shade, -1);
            Cv2.Rectangle(mat, new Rect(Math.Max(0, x - 3), Math.Max(0, y - 3), 7, 7), new Scalar(rng.Next(0, 255)), 1);
        }

        return mat;
    }

    private static Mat ShiftImage(Mat src, int dx, int dy)
    {
        using var affine = new Mat(2, 3, MatType.CV_64FC1);
        affine.Set(0, 0, 1.0);
        affine.Set(0, 1, 0.0);
        affine.Set(0, 2, (double)dx);
        affine.Set(1, 0, 0.0);
        affine.Set(1, 1, 1.0);
        affine.Set(1, 2, (double)dy);
        var dst = new Mat();
        Cv2.WarpAffine(src, dst, affine, src.Size(), InterpolationFlags.Linear, BorderTypes.Constant, new Scalar(120));
        return dst;
    }
}
