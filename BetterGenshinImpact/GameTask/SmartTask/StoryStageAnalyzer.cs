using System;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 主线/世界任务左侧追踪栏语义阶段分类。
/// </summary>
public enum StoryStageKind
{
    /// <summary>无法识别的阶段。</summary>
    Unknown,

    /// <summary>需要调整游戏内时钟（如“等到次日 08:00~12:00”）。</summary>
    AdjustTime,

    /// <summary>需要与指定 NPC 对话或回报。</summary>
    Talk,

    /// <summary>需要前往/跟随/寻找目标地点。</summary>
    Approach,

    /// <summary>需要击败/消灭/保护的战斗阶段。</summary>
    Combat,

    /// <summary>需要调查/激活/破解机关或收集线索。</summary>
    InvestigateOrPuzzle,

    /// <summary>需要进入秘境/遗迹/内部区域。</summary>
    DomainOrIndoor,

    /// <summary>检测到任务完成。</summary>
    Completed
}

/// <summary>
/// 左侧追踪栏语义解析结果。
/// </summary>
/// <param name="Kind">主线阶段类别。</param>
/// <param name="TargetHour">若为调时间阶段，解析出的目标小时（0~23）。</param>
/// <param name="TargetMinute">若为调时间阶段，解析出的目标分钟（0~59）。</param>
/// <param name="TargetName">若为对话/回报阶段，解析出的 NPC 名称。</param>
/// <param name="Advice">提供给大脑的简短中文行动建议。</param>
public sealed record StoryStageAnalysis(
    StoryStageKind Kind,
    int? TargetHour,
    int? TargetMinute,
    string? TargetName,
    string Advice);

/// <summary>
/// 主线/世界任务追踪文本纯逻辑语义解析器：
/// 把左侧追踪栏短句解析为结构化阶段类别、目标时间或 NPC 名称，
/// 既驱动确定性快反射（省掉冗余 LLM 调用），也降低大脑误判概率。
/// </summary>
public static class StoryStageAnalyzer
{
    private static readonly Regex TimeColonPattern = new(@"(\d{1,2})\s*[:：]\s*(\d{2})", RegexOptions.Compiled);
    private static readonly Regex TimeHourPattern = new(@"(\d{1,2})\s*点", RegexOptions.Compiled);

    private static readonly Regex TalkWithPattern = new(@"与\s*([^\s，。！？、:：]{1,10}?)\s*(?:对话|交谈|汇合|碰面|谈话)", RegexOptions.Compiled);
    private static readonly Regex ReportToPattern = new(@"向\s*([^\s，。！？、:：]{1,10}?)\s*(?:回报|打听|询问|报告|复命)", RegexOptions.Compiled);
    private static readonly Regex FindNpcPattern = new(@"找\s*([^\s，。！？、:：]{1,10}?)\s*(?:对话|聊聊|询问|交谈)", RegexOptions.Compiled);
    private static readonly Regex[] NpcPatterns = [TalkWithPattern, ReportToPattern, FindNpcPattern];

    /// <summary>
    /// 解析左侧追踪栏 OCR 文本。
    /// </summary>
    /// <param name="trackerText">左侧追踪栏文本。</param>
    /// <returns>结构化语义解析结果。</returns>
    public static StoryStageAnalysis Analyze(string? trackerText)
    {
        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return new StoryStageAnalysis(StoryStageKind.Unknown, null, null, null, "左侧无追踪文本，结合截图确认是否处于播片/已完成。");
        }

        var text = trackerText.Trim();

        // 1. 已完成判定（防止误判仍有 x/y 未满进度的阶段）
        if (text.Contains("任务完成", StringComparison.Ordinal)
            && !(TrackerReader.ParseProgress(text) is { } prog && prog.Current < prog.Total))
        {
            return new StoryStageAnalysis(StoryStageKind.Completed, null, null, null, "本章节已完成；若开启连推模式，请按 J 检查并追踪下一章（如魔神任务下一幕），确认无可推进章节再 finish_task。");
        }

        // 2. 调时间阶段解析
        if (ContainsAny(text, "调整时间", "等到", "等待至", "次日", "第二天", "清晨", "夜晚", "午夜", "正午", "黄昏", "傍晚", "凌晨"))
        {
            var (hour, minute) = ParseTargetTime(text);
            return new StoryStageAnalysis(
                StoryStageKind.AdjustTime,
                hour,
                minute,
                null,
                hour is { } h
                    ? $"调时间阶段，建议直接调用 set_game_time(hour={h}, minute={minute ?? 0})。"
                    : "调时间阶段，请结合截图确认目标时段后调用 set_game_time。");
        }

        // 3. 战斗阶段解析
        if (ContainsAny(text, "击败", "消灭", "击退", "保护", "清理", "迎战", "魔物", "打倒")
            || (TrackerReader.ParseProgress(text) is { } combatProg && combatProg.Current < combatProg.Total
                && ContainsAny(text, "敌", "怪", "丘丘", "愚人众", "遗迹", "盗宝团", "镀金旅团")))
        {
            return new StoryStageAnalysis(StoryStageKind.Combat, null, null, null, "战斗阶段，靠近后调用 auto_fight（试用/5人队自动兜底）。");
        }

        // 4. 对话/回报阶段解析
        var npc = ExtractNpcName(text);
        if (npc != null || ContainsAny(text, "对话", "交谈", "汇报", "回报", "谈话", "倾听"))
        {
            var advice = string.IsNullOrEmpty(npc)
                ? "对话阶段，靠近并出现 F 提示后调用 interact -> auto_dialogue。"
                : $"对话阶段（目标：{npc}），靠近出现 F 提示后 interact(target_name=\"{npc}\") -> auto_dialogue。";
            return new StoryStageAnalysis(StoryStageKind.Talk, null, null, npc, advice);
        }

        // 5. 调查/机关/解谜阶段
        if (ContainsAny(text, "调查", "激活", "启动", "解开", "破解", "机关", "方碑", "线索", "供奉", "点燃", "收集", "触碰", "观察"))
        {
            return new StoryStageAnalysis(StoryStageKind.InvestigateOrPuzzle, null, null, null, "调查/解谜阶段，如机制不明可先 fetch_quest_playbook 查攻略。");
        }

        // 6. 秘境/室内入口
        if (ContainsAny(text, "进入", "秘境", "深处", "遗迹", "内部"))
        {
            return new StoryStageAnalysis(StoryStageKind.DomainOrIndoor, null, null, null, "进入/室内阶段，靠近入口后 interact 进入，室内依赖小地图防卡死。");
        }

        // 7. 常规赶路/前往阶段
        if (ContainsAny(text, "前往", "跟随", "到达", "寻找", "回到", "离开", "追踪"))
        {
            return new StoryStageAnalysis(StoryStageKind.Approach, null, null, null, "赶路阶段，远距先 teleport_near_objective，近距 walk_toward_objective。");
        }

        return new StoryStageAnalysis(StoryStageKind.Unknown, null, null, null, "结合截图与追踪文本自主判断下一步。");
    }

    private static (int? Hour, int? Minute) ParseTargetTime(string text)
    {
        var colonMatch = TimeColonPattern.Match(text);
        if (colonMatch.Success
            && int.TryParse(colonMatch.Groups[1].Value, out var ch) && ch is >= 0 and <= 23
            && int.TryParse(colonMatch.Groups[2].Value, out var cm) && cm is >= 0 and <= 59)
        {
            return (ch, cm);
        }

        var hourMatch = TimeHourPattern.Match(text);
        if (hourMatch.Success
            && int.TryParse(hourMatch.Groups[1].Value, out var hh) && hh is >= 0 and <= 23)
        {
            return (hh, 0);
        }

        if (ContainsAny(text, "午夜", "凌晨")) return (0, 0);
        if (ContainsAny(text, "正午", "中午")) return (12, 0);
        if (ContainsAny(text, "下午")) return (15, 0);
        if (ContainsAny(text, "黄昏", "傍晚")) return (18, 0);
        if (ContainsAny(text, "夜晚", "晚上")) return (20, 0);
        if (ContainsAny(text, "清晨", "次日", "第二天", "白天", "上午", "早上")) return (8, 0);
        return (null, null);
    }

    private static string? ExtractNpcName(string text)
    {
        foreach (var pattern in NpcPatterns)
        {
            var match = pattern.Match(text);
            if (match.Success)
            {
                var name = match.Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }
        }

        return null;
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (text.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
