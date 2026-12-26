using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;

/// <summary>
/// 纯逻辑配队战术预判分析器：在调用 LLM 建树前，确定性地识别队伍定位、核心反应体系、
/// 推荐循环顺序、必须落实的角色硬性操作约束与最佳兜底普攻驱动位，显著提升生成行为树的智能化与稳定性。
/// </summary>
internal static class TeamSynergyAnalyzer
{
    /// <summary>
    /// 施放 E 后必须紧接 Attack 的角色集合（与质检器共享单一真源）。
    /// </summary>
    internal static readonly string[] FollowUpAttackAvatars = ["枫原万叶", "嘉明", "闲云", "希诺宁", "杜林"];

    /// <summary>
    /// 核心输出依赖重击（Charge）的主 C 集合（与质检器共享单一真源）。
    /// </summary>
    internal static readonly string[] ChargeCoreAvatars = ["那维莱特", "桑多涅", "奈芙尔", "恰斯卡"];

    /// <summary>
    /// 已知治疗/护盾生存位角色集合（用于自动识别保命位与生成 IsLowHp 约束）。
    /// </summary>
    internal static readonly HashSet<string> SustainAvatars = new(StringComparer.Ordinal)
    {
        "白术", "钟离", "珊瑚宫心海", "久岐忍", "迪奥娜", "芭芭拉", "七七", "琴", "闲云",
        "夏洛蒂", "爱可菲", "希格雯", "莱依拉", "绮良良", "蓝砚", "茜特菈莉", "班尼特",
        "迪希雅", "托马", "诺艾尔", "早柚", "多莉", "瑶瑶", "米卡", "希诺宁", "塔利雅",
        "莉奈娅", "沃雅妮莎", "阿罗夏", "伊涅芙", "雅珂达", "瓦列里"
    };

    /// <summary>
    /// 已知纯后台副 C 角色集合。
    /// </summary>
    private static readonly HashSet<string> OffFieldDpsAvatars = new(StringComparer.Ordinal)
    {
        "八重神子", "夜兰", "行秋", "香菱", "菲谢尔", "纳西妲", "芙宁娜", "阿贝多",
        "千织", "艾梅莉埃", "北斗", "甘雨", "罗莎莉亚", "凯亚", "柯莱", "欧洛伦",
        "玛薇卡", "爱可菲", "伊涅芙", "爱诺", "杜林", "哥伦比娅", "莉奈娅", "米提亚"
    };

    /// <summary>
    /// 已知增伤/减抗/聚怪辅助拐角色集合。
    /// </summary>
    private static readonly HashSet<string> BufferAvatars = new(StringComparer.Ordinal)
    {
        "枫原万叶", "砂糖", "温迪", "希诺宁", "班尼特", "芙宁娜", "纳西妲", "申鹤",
        "九条裟罗", "五郎", "云堇", "珐露珊", "夏沃蕾", "茜特菈莉", "闲云", "伊安珊",
        "菈乌玛", "叶洛亚", "尼可", "布伦妮", "莫娜"
    };

    /// <summary>
    /// 已知前台站场主 C 角色集合。
    /// </summary>
    private static readonly HashSet<string> OnFieldDpsAvatars = new(StringComparer.Ordinal)
    {
        "那维莱特", "阿蕾奇诺", "胡桃", "宵宫", "雷电将军", "神里绫人", "莱欧斯利",
        "克洛琳德", "赛诺", "荒泷一斗", "魈", "迪卢克", "娜维娅", "艾尔海森", "提纳里",
        "林尼", "嘉明", "恰斯卡", "基尼奇", "玛拉妮", "瓦雷莎", "丝柯克", "菲林斯",
        "奈芙尔", "兹白", "洛恩", "桑多涅", "流浪者", "刻晴", "烟绯", "可莉", "优菈", "玛薇卡"
    };

    /// <summary>
    /// 无站场主 C 时的优质法器/元素普攻驱动位（按优先级排序）。
    /// </summary>
    private static readonly string[] PreferredDrivers =
    [
        "纳西妲", "八重神子", "珊瑚宫心海", "砂糖", "白术", "芭芭拉", "蓝砚", "烟绯", "凝光", "沃雅妮莎"
    ];

    /// <summary>
    /// 生成面向 LLM 建树（主树与兜底树）的结构化配队战术分析段落。
    /// </summary>
    public static string BuildTacticalBrief(IReadOnlyList<string> avatarNames)
    {
        if (avatarNames == null || avatarNames.Count == 0)
        {
            return string.Empty;
        }

        var team = avatarNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
        if (team.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();

        // 1. 角色定位分类
        var onField = team.Where(OnFieldDpsAvatars.Contains).ToList();
        var offField = team.Where(OffFieldDpsAvatars.Contains).ToList();
        var buffers = team.Where(BufferAvatars.Contains).ToList();
        var sustains = team.Where(SustainAvatars.Contains).ToList();

        sb.AppendLine($"- **定位分工**：主C=[{JoinOrNone(onField)}]｜后台副C=[{JoinOrNone(offField)}]｜增伤减抗拐=[{JoinOrNone(buffers)}]｜生存位=[{JoinOrNone(sustains)}]");

        // 2. 反应体系识别
        var archetype = DetectArchetype(team, onField.Count > 0);
        sb.AppendLine($"- **推荐体系**：{archetype}");

        // 3. 循环顺序建议
        var driver = RecommendFallbackDriver(team, onField);
        if (onField.Count == 0)
        {
            sb.AppendLine($"- **推荐循环**：后台速切多核队——按“铺后台召唤物/挂元素（{JoinOrNone(offField)}）→ 增伤/减抗/治疗（{JoinOrNone(sustains)}）→ 全队技能 CD 期由「{driver}」普攻驱动反应”循环。");
        }
        else
        {
            sb.AppendLine($"- **推荐循环**：主C站场爆发队——先铺后台（{JoinOrNone(offField)}）→ 减抗增伤拐与护盾/治疗（{JoinOrNone(buffers.Concat(sustains).Distinct().ToList())}）→ 切「{onField[0]}」按核心模组站场输出。");
        }

        // 4. 动态硬性角色约束清单
        var constraints = BuildHardConstraints(team, sustains);
        if (constraints.Count > 0)
        {
            sb.AppendLine("- **本队硬性操作约束（质检器会逐条核验）**：");
            foreach (var c in constraints)
            {
                sb.Append("  - ").AppendLine(c);
            }
        }

        // 5. 推荐兜底站场驱动位
        sb.Append($"- **推荐兜底普攻/重击位**：「{driver}」");
        if (driver is "那维莱特" or "桑多涅" or "奈芙尔" or "恰斯卡")
        {
            sb.Append("（务必使用 `Charge` 重击而非普攻）");
        }

        return sb.ToString();
    }

    /// <summary>
    /// 识别当前队伍的核心反应体系。
    /// </summary>
    internal static string DetectArchetype(IReadOnlyCollection<string> team, bool hasOnFieldDps)
    {
        var tags = team
            .Select(n => AvatarProfiles.TryGet(n)?.Tags)
            .Where(t => t != null)
            .SelectMany(t => t!)
            .ToHashSet(StringComparer.Ordinal);

        if (tags.Contains("星之楔")) return "星烁反应体系（优先触发星烁增幅与高倍率爆发）";
        if (tags.Contains("月兆")) return "月曜反应体系（优先铺满后台元素触发月反应）";
        if (tags.Contains("草元素") && tags.Contains("水元素") && tags.Contains("雷元素")) return "超激绽体系（草+水产草原核，雷后台高频引爆超绽放并兼顾激化）";
        if (tags.Contains("草元素") && tags.Contains("雷元素")) return "激化体系（优先挂草触发原激化，后台雷与草高频吃激化加成）";
        if (tags.Contains("草元素") && tags.Contains("水元素")) return "绽放体系（高频水草触发草原核爆炸）";
        if (tags.Contains("火元素") && tags.Contains("水元素")) return "蒸发体系（优先铺水底，让火系核心技能吃蒸发）";
        if (tags.Contains("火元素") && tags.Contains("冰元素")) return "融化体系（先挂冰/火底，让主C爆发吃融化）";
        if (tags.Contains("水元素") && tags.Contains("冰元素")) return "冻结体系（冰水冻结控场，稳定输出环境）";
        return hasOnFieldDps ? "常规主C增幅/直伤队" : "后台速切多核队";
    }

    /// <summary>
    /// 推荐兜底站场攻击角色：优先站场主C，其次优质法器/元素普攻驱动位。
    /// </summary>
    internal static string RecommendFallbackDriver(IReadOnlyList<string> team, IReadOnlyList<string> onField)
    {
        if (team.Count == 0)
        {
            return string.Empty;
        }

        if (onField.Count > 0)
        {
            return onField[0];
        }

        foreach (var preferred in PreferredDrivers)
        {
            if (team.Contains(preferred, StringComparer.Ordinal))
            {
                return preferred;
            }
        }

        return team[0];
    }

    /// <summary>
    /// 依据实际入队角色生成必须落实的硬性操作约束清单。
    /// </summary>
    private static List<string> BuildHardConstraints(IReadOnlyList<string> team, IReadOnlyList<string> sustains)
    {
        var list = new List<string>();
        var set = new HashSet<string>(team, StringComparer.Ordinal);

        if (set.Contains("八重神子"))
        {
            list.Add("八重神子：必须使用 `UseSkillTimesIfReady(times=3, hold=false)` 或连招内 `UseSkillTimes(times=3, hold=false)` 一次性铺满 3 株杀生樱；`UseBurst/UseBurstIfReady` 后必须紧跟 `UseSkillTimes(times=3, hold=false)` 重新铺场。");
        }
        if (set.Contains("魈"))
        {
            list.Add("魈：开 Q 前优先 `UseSkillTimes(times=2, hold=false)` 连放 2 次 E 产球吃球。");
        }
        if (set.Contains("娜维娅"))
        {
            list.Add("娜维娅：贴近敌人可使用 `UseSkillTimes(times=2, hold=false)` 连放两炮。");
        }
        if (set.Contains("钟离"))
        {
            list.Add("钟离：所有 E 技能调用必须 `hold=true` 长按开盾，禁止点按 E。");
        }
        if (set.Contains("班尼特"))
        {
            list.Add("班尼特：所有 E 技能调用必须 `hold=false` 点按产球，禁止长按击飞自身。");
        }
        if (set.Contains("纳西妲"))
        {
            list.Add("纳西妲：已内置长按 E 360° 扫屏挂草特化并正常记录冷却，可优先在开局连招使用 `hold=true` 群挂草，快速补草用 `hold=false`。");
        }
        if (set.Contains("芙宁娜") && sustains.Count > 0)
        {
            list.Add($"芙宁娜：先开芙宁娜 EQ，再衔接治疗位（{JoinOrNone(sustains)}）抬血以叠满气氛值增伤。");
        }
        if (set.Contains("香菱") && set.Contains("班尼特"))
        {
            list.Add("香菱 + 班尼特：香菱 Q 锁面板，务必排在班尼特 Q 之后施放。");
        }
        if (set.Contains("菲谢尔"))
        {
            list.Add("菲谢尔：务必用 `SetManualSkillCd(菲谢尔, 25)`；E 与 Q 错开覆盖奥兹，不要连续 EQ。");
        }
        foreach (var ch in new[] { "枫原万叶", "嘉明", "闲云" })
        {
            if (set.Contains(ch))
            {
                list.Add($"{ch}：E 后必须紧跟 `Attack` 完成下落攻击。");
            }
        }
        if (set.Contains("希诺宁"))
        {
            list.Add("希诺宁：E 后必须紧跟 `Attack` 激活减抗，禁止单放 E 就切走。");
        }
        if (set.Contains("杜林"))
        {
            list.Add("杜林：E 后必须紧跟 `Attack` 完成启动。");
        }
        foreach (var ch in new[] { "那维莱特", "桑多涅", "奈芙尔", "恰斯卡" })
        {
            if (set.Contains(ch))
            {
                list.Add($"{ch}：站场核心输出必须使用 `Charge` 重击，不要用普攻替代。");
            }
        }
        if (sustains.Count > 0)
        {
            list.Add($"生存保命：队内有生存位（{JoinOrNone(sustains)}），请在 `Selector` 最顶部放置 `IsLowHp` 条件分支，低血量时优先切出治疗或开盾。");
        }

        return list;
    }

    private static string JoinOrNone(IReadOnlyCollection<string> names) =>
        names.Count == 0 ? "无" : string.Join("、", names);
}
