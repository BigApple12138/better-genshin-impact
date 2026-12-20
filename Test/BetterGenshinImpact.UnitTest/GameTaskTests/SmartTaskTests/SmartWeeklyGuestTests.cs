using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能七日历练（来客挑战）的室内追踪标识别、帧差防卡死、F 提示认人、通用移动与决策循环单元测试。
/// </summary>
public class SmartWeeklyGuestTests
{
    /// <summary>
    /// MoveCharacterSkill 应正确解析单向、斜向与空方向按键映射。
    /// </summary>
    [Fact]
    public void MoveCharacterSkill_ParseDirectionKeys_MapsDirections()
    {
        Assert.Equal(new[] { User32.VK.VK_W }, MoveCharacterSkill.ParseDirectionKeys("forward"));
        Assert.Equal(new[] { User32.VK.VK_W, User32.VK.VK_A }, MoveCharacterSkill.ParseDirectionKeys("forward_left"));
        Assert.Equal(new[] { User32.VK.VK_S, User32.VK.VK_D }, MoveCharacterSkill.ParseDirectionKeys("backward_right"));
        Assert.Empty(MoveCharacterSkill.ParseDirectionKeys("none"));
    }

    /// <summary>
    /// SplitTurnSteps 应把大幅转视角拆分为平滑小步且总和严格等于输入值。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(450)]
    [InlineData(-375)]
    public void MoveCharacterSkill_SplitTurnSteps_SumsExactlyToInput(int turnX)
    {
        var steps = MoveCharacterSkill.SplitTurnSteps(turnX);
        var sum = 0;
        foreach (var step in steps)
        {
            Assert.InRange(step, -120, 120);
            sum += step;
        }

        Assert.Equal(turnX, sum);
    }

    /// <summary>
    /// 蓝色竖版卡牌星标检测应命中视野内竖长蓝色卡牌图标，并忽略小地图、角色本体与横长蓝色条。
    /// </summary>
    [Fact]
    public void WalkToTrackedNpcSkill_DetectBlueCardMarkerCenter_FindsVerticalCardAndIgnoresExcludedZones()
    {
        using var bgr = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(35, 30, 30));

        // 1. 左上小地图蓝色卡牌图标（应忽略）
        Cv2.Rectangle(bgr, new Rect(150, 150, 28, 38), new Scalar(230, 170, 110), -1);
        // 2. 画面中央角色本体区域蓝色服饰干扰（应忽略）
        Cv2.Rectangle(bgr, new Rect(940, 620, 36, 48), new Scalar(230, 170, 110), -1);
        // 3. 横长蓝色干扰条（宽高比不符合竖版卡牌，应忽略）
        Cv2.Rectangle(bgr, new Rect(700, 280, 90, 26), new Scalar(230, 170, 110), -1);
        // 4. 视野内真实蓝色竖版卡牌星标（1080P 下约 42x58，宽高比 0.72，BGR 对应 H≈110）
        Cv2.Rectangle(bgr, new Rect(1060, 290, 42, 58), new Scalar(225, 165, 110), -1);

        var center = WalkToTrackedNpcSkill.DetectBlueCardMarkerCenter(bgr);

        Assert.NotNull(center);
        Assert.InRange(center.Value.X, 1060, 1102);
        Assert.InRange(center.Value.Y, 290, 348);
    }

    /// <summary>
    /// 金色追踪标检测应准确命中视野内的金色菱形标，并忽略角色本体区域与左上小地图内的金色干扰。
    /// </summary>
    [Fact]
    public void WalkToTrackedNpcSkill_DetectGoldMarkerCenter_FindsValidMarkerAndIgnoresExcludedZones()
    {
        using var bgr = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(30, 25, 25));

        // 1. 左上小地图干扰（应忽略）
        Cv2.Rectangle(bgr, new Rect(120, 120, 30, 30), new Scalar(30, 210, 255), -1);
        // 2. 画面中央角色本体区域金色衣物干扰（应忽略）
        Cv2.Rectangle(bgr, new Rect(940, 620, 36, 36), new Scalar(30, 210, 255), -1);
        // 3. 暗暖黄色木墙/抱枕干扰（V=190 低于高光峰值阈值，应忽略）
        Cv2.Rectangle(bgr, new Rect(760, 340, 32, 32), new Scalar(30, 150, 190), -1);
        // 4. 视野中右上方真实金色追踪标（应命中）
        Cv2.Rectangle(bgr, new Rect(1320, 340, 28, 28), new Scalar(40, 215, 255), -1);

        var center = WalkToTrackedNpcSkill.DetectGoldMarkerCenter(bgr);

        Assert.NotNull(center);
        Assert.InRange(center.Value.X, 1320, 1348);
        Assert.InRange(center.Value.Y, 340, 368);
    }

    /// <summary>
    /// 帧差运动检测应区分静止卡死画面（低分）与正常移动画面（高分）。
    /// </summary>
    [Fact]
    public void WalkToTrackedNpcSkill_ComputeFrameMotionScore_DistinguishesStallFromMotion()
    {
        using var frameA = new Mat(36, 64, MatType.CV_8UC1, new Scalar(100));
        using var frameSame = new Mat(36, 64, MatType.CV_8UC1, new Scalar(101));
        using var frameMoved = new Mat(36, 64, MatType.CV_8UC1, new Scalar(140));

        var stallScore = WalkToTrackedNpcSkill.ComputeFrameMotionScore(frameA, frameSame);
        var moveScore = WalkToTrackedNpcSkill.ComputeFrameMotionScore(frameA, frameMoved);

        Assert.True(stallScore < 4.0);
        Assert.True(moveScore > 20.0);
    }

    /// <summary>
    /// F 交互提示匹配应忽略「坐下」干扰、支持精确匹配及 1 字 OCR 错别字容错。
    /// </summary>
    [Fact]
    public void WalkToTrackedNpcSkill_MatchesTargetPrompt_FiltersSitAndToleratesOneCharTypo()
    {
        Assert.False(WalkToTrackedNpcSkill.MatchesTargetPrompt(["坐下", "小王子"], "巴顿", out _));
        Assert.True(WalkToTrackedNpcSkill.MatchesTargetPrompt(["坐下", "巴顿"], "巴顿", out var exact));
        Assert.Equal("巴顿", exact);

        Assert.True(WalkToTrackedNpcSkill.MatchesTargetPrompt(["玛乔莉"], "玛乔丽", out var fuzzy));
        Assert.Equal("玛乔莉", fuzzy);
    }

    /// <summary>
    /// 七日历练用户提示词应投影为来客语义 JSON 并包含室内寻路与微调工具名。
    /// </summary>
    [Fact]
    public void SmartWeeklyGuestPrompt_BuildUserPrompt_UsesGuestSemantics()
    {
        var snapshot = new SmartTavernStateSnapshot
        {
            StrategyName = "8.雷神柯莱刻晴[推荐]",
            MatchesPlayed = 1,
            MaxMatches = 4,
            MatchesSucceeded = 1,
            CompletedBosses = ["巴顿"],
            SkippedBosses = ["久利须"],
        };

        var prompt = SmartWeeklyGuestPrompt.BuildUserPrompt(
            snapshot,
            ["walk_to_tracked_npc", "move_character", "ocr_screen", "play_tcg_duel", "record_guest_result", "finish_task"],
            hasScreenshot: true);

        Assert.Contains("completed_guests", prompt);
        Assert.Contains("skipped_guests", prompt);
        Assert.Contains("巴顿", prompt);
        Assert.Contains("久利须", prompt);
        Assert.Contains("walk_to_tracked_npc", prompt);
        Assert.Contains("move_character", prompt);
    }

    /// <summary>
    /// 使用七日历练参数配置 SmartTavernChallengeLoop 时，应支持 record_guest_result(guest=...) 并正常完成循环。
    /// </summary>
    [Fact]
    public async Task WeeklyGuestLoop_NormalFlow_TracksGuestsAndFinishes()
    {
        var limits = new SmartTavernLimits(MaxMatches: 4, MaxLlmCalls: 0, MaxMinutes: 30, IncludeSeriousShowdown: false, StrategyName: "8.雷神柯莱刻晴[推荐]");
        var loop = new SmartTavernChallengeLoop(
            limits,
            NullLogger.Instance,
            taskDisplayName: "智能七日历练",
            recordToolName: SmartWeeklyGuestTask.ToolRecordGuestResult,
            recordTargetArgName: "guest",
            targetDisplayName: "来客");

        var decisions = new Queue<SmartDecision>(new[]
        {
            new SmartDecision("walk_to_tracked_npc", new JObject { ["target_name"] = "巴顿", ["seconds"] = 12 }, "室内寻路前往巴顿"),
            new SmartDecision("interact", new JObject(), "按 F 与巴顿对话"),
            new SmartDecision("play_tcg_duel", new JObject(), "进入牌局自动打牌"),
            new SmartDecision("record_guest_result", new JObject { ["guest"] = "巴顿", ["outcome"] = "completed", ["note"] = "胜利" }, "记录巴顿完成"),
            new SmartDecision("finish_task", new JObject { ["reason"] = "all_completed", ["summary"] = "本周来客挑战已完成" }, "结束任务"),
        });

        var result = await loop.RunAsync(
            (_, _) => Task.FromResult<(SmartDecision?, string?)>((decisions.Dequeue(), "{}")),
            (decision, _) => Task.FromResult(decision.Tool == "play_tcg_duel"
                ? new SmartToolResult(true, "duel_finished", "对局结束")
                : new SmartToolResult(true, "arrived_target", "已到达")),
            CancellationToken.None,
            maxStepsWithoutProgress: 35);

        Assert.Equal(SmartTavernLoopOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.MatchesPlayed);
        Assert.Equal(1, result.MatchesSucceeded);
        Assert.Contains("巴顿", result.CompletedBosses);
        Assert.Empty(result.SkippedBosses);
    }
}
