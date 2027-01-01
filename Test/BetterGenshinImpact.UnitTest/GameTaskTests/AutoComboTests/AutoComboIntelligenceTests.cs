using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoFight.Config;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using CsTrees.Blackboard;
using CsTrees.Display;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoComboTests;

/// <summary>
/// 自动连招角色智能化升级测试：覆盖配队战术预判、行为树质检规则、
/// 新原子节点（IsLowHp / UseSkillTimes / UseSkillTimesIfReady）建树与缓存重放。
/// </summary>
public sealed class AutoComboIntelligenceTests
{
    [Fact]
    public void TeamSynergyAnalyzer_IdentifiesArchetypeConstraintsAndDriver()
    {
        // 后台速切超激绽队（八重+夜兰+纳西妲+白术）
        var quickSwap = TeamSynergyAnalyzer.BuildTacticalBrief(["白术", "夜兰", "纳西妲", "八重神子"]);
        Assert.Contains("超激绽体系", quickSwap);
        Assert.Contains("UseSkillTimesIfReady(times=3, hold=false)", quickSwap);
        Assert.Contains("IsLowHp", quickSwap);
        Assert.Contains("「纳西妲」", quickSwap);
        Assert.Contains("360°", quickSwap);

        // 主C融化队（玛薇卡+班尼特+香菱+钟离）
        var melt = TeamSynergyAnalyzer.BuildTacticalBrief(["玛薇卡", "班尼特", "香菱", "钟离"]);
        Assert.Contains("班尼特", melt);
        Assert.Contains("hold=false", melt);
        Assert.Contains("钟离", melt);
        Assert.Contains("hold=true", melt);
        Assert.Contains("香菱 + 班尼特", melt);

        // 那维莱特重击队
        var neuv = TeamSynergyAnalyzer.BuildTacticalBrief(["那维莱特", "芙宁娜", "枫原万叶", "白术"]);
        Assert.Contains("Charge", neuv);
        Assert.Contains("枫原万叶", neuv);
        Assert.Contains("芙宁娜", neuv);
    }

    [Fact]
    public void AutoComboTreeCritic_DetectsViolationsAndAcceptsCompliantTree()
    {
        var team = new[] { "白术", "夜兰", "纳西妲", "八重神子" };

        // 缺陷树：漏了白术、八重只放 1 次 E 且 Q 后没补 EEE、缺 IsLowHp
        var badCalls = new List<AutoComboCacheStore.RecordedToolCall>
        {
            Call("UseSkill", new { name = "八重E", avatarName = "八重神子", hold = false }),
            Call("UseBurst", new { name = "八重Q", avatarName = "八重神子" }),
            Call("UseSkill", new { name = "夜兰E", avatarName = "夜兰", hold = false }),
            Call("UseSkill", new { name = "纳西妲E", avatarName = "纳西妲", hold = true })
        };
        var issues = AutoComboTreeCritic.Inspect(team, badCalls);
        Assert.Contains(issues, i => i.Contains("白术"));
        Assert.Contains(issues, i => i.Contains("3 段杀生樱"));
        Assert.Contains(issues, i => i.Contains("Q 爆发会摧毁所有杀生樱"));
        Assert.Contains(issues, i => i.Contains("IsLowHp"));

        // 钟离点按 E + 班尼特长按 E + 万叶缺 Attack + 那维莱特缺 Charge
        var ruleCalls = new List<AutoComboCacheStore.RecordedToolCall>
        {
            Call("IsLowHp", new { name = "低血量" }),
            Call("UseSkill", new { name = "钟离E", avatarName = "钟离", hold = false }),
            Call("UseSkill", new { name = "班尼特E", avatarName = "班尼特", hold = true }),
            Call("UseSkill", new { name = "万叶E", avatarName = "枫原万叶", hold = false }),
            Call("UseSkill", new { name = "水龙E", avatarName = "那维莱特", hold = false })
        };
        var ruleIssues = AutoComboTreeCritic.Inspect(["钟离", "班尼特", "枫原万叶", "那维莱特"], ruleCalls);
        Assert.Contains(ruleIssues, i => i.Contains("钟离"));
        Assert.Contains(ruleIssues, i => i.Contains("班尼特"));
        Assert.Contains(ruleIssues, i => i.Contains("枫原万叶"));
        Assert.Contains(ruleIssues, i => i.Contains("那维莱特"));

        // 合规树：零缺陷
        var goodCalls = new List<AutoComboCacheStore.RecordedToolCall>
        {
            Call("IsLowHp", new { name = "低血量检测" }),
            Call("UseSkillIfReady", new { name = "白术E保命", avatarName = "白术", hold = false }),
            Call("UseSkillTimesIfReady", new { name = "八重EEE", avatarName = "八重神子", times = 3, hold = false }),
            Call("UseBurstIfReady", new { name = "八重Q", avatarName = "八重神子" }),
            Call("UseSkillTimes", new { name = "八重Q后EEE", avatarName = "八重神子", times = 3, hold = false }),
            Call("UseSkillIfReady", new { name = "夜兰E", avatarName = "夜兰", hold = false }),
            Call("UseSkillIfReady", new { name = "纳西妲长E", avatarName = "纳西妲", hold = true })
        };
        Assert.Empty(AutoComboTreeCritic.Inspect(team, goodCalls));
    }

    [Fact]
    public void AutoComboBuildBuilder_SupportsIsLowHpAndUseSkillTimesNodes()
    {
        var avatars = new[] { MakeAvatar("白术"), MakeAvatar("夜兰"), MakeAvatar("纳西妲"), MakeAvatar("八重神子") };
        var blackboard = new Blackboard();
        var builder = new AutoComboBuildBuilder(avatars).WithBlackboard(blackboard);

        builder
            .Selector("策略根")
                .Sequence("保命")
                    .IsLowHp("低血量")
                    .UseSkillIfReady("白术E回血", "白术", false)
                .End()
                .UseSkillTimesIfReady("八重EEE", "八重神子", 3, false)
                .Sequence("八重Q后补铺")
                    .UseBurstIfReady("八重Q", "八重神子")
                    .UseSkillTimes("补EEE", "八重神子", 3, false)
                .End()
            .End();

        var root = builder.Build();
        var ascii = Display.AsciiTree(root);
        Assert.Contains("低血量", ascii);
        Assert.Contains("八重EEE", ascii);
        Assert.Contains("补EEE", ascii);
    }

    [Fact]
    public void AutoComboTreeCritic_DetectsOverGatedSequenceAndRespectsResetAndUndo()
    {
        var team = new[] { "白术", "夜兰", "纳西妲", "八重神子" };

        var overGated = new List<AutoComboCacheStore.RecordedToolCall>
        {
            Call("Selector", new { name = "根" }),
            Call("Sequence", new { name = "保命" }),
            Call("IsLowHp", new { name = "低血" }),
            Call("UseSkillIfReady", new { name = "白术E", avatarName = "白术", hold = false }),
            Call("End", new { }),
            Call("Sequence", new { name = "四技能死锁连招" }),
            Call("IsSkillReady", new { name = "夜兰E", avatarName = "夜兰" }),
            Call("IsBurstReady", new { name = "夜兰Q", avatarName = "夜兰" }),
            Call("IsSkillReady", new { name = "纳西妲E", avatarName = "纳西妲" }),
            Call("IsSkillReady", new { name = "八重E", avatarName = "八重神子" }),
            Call("UseSkill", new { name = "夜兰E", avatarName = "夜兰", hold = false }),
            Call("UseBurst", new { name = "夜兰Q", avatarName = "夜兰" }),
            Call("UseSkill", new { name = "纳西妲E", avatarName = "纳西妲", hold = true }),
            Call("UseSkillTimes", new { name = "八重EEE", avatarName = "八重神子", times = 3, hold = false }),
            Call("End", new { }),
            Call("End", new { })
        };
        Assert.Contains(AutoComboTreeCritic.Inspect(team, overGated), i => i.Contains("门槛过高的连招 Sequence") && i.Contains("4"));

        // ResetTree 之前的旧序列 + Undo 撤销的第 4 个条件不应误报
        var repaired = new List<AutoComboCacheStore.RecordedToolCall>
        {
            Call("Sequence", new { name = "旧四技能" }),
            Call("IsSkillReady", new { name = "a", avatarName = "夜兰" }),
            Call("IsSkillReady", new { name = "b", avatarName = "纳西妲" }),
            Call("IsSkillReady", new { name = "c", avatarName = "八重神子" }),
            Call("IsSkillReady", new { name = "d", avatarName = "白术" }),
            Call("End", new { }),
            Call("ResetTree", new { }),
            Call("Selector", new { name = "根" }),
            Call("Sequence", new { name = "保命" }),
            Call("IsLowHp", new { name = "低血" }),
            Call("UseSkillIfReady", new { name = "白术E", avatarName = "白术", hold = false }),
            Call("End", new { }),
            Call("Sequence", new { name = "三技能合理连招" }),
            Call("IsSkillReady", new { name = "夜兰E", avatarName = "夜兰" }),
            Call("IsBurstReady", new { name = "夜兰Q", avatarName = "夜兰" }),
            Call("IsSkillReady", new { name = "纳西妲E", avatarName = "纳西妲" }),
            Call("IsSkillReady", new { name = "误加第4个", avatarName = "八重神子" }),
            Call("Undo", new { }),
            Call("UseSkill", new { name = "夜兰E", avatarName = "夜兰", hold = false }),
            Call("UseBurst", new { name = "夜兰Q", avatarName = "夜兰" }),
            Call("UseSkill", new { name = "纳西妲E", avatarName = "纳西妲", hold = true }),
            Call("End", new { }),
            Call("UseSkillTimesIfReady", new { name = "八重EEE", avatarName = "八重神子", times = 3, hold = false }),
            Call("End", new { })
        };
        Assert.Empty(AutoComboTreeCritic.Inspect(team, repaired));
    }

    [Fact]
    public void Avatar_HoldSkillCdValidationAndMinFilter_HandleLongHoldCooldowns()
    {
        // 纳西妲点按 5s、长按 6s：允许 <= max(5, 6)
        Assert.True(Avatar.IsValidOcrSkillCd(5.8, 5, 6));
        Assert.True(Avatar.IsValidOcrSkillCd(6.0, 5, 6));
        Assert.False(Avatar.IsValidOcrSkillCd(6.5, 5, 6));
        Assert.False(Avatar.IsValidOcrSkillCd(0, 5, 6));
        Assert.False(Avatar.IsValidOcrSkillCd(3.0, 0, 0));

        // 特化长按高冷却角色过滤收镜 0.x 误读
        Assert.Equal(1.5, Avatar.GetMinValidOcrCdAfterUseSkill(true, true, 5, 6));
        Assert.Equal(0, Avatar.GetMinValidOcrCdAfterUseSkill(false, true, 5, 6));
        Assert.Equal(0, Avatar.GetMinValidOcrCdAfterUseSkill(true, false, 5, 6));
        Assert.Equal(0, Avatar.GetMinValidOcrCdAfterUseSkill(true, true, 3, 3.5));

        // 兜底映射收录纳西妲，且在 CombatAvatarMap 可用时按 hold 区分 6s / 5s
        Assert.True(ESkillCdTracker.CdFallbackMap.TryGetValue("纳西妲", out var fallback));
        Assert.Equal(ESkillCdTracker.FallbackType.SetFull, fallback);
        if (DefaultAutoFightConfig.CombatAvatarMap.ContainsKey("纳西妲"))
        {
            Assert.Equal(6, ESkillCdTracker.ApplyFallback("纳西妲", log: false, hold: true));
            Assert.Equal(5, ESkillCdTracker.ApplyFallback("纳西妲", log: false, hold: false));
        }
    }

    [Fact]
    public void AutoComboTreeCritic_IgnoresInvalidCallsBeforeResetTreeAcrossAllRules()
    {
        var team = new[] { "钟离", "班尼特" };
        var calls = new List<AutoComboCacheStore.RecordedToolCall>
        {
            // ResetTree 之前的错误调用（钟离点按 E、班尼特长按 E）不得误报
            Call("UseSkill", new { name = "钟离错点按", avatarName = "钟离", hold = false }),
            Call("UseSkill", new { name = "班尼特错长按", avatarName = "班尼特", hold = true }),
            Call("ResetTree", new { }),
            Call("Selector", new { name = "根" }),
            Call("Sequence", new { name = "保命" }),
            Call("IsLowHp", new { name = "低血" }),
            Call("UseSkillIfReady", new { name = "钟离长E开盾", avatarName = "钟离", hold = true }),
            Call("End", new { }),
            Call("UseSkillIfReady", new { name = "班尼特点E产球", avatarName = "班尼特", hold = false }),
            Call("End", new { })
        };

        Assert.Empty(AutoComboTreeCritic.Inspect(team, calls));
    }

    private static AutoComboCacheStore.RecordedToolCall Call(string name, object args) =>
        new() { Name = name, Arguments = JObject.FromObject(args) };

    private static Avatar MakeAvatar(string name)
    {
        var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
        typeof(Avatar).GetProperty(nameof(Avatar.Name))!.SetValue(avatar, name);
        return avatar;
    }
}
