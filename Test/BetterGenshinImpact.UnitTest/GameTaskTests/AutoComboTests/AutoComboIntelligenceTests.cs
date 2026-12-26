using System.Runtime.CompilerServices;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoFight.Model;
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

    private static AutoComboCacheStore.RecordedToolCall Call(string name, object args) =>
        new() { Name = name, Arguments = JObject.FromObject(args) };

    private static Avatar MakeAvatar(string name)
    {
        var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
        typeof(Avatar).GetProperty(nameof(Avatar.Name))!.SetValue(avatar, name);
        return avatar;
    }
}
