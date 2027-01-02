using System.IO;
using System.Reflection;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoWonderland;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.ViewModel.SoloTaskSettings;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 智能奇域挑战单元测试：覆盖真实「暖冬欢趣乐园游」活动页解析、选图策略、按钮匹配、
/// 多人限制检测、LLM 动作安全校验、记忆库并发/损坏保护、以及任务注册与设置 ViewModel。
/// </summary>
public sealed class AutoWonderlandTests
{
    [Fact]
    public void ParseActivityPage_ParsesRealWinterWonderlandSnapshotAndFiltersNoise()
    {
        var items = new List<WonderlandOcrItem>
        {
            new("暖冬欢趣乐园游", 0.57, 0.17),
            new("玩法剩余时间：9天16小时", 0.56, 0.21),
            new("0 / 1200", 0.62, 0.28),
            new("查看奖励", 0.87, 0.29),
            new("[阶段内每日] 完成以下任意目标", 0.62, 0.40),
            new("0/3", 0.52, 0.43),
            new("游玩3次活动奇域", 0.61, 0.43),
            new("0秒/15分钟 游玩活动奇域总时长", 0.61, 0.46),
            new("[阶段] 完成以下任意目标", 0.60, 0.51),
            new("0/3", 0.52, 0.55),
            new("在房间中或组队游玩3次活动奇域", 0.64, 0.55),
            new("0秒/15分钟 在房间中或组队游玩活动奇域总时长", 0.64, 0.58),
            new("[阶段] 游玩6个不同的活动奇域", 0.61, 0.64),
            new("0/6", 0.52, 0.67),
            new("进行中", 0.86, 0.65),
            new("前往奇域专题", 0.15, 0.72),
            new("奇域收藏", 0.06, 0.96),
            new("第一人称射击", 0.14, 0.78),
            new("枪火：百波", 0.14, 0.92),
            new("塔防", 0.26, 0.78),
            new("2.9万", 0.28, 0.89),
            new("89.1%", 0.34, 0.89),
            new("保卫鸽们", 0.31, 0.92),
            new("模拟经营", 0.43, 0.78),
            new("冬夜盲盒店：单抽冰神", 0.48, 0.92),
            new("休闲益智", 0.60, 0.78),
            new("提瓦特漂流瓶", 0.66, 0.92),
            new("情景观赏", 0.81, 0.78),
            new("提瓦特名片", 0.83, 0.92),
            new("UID:102848035", 0.93, 0.98)
        };

        Assert.True(WonderlandEventParser.IsActivityPage(items));

        var snapshot = WonderlandEventParser.ParseActivityPage(items);
        Assert.Equal("暖冬欢趣乐园游", snapshot.ActivityTitle);
        Assert.Equal(0, snapshot.CurrentScore);
        Assert.Equal(1200, snapshot.MaxScore);
        Assert.Equal(0, snapshot.DailyCurrent);
        Assert.Equal(3, snapshot.DailyTarget);
        Assert.Equal(0, snapshot.RoomCurrent);
        Assert.Equal(3, snapshot.RoomTarget);
        Assert.Equal(0, snapshot.DistinctCurrent);
        Assert.Equal(6, snapshot.DistinctTarget);
        Assert.False(WonderlandEventParser.IsGoalSatisfied(snapshot));
        Assert.True(WonderlandEventParser.NeedsDistinctStages(snapshot));
        Assert.True(WonderlandEventParser.NeedsRoomPlay(snapshot));

        var cardNames = snapshot.VisibleCards.Select(c => c.Name).ToList();
        Assert.Contains("枪火：百波", cardNames);
        Assert.Contains("保卫鸽们", cardNames);
        Assert.Contains("冬夜盲盒店：单抽冰神", cardNames);
        Assert.Contains("提瓦特漂流瓶", cardNames);
        Assert.Contains("提瓦特名片", cardNames);
        Assert.DoesNotContain("塔防", cardNames);
        Assert.DoesNotContain("2.9万", cardNames);
        Assert.DoesNotContain("89.1%", cardNames);
        Assert.DoesNotContain("前往奇域专题", cardNames);

        var advanced = snapshot with { CurrentScore = 200, DailyCurrent = 1, RoomCurrent = 1, DistinctCurrent = 1 };
        Assert.True(WonderlandEventParser.HasProgressAdvanced(snapshot, advanced));
        Assert.False(WonderlandEventParser.HasProgressAdvanced(advanced, advanced));

        var completed = snapshot with { DailyCurrent = 3, RoomCurrent = 3, DistinctCurrent = 6 };
        Assert.True(WonderlandEventParser.IsGoalSatisfied(completed));
    }

    [Fact]
    public void PickNextCandidateStage_RespectsDistinctPlayedBlockedVerifiedAndKeywords()
    {
        var cards = new List<WonderlandStageCard>
        {
            new("枪火：百波", 0.14, 0.92, 20),
            new("保卫鸽们", 0.31, 0.92, 60),
            new("提瓦特漂流瓶", 0.66, 0.92, 100),
            new("提瓦特名片", 0.83, 0.92, 100)
        };

        var memory = new WonderlandActivityMemory
        {
            PlayedStages = ["提瓦特漂流瓶"],
            VerifiedSoloRoomStages = ["提瓦特漂流瓶"],
            BlockedStages = ["提瓦特名片"]
        };

        // 冲 6/6 去重：跳过已玩的漂流瓶与拉黑的名片，选中保卫鸽们
        var nextDistinct = WonderlandEventParser.PickNextCandidateStage(cards, memory, preferredKeywords: null, needDistinct: true);
        Assert.Equal("保卫鸽们", nextDistinct?.Name);

        // 日常补次数：跳过拉黑名片，优先复用已验证的漂流瓶
        var nextDaily = WonderlandEventParser.PickNextCandidateStage(cards, memory, preferredKeywords: null, needDistinct: false);
        Assert.Equal("提瓦特漂流瓶", nextDaily?.Name);

        // 指定优先关键词且未拉黑时优先命中
        var nextPreferred = WonderlandEventParser.PickNextCandidateStage(cards, memory, preferredKeywords: ["百波"], needDistinct: true);
        Assert.Equal("枪火：百波", nextPreferred?.Name);
    }

    [Fact]
    public void FindButton_MultiplayerNotice_AndParseLlmAction_AreSafeAndAccurate()
    {
        var items = new List<WonderlandOcrItem>
        {
            new("在房间中或组队游玩3次活动奇域", 0.64, 0.55),
            new("创建房间", 0.72, 0.82),
            new("至少需要2名玩家才能开始", 0.50, 0.50)
        };

        var btn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.CreateRoom);
        Assert.Equal("创建房间", btn?.Text);
        Assert.Null(WonderlandEventParser.FindButton(items, WonderlandButtonKind.ClaimRewards));
        Assert.True(WonderlandEventParser.IsMultiplayerRequiredNotice(items));

        var clickAction = WonderlandEventParser.ParseLlmAction("""
            ```json
            {"action":"click","x":1.5,"y":-0.2,"reason":"点开始"}
            ```
            """);
        Assert.NotNull(clickAction);
        Assert.Equal("click", clickAction!.Action);
        Assert.Equal(0.98, clickAction.X);
        Assert.Equal(0.02, clickAction.Y);

        // 非白名单按键必须被拒绝
        Assert.Null(WonderlandEventParser.ParseLlmAction("""{"action":"press_key","key":"ALT+F4"}"""));
        Assert.Null(WonderlandEventParser.ParseLlmAction("""{"action":"delete_all"}"""));
        Assert.Equal("ESC", WonderlandEventParser.ParseLlmAction("""{"action":"press_key","key":"esc"}""")?.Key);
    }

    [Fact]
    public void FindButton_BlocksDangerousButtons_AvoidsAmbiguousWords_AndDetectsSettlementScreen()
    {
        var dangerItems = new List<WonderlandOcrItem>
        {
            new("退出游戏", 0.50, 0.50),
            new("退出登录", 0.50, 0.56),
            new("关闭游戏", 0.50, 0.62),
            new("解散房间", 0.50, 0.68),
            new("活动即将开始", 0.30, 0.20),
            new("返回", 0.10, 0.10)
        };
        Assert.Null(WonderlandEventParser.FindButton(dangerItems, WonderlandButtonKind.ExitStage));
        Assert.Null(WonderlandEventParser.FindButton(dangerItems, WonderlandButtonKind.StartMatch));
        Assert.Null(WonderlandEventParser.FindButton(dangerItems, WonderlandButtonKind.ConfirmOrContinue));

        var safeItems = new List<WonderlandOcrItem>
        {
            new("退出游戏", 0.20, 0.90),
            new("离开奇域", 0.50, 0.60),
            new("准备", 0.80, 0.85)
        };
        Assert.Equal("离开奇域", WonderlandEventParser.FindButton(safeItems, WonderlandButtonKind.ExitStage)?.Text);
        Assert.Equal("准备", WonderlandEventParser.FindButton(safeItems, WonderlandButtonKind.StartMatch)?.Text);

        // 结算画面识别
        Assert.True(WonderlandEventParser.IsSettlementScreen([new("挑战结束", 0.5, 0.3), new("本次得分", 0.5, 0.4)]));
        Assert.True(WonderlandEventParser.IsSettlementScreen([new("再玩一次", 0.4, 0.8)]));
        Assert.False(WonderlandEventParser.IsSettlementScreen([new("倒计时 01:20", 0.5, 0.08), new("任务目标", 0.1, 0.3)]));
    }

    [Fact]
    public void IsActivityPage_RejectsCosmeticPageQiyiZhenshang_AndFiltersZhenshangJianwenCard()
    {
        var cosmeticItems = new List<WonderlandOcrItem>
        {
            new("绮衣珍赏·英飒", 0.55, 0.18),
            new("查看奖励", 0.87, 0.29),
            new("游玩2个不同的活动奇域", 0.62, 0.60),
            new("0/2", 0.52, 0.64),
            new("珍赏见闻", 0.25, 0.80)
        };

        Assert.False(WonderlandEventParser.IsActivityPage(cosmeticItems));
        Assert.Empty(WonderlandEventParser.ParseActivityPage(cosmeticItems).VisibleCards);
    }

    [Fact]
    public void IsActivityPage_RejectsDefaultHomePageAndStageDetailPage_AndMatchesGoToLobby()
    {
        // 默认精选首页（含奇域收藏 + 多张卡片，但无专题/查看奖励）
        var homeItems = new List<WonderlandOcrItem>
        {
            new("拼了个豆", 0.22, 0.18),
            new("提瓦特名片", 0.65, 0.88),
            new("保卫鸽们", 0.42, 0.88),
            new("奇域收藏", 0.06, 0.96)
        };
        Assert.False(WonderlandEventParser.IsActivityPage(homeItems));

        // 奇域详情页（含前往大厅、好评率与评论长句）
        var detailItems = new List<WonderlandOcrItem>
        {
            new("85.32 %", 0.55, 0.18),
            new("查看奖励", 0.85, 0.20),
            new("细，名片类型和贴纸也很多，还是很OK的", 0.40, 0.82),
            new("前往大厅", 0.82, 0.84),
            new("奇域收藏", 0.06, 0.96)
        };
        Assert.False(WonderlandEventParser.IsActivityPage(detailItems));
        var parsedDetail = WonderlandEventParser.ParseActivityPage(detailItems);
        Assert.NotEqual("85.32 %", parsedDetail.ActivityTitle);
        Assert.DoesNotContain(parsedDetail.VisibleCards, c => c.Name.Contains("贴纸"));
        Assert.Equal("前往大厅", WonderlandEventParser.FindButton(detailItems, WonderlandButtonKind.GoToLobby)?.Text);
    }

    [Fact]
    public void RoomScreen_DetectsReadySlotNeeded_ComputesSlotAndExitPoints_AndClearsWhenReady()
    {
        var roomItems = new List<WonderlandOcrItem>
        {
            new("房间", 0.09, 0.075),
            new("收起", 0.885, 0.075),
            new("保卫鸽们", 0.06, 0.45),
            new("更换关卡", 0.09, 0.51),
            new("允许加入房间", 0.10, 0.57),
            new("准备区0/1", 0.355, 0.155),
            new("请先加入准备区", 0.50, 0.515),
            new("等候区", 0.34, 0.70),
            new("复制邀请码", 0.09, 0.85),
            new("邀请", 0.73, 0.95),
            new("开始游戏", 0.90, 0.95)
        };

        Assert.True(WonderlandEventParser.IsRoomScreen(roomItems));
        Assert.False(WonderlandEventParser.IsActivityPage(roomItems));
        Assert.False(WonderlandEventParser.IsStageDetailPage(roomItems));
        Assert.True(WonderlandEventParser.NeedsJoinReadySlot(roomItems));

        var (rx, ry) = WonderlandEventParser.GetReadySlotClickPoint(roomItems);
        Assert.InRange(rx, 0.35, 0.46);
        Assert.InRange(ry, 0.24, 0.35);

        var (ex, ey) = WonderlandEventParser.GetExitRoomClickPoint(roomItems);
        Assert.InRange(ex, 0.92, 0.97);
        Assert.InRange(ey, 0.04, 0.12);

        // 拆分 OCR（「准备区」与「0/1」分两条）同样识别为空准备区
        var splitRoomItems = new List<WonderlandOcrItem>
        {
            new("房间", 0.09, 0.075),
            new("准备区", 0.34, 0.155),
            new("0/1", 0.39, 0.155),
            new("等候区", 0.34, 0.70),
            new("开始游戏", 0.90, 0.95)
        };
        Assert.True(WonderlandEventParser.NeedsJoinReadySlot(splitRoomItems));

        // 准备区变为 1/1 且无弹窗提示后不再需要加入准备区
        var readyItems = new List<WonderlandOcrItem>
        {
            new("房间", 0.09, 0.075),
            new("准备区1/1", 0.355, 0.155),
            new("等候区", 0.34, 0.70),
            new("开始游戏", 0.90, 0.95)
        };
        Assert.False(WonderlandEventParser.NeedsJoinReadySlot(readyItems));
    }

    [Fact]
    public void StageDetailPage_IsDistinguishedFromActivityAndRoom_AndMatchesReturnToRoom()
    {
        var detailItems = new List<WonderlandOcrItem>
        {
            new("厨房闹剧3", 0.25, 0.20),
            new("组队招募", 0.72, 0.85),
            new("创建房间", 0.86, 0.85)
        };
        Assert.True(WonderlandEventParser.IsStageDetailPage(detailItems));
        Assert.False(WonderlandEventParser.IsRoomScreen(detailItems));
        Assert.False(WonderlandEventParser.IsActivityPage(detailItems));

        var returnRoomItems = new List<WonderlandOcrItem>
        {
            new("保卫鸽们", 0.25, 0.20),
            new("返回房间", 0.82, 0.12)
        };
        Assert.True(WonderlandEventParser.IsStageDetailPage(returnRoomItems));
        Assert.False(WonderlandEventParser.IsActivityPage(returnRoomItems));
        Assert.Equal("返回房间", WonderlandEventParser.FindButton(returnRoomItems, WonderlandButtonKind.ReturnToRoom)?.Text);
    }

    [Fact]
    public void FindButton_BackToTeyvat_MatchesEscMenuEntry()
    {
        var menuItems = new List<WonderlandOcrItem>
        {
            new("返回提瓦特", 0.10, 0.92),
            new("设置", 0.50, 0.50),
            new("退出游戏", 0.10, 0.95)
        };

        Assert.Equal("返回提瓦特", WonderlandEventParser.FindButton(menuItems, WonderlandButtonKind.BackToTeyvat)?.Text);
        Assert.Null(WonderlandEventParser.FindButton([new("活动奇域", 0.5, 0.5)], WonderlandButtonKind.BackToTeyvat));
    }

    [Fact]
    public void FindClaimButton_MatchesOnlyClaimableText_AndFormatsProgressDiff()
    {
        var items = new List<WonderlandOcrItem>
        {
            new("进行中", 0.86, 0.65),
            new("已领取", 0.86, 0.43),
            new("领取", 0.86, 0.55),
            new("查看奖励", 0.87, 0.29),
            new("领取", 0.10, 0.90)
        };

        var taskClaim = WonderlandEventParser.FindClaimButton(items, taskAreaOnly: true);
        Assert.Equal(0.55, taskClaim?.CenterY);
        Assert.Equal("领取", WonderlandEventParser.FindClaimButton(items, taskAreaOnly: false)?.Text);
        Assert.Null(WonderlandEventParser.FindClaimButton([new("已领取", 0.86, 0.5), new("进行中", 0.86, 0.6)], taskAreaOnly: true));

        var before = new WonderlandProgressSnapshot("活动", 0, 1200, 0, 3, 0, 3, 0, 6, []);
        var after = before with { CurrentScore = 200, DailyCurrent = 1, DistinctCurrent = 1 };
        var diff = WonderlandEventParser.FormatProgressDiff(before, after);
        Assert.Contains("积分 0/1200→200/1200", diff);
        Assert.Contains("每日 0/3→1/3", diff);
        Assert.Contains("不同奇域 0/6→1/6", diff);
        Assert.Contains("房间 0/3→0/3", diff);
    }

    [Fact]
    public void FindButton_BlocksCancelVariants_MatchesTapBlankContinue_AndFiltersRoomCards()
    {
        var cancelItems = new List<WonderlandOcrItem>
        {
            new("取消退出", 0.40, 0.60),
            new("取消确认", 0.50, 0.60),
            new("取消", 0.60, 0.60)
        };
        Assert.Null(WonderlandEventParser.FindButton(cancelItems, WonderlandButtonKind.ExitStage));
        Assert.Null(WonderlandEventParser.FindButton(cancelItems, WonderlandButtonKind.ConfirmOrContinue));

        var continueItems = new List<WonderlandOcrItem>
        {
            new("获得物品", 0.50, 0.30),
            new("点击空白区域继续", 0.50, 0.85)
        };
        Assert.Equal("点击空白区域继续", WonderlandEventParser.FindButton(continueItems, WonderlandButtonKind.ConfirmOrContinue)?.Text);

        var stageItems = new List<WonderlandOcrItem>
        {
            new("返回房间", 0.20, 0.30),
            new("组队招募", 0.35, 0.30),
            new("更换关卡", 0.50, 0.30),
            new("允许加入房间", 0.65, 0.30),
            new("提瓦特漂流瓶", 0.50, 0.55)
        };
        var cards = WonderlandEventParser.ParseStageListPage(stageItems);
        Assert.Single(cards);
        Assert.Equal("提瓦特漂流瓶", cards[0].Name);
    }

    [Fact]
    public void WonderlandMemoryStore_ProtectsCorruptFile_ClonesSnapshot_AndAutoBlocksAfterTwoFailures()
    {
        var corruptDir = Path.Combine(Path.GetTempPath(), $"bgi_wonderland_corrupt_{Guid.NewGuid():N}");
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_wonderland_mem_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(corruptDir);
            var corruptPath = Path.Combine(corruptDir, "wonderland_memory.json");
            File.WriteAllText(corruptPath, "{ invalid");
            _ = WonderlandMemoryStore.Load(corruptDir);
            WonderlandMemoryStore.RecordStageSuccess("暖冬欢趣乐园游", "提瓦特名片", viaRoom: true, corruptDir);
            Assert.Equal("{ invalid", File.ReadAllText(corruptPath));

            // 连续 2 次失败自动拉黑
            WonderlandMemoryStore.RecordStageFailure("暖冬欢趣乐园游", "保卫鸽们", immediateBlock: false, tempDir);
            Assert.Empty(WonderlandMemoryStore.GetActivity("暖冬欢趣乐园游", tempDir)!.BlockedStages);
            WonderlandMemoryStore.RecordStageFailure("暖冬欢趣乐园游", "保卫鸽们", immediateBlock: false, tempDir);
            Assert.Contains("保卫鸽们", WonderlandMemoryStore.GetActivity("暖冬欢趣乐园游", tempDir)!.BlockedStages);

            // 成功后自动洗白并写入已验证列表
            WonderlandMemoryStore.RecordStageSuccess("暖冬欢趣乐园游", "保卫鸽们", viaRoom: true, tempDir);
            var mem = WonderlandMemoryStore.GetActivity("暖冬欢趣乐园游", tempDir)!;
            Assert.Empty(mem.BlockedStages);
            Assert.Contains("保卫鸽们", mem.VerifiedSoloRoomStages);

            // 跨活动隔离
            Assert.Null(WonderlandMemoryStore.GetActivity("夏日冒险乐园", tempDir));

            // 防御性深拷贝验证
            mem.PlayedStages.Clear();
            Assert.Contains("保卫鸽们", WonderlandMemoryStore.GetActivity("暖冬欢趣乐园游", tempDir)!.PlayedStages);
        }
        finally
        {
            if (Directory.Exists(corruptDir)) Directory.Delete(corruptDir, recursive: true);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void AutoWonderlandTask_MetadataOneDragonRegistration_AndSettingsViewModel_WorkProperly()
    {
        var attr = typeof(AutoWonderlandTask).GetCustomAttribute<SoloTaskInfoAttribute>();
        Assert.NotNull(attr);
        Assert.Equal(AutoWonderlandTask.TaskId, attr!.Id);
        Assert.Equal("小游戏", attr.Group);
        Assert.Equal(9, attr.OneDragonOrder);
        Assert.False(attr.WaitForMainUi);

        Assert.Contains("智能奇域挑战", OneDragonTaskItem.BuiltInTaskNames);
        Assert.True(new OneDragonTaskItem("智能奇域挑战").IsBuiltIn);

        var config = new AllConfig();
        config.AutoWonderlandConfig.TargetRoundsPerRun = 5;
        config.AutoWonderlandConfig.MinStaySeconds = 90;

        var vm = new AutoWonderlandSettingsViewModel(new JObject(), config);
        Assert.Equal(5, vm.TargetRoundsPerRun);
        Assert.Equal(90, vm.MinStaySeconds);
        Assert.True(vm.PreferRoomMode);

        vm.TargetRoundsPerRun = 3;
        vm.PreferredStageKeywords = "漂流瓶";
        var changes = new JObject();
        vm.CollectChanges(changes);
        Assert.Equal(3, changes["target_rounds_per_run"]?.Value<int>());
        Assert.Equal("漂流瓶", changes["preferred_stage_keywords"]?.Value<string>());
    }
}
