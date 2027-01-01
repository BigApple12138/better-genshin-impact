using System.IO;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 本地经验记忆库、反思总结解析、存储管理登记、路径走偏检测与回退防自切单元测试。
/// </summary>
public sealed class SmartAgentMemoryTests
{
    [Fact]
    public void SmartAgentMemoryStore_PersistsEffectivePathsBadPathsAndTips_WithDeduplicationAndCaps()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_smart_memory_test_{Guid.NewGuid():N}");
        try
        {
            SmartAgentMemoryStore.RecordEffectivePath(
                "向冬日回归", "寻找害怕的舒特 413m", @"C:\paths\蒙德城__向冬日回归-3.json", "dialogue_npc", tempDir);
            SmartAgentMemoryStore.RecordBadPath(
                "向冬日回归", "将礼物转交给莉莉 66m", @"C:\paths\蒙德城__向冬日回归-5.json", "路径带回教堂门口而非广场莉莉", tempDir);

            // 重复记录同一条提示应去重；超过 6 条应保留最新 6 条
            for (var i = 1; i <= 8; i++)
            {
                SmartAgentMemoryStore.RecordCommissionOutcome("向冬日回归", succeeded: true, "dialogue_npc", $"经验{i}", tempDir);
            }
            SmartAgentMemoryStore.RecordCommissionOutcome("向冬日回归", succeeded: true, "dialogue_npc", "经验8", tempDir);

            var badPaths = SmartAgentMemoryStore.GetBadPathsForStage("向冬日回归", "将礼物转交给莉莉 低处78m", tempDir);
            Assert.Contains("蒙德城__向冬日回归-5.json", badPaths);
            Assert.DoesNotContain("蒙德城__向冬日回归-3.json", badPaths);

            var doc = SmartAgentMemoryStore.Load(tempDir);
            var key = SmartSkillSession.NormalizeCommissionName("向冬日回归");
            Assert.True(doc.Commissions.TryGetValue(key, out var entry));
            Assert.Equal("dialogue_npc", entry!.VerifiedTaskType);
            Assert.Equal(9, entry.SuccessCount);
            Assert.Equal(6, entry.SuccessTips.Count);
            Assert.Equal("经验3", entry.SuccessTips[0]);
            Assert.Equal("经验8", entry.SuccessTips[^1]);

            var promptHint = SmartAgentMemoryStore.FormatForPrompt("向冬日回归", "将礼物转交给莉莉 66m", tempDir, maxChars: 600);
            Assert.Contains("【本地历史经验记忆】", promptHint);
            Assert.Contains("蒙德城__向冬日回归-5.json", promptHint);
            Assert.Contains("经验8", promptHint);
            Assert.Contains("蒙德大教堂室内没有二楼", promptHint);
            Assert.True(promptHint.Length <= 605);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SmartAgentMemoryStore_DoesNotOverwriteCorruptMemoryFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_smart_memory_corrupt_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var filePath = Path.Combine(tempDir, "memory.json");
            File.WriteAllText(filePath, "{ broken json");

            // 先 Load 再写入也不得覆盖损坏文件
            _ = SmartAgentMemoryStore.Load(tempDir);
            SmartAgentMemoryStore.RecordCommissionOutcome("新的风暴尚未出现", true, "combat_high_ground", "测试", tempDir);
            Assert.Equal("{ broken json", File.ReadAllText(filePath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void SmartAgentMemoryStore_ReturnsDefensiveCopy_ReflectsWithoutDoubleCount_AndRemovesEffectiveOnBadPath()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_smart_memory_copy_{Guid.NewGuid():N}");
        try
        {
            SmartAgentMemoryStore.RecordEffectivePath(
                "向冬日回归", "将礼物转交给莉莉 66m", @"C:\paths\蒙德城__向冬日回归-5.json", "dialogue_npc", tempDir);
            SmartAgentMemoryStore.RecordBadPath(
                "向冬日回归", "将礼物转交给莉莉 66m", @"C:\paths\蒙德城__向冬日回归-5.json", "带偏至教堂门口", tempDir);

            // 仅记录一次战绩 + 一次反思经验，成功次数应保持为 1
            SmartAgentMemoryStore.RecordCommissionOutcome("向冬日回归", succeeded: true, "dialogue_npc", null, tempDir);
            SmartAgentMemoryStore.RecordReflectionTip("向冬日回归", succeeded: true, "dialogue_npc", "先出教堂大门再寻路", tempDir);

            var snapshot = SmartAgentMemoryStore.Load(tempDir);
            var key = SmartSkillSession.NormalizeCommissionName("向冬日回归");
            Assert.True(snapshot.Commissions.TryGetValue(key, out var entry));
            Assert.Equal(1, entry!.SuccessCount);
            Assert.Contains("先出教堂大门再寻路", entry.SuccessTips);
            Assert.DoesNotContain(
                "蒙德城__向冬日回归-5.json",
                entry.EffectivePathsByStage.Values.SelectMany(x => x));
            Assert.Contains("蒙德城__向冬日回归-5.json", SmartAgentMemoryStore.GetBadPathsForStage("向冬日回归", "将礼物转交给莉莉 70m", tempDir));

            // 修改外部返回的副本不应污染下次读取
            snapshot.GlobalLessons.Clear();
            entry.SuccessTips.Clear();
            var fresh = SmartAgentMemoryStore.Load(tempDir);
            Assert.NotEmpty(fresh.GlobalLessons);
            Assert.Contains("先出教堂大门再寻路", fresh.Commissions[key].SuccessTips);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SmartAgentLoop_RecordsOutcome_WhenAutoVerificationReachesFourOfFour()
    {
        var recorded = new List<(string Name, bool Succeeded)>();
        var readCalls = 0;
        var loop = new SmartAgentLoop(new SmartAgentLimits(80, 10, 10, false), NullLogger.Instance);

        var result = await loop.RunAsync(
            observe: req =>
            {
                var done = readCalls >= 2 ? 4 : 3;
                return new GameObservation
                {
                    UiState = SmartUiState.MainUi,
                    Commissions = new CommissionList(true, done, 4,
                    [
                        new CommissionEntry(0, "圆滚滚的易爆品", "圆滚滚的易爆品")
                    ], "test"),
                    ActiveCommissionEntryName = "圆滚滚的易爆品",
                    Tracker = new TrackerObservation("消灭所有魔物 1/10", 5, null, null),
                    StepsUsed = req.Steps,
                    LlmCallsUsed = req.LlmCalls
                };
            },
            decide: _ => Task.FromResult<(SmartDecision?, string?)>(
                (new SmartDecision("auto_fight", new JObject { ["seconds"] = 30 }, "清怪"), "fight")),
            execute: (decision, _) =>
            {
                if (decision.Tool == "read_commissions")
                {
                    readCalls++;
                }

                return Task.FromResult(new SmartToolResult(true, "ok", "ok"));
            },
            log: null,
            ct: CancellationToken.None,
            elapsed: () => TimeSpan.FromSeconds(5),
            onCommissionOutcome: (name, succeeded, _) =>
            {
                recorded.Add((name, succeeded));
                return Task.CompletedTask;
            });

        Assert.True(result.Success);
        Assert.Equal([("圆滚滚的易爆品", true)], recorded);
    }

    [Fact]
    public void SmartAgentMemoryReflector_ParsesJsonAndPlainTextFallback()
    {
        var (tip1, type1) = SmartAgentMemoryReflector.ParseReflectionReply(
            """
            ```json
            {"tip":"海崖烽火台高台怪用 elevated_target=true 原地脱手清剿","task_type":"COMBAT_HIGH_GROUND"}
            ```
            """);
        Assert.Equal("海崖烽火台高台怪用 elevated_target=true 原地脱手清剿", tip1);
        Assert.Equal("combat_high_ground", type1);

        var longText = new string('经', 120);
        var (tip2, type2) = SmartAgentMemoryReflector.ParseReflectionReply(longText);
        Assert.Equal(80, tip2!.Length);
        Assert.Null(type2);
    }

    [Fact]
    public void SmartTaskMemoryStorageAreaProvider_RegistersUserDataAreaWithConfirmation()
    {
        var areas = new SmartTaskMemoryStorageAreaProvider().GetAreas().ToList();
        Assert.Single(areas);
        Assert.Equal("user:smart-task-memory", areas[0].Id);
        Assert.Equal(StorageGroup.UserData, areas[0].Group);
        Assert.True(areas[0].RequiresConfirmation);
        Assert.False(areas[0].IncludedInQuickCleanup);
    }

    [Fact]
    public void TeleportNearObjectiveSkill_IsPathResultDetourOrWrongTarget_RejectsDistanceIncrease()
    {
        Assert.True(TeleportNearObjectiveSkill.IsPathResultDetourOrWrongTarget(66, 81));
        Assert.True(TeleportNearObjectiveSkill.IsPathResultDetourOrWrongTarget(null, 180));
        Assert.False(TeleportNearObjectiveSkill.IsPathResultDetourOrWrongTarget(500, 40));
        Assert.False(TeleportNearObjectiveSkill.IsPathResultDetourOrWrongTarget(66, 15));
        Assert.False(TeleportNearObjectiveSkill.IsPathResultDetourOrWrongTarget(66, null));
    }

    [Fact]
    public async Task SmartAgentLoop_ExcludesActiveCommissionEntryName_WhenPlaybookTitleDiffers()
    {
        var commissions = new CommissionList(true, 2, 4,
        [
            new CommissionEntry(0, "圆滚滚的易爆品", "圆滚滚的易爆品"),
            new CommissionEntry(1, "向冬日回归", "向冬日回归")
        ], "test");
        var switchedTo = new List<int>();
        var loop = new SmartAgentLoop(new SmartAgentLimits(80, 10, 10, false), NullLogger.Instance);

        var result = await loop.RunAsync(
            observe: req => new GameObservation
            {
                UiState = SmartUiState.MainUi,
                Commissions = commissions,
                ActiveCommissionEntryName = "向冬日回归",
                // 模拟查攻略后 ActiveCommission.Title 被覆写为「惊喜大礼」，与委托页条目名不一致
                ActiveCommission = new CommissionKnowledgeEntry("惊喜大礼", CommissionCategory.Dialogue, "测试", [], ""),
                Tracker = new TrackerObservation("将礼物转交给莉莉 高处10m", 10, null, null),
                StepsUsed = req.Steps,
                LlmCallsUsed = req.LlmCalls
            },
            decide: _ => Task.FromResult<(SmartDecision?, string?)>(
                (new SmartDecision("move_character", new JObject { ["direction"] = "forward", ["duration_ms"] = 500 }, "找楼梯"), "move")),
            execute: (decision, _) =>
            {
                if (decision.Tool == "track_commission")
                {
                    switchedTo.Add(decision.Args.Value<int>("index"));
                    return Task.FromResult(new SmartToolResult(true, "ok", "switched"));
                }

                return Task.FromResult(new SmartToolResult(true, "ok", "ok"));
            },
            log: null,
            ct: CancellationToken.None,
            elapsed: () => TimeSpan.FromSeconds(5));

        Assert.Contains(0, switchedTo);
        Assert.DoesNotContain(1, switchedTo);
    }
}
