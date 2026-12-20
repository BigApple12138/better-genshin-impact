using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 剧情/世界任务 Playbook 的高层动作动词。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum PlaybookVerb
{
    Teleport,
    Navigate,
    Interact,
    Combat,
    Puzzle,
    SetTime,
    Dialogue
}

/// <summary>
/// 步骤目标类型。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum PlaybookTargetKind
{
    Waypoint,
    Npc,
    Mechanism,
    EnemyWave,
    Area,
    Clock,
    Unknown
}

/// <summary>
/// 单步失败后的回退策略。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum PlaybookFailPolicy
{
    RetryStep,
    ReSyncTracker,
    SkipToNext,
    Takeover
}

/// <summary>
/// Playbook 攻略来源元数据。
/// </summary>
public sealed record PlaybookSource(
    string Wiki,
    string Url,
    DateTimeOffset FetchedAtUtc);

/// <summary>
/// Playbook 单步目标实体。
/// </summary>
public sealed record PlaybookTarget(
    PlaybookTargetKind Kind,
    string Name,
    string? Region = null);

/// <summary>
/// 可执行任务步骤图中的单个节点。
/// </summary>
public sealed record PlaybookStep(
    string Id,
    PlaybookVerb Verb,
    string ObjectiveText,
    PlaybookTarget? Target,
    string? PuzzleHint,
    string DoneSignal,
    int TimeoutSec,
    string[] Next,
    PlaybookFailPolicy OnFail = PlaybookFailPolicy.RetryStep,
    bool RequiresHuman = false);

/// <summary>
/// 蒸馏后的原神任务可执行步骤图（Playbook）。
/// </summary>
public sealed record QuestPlaybook(
    string SchemaVersion,
    string? QuestId,
    string Title,
    PlaybookSource Source,
    string? StartLocation,
    string[] PrereqQuests,
    PlaybookStep[] Steps);

/// <summary>
/// 原神攻略 Wikitext 清洗与 Playbook 校验/中途对齐工具。
/// 确定性剥离剧情对白、画廊、分类和模板噪音，仅保留任务流程、玩法要点与解谜提示。
/// </summary>
public static partial class QuestPlaybookToolkit
{
    /// <summary>
    /// 保留给 LLM 的最大清洗后攻略字符数，防止超长页面撑爆上下文。
    /// </summary>
    public const int MaxDistilledTextLength = 6000;

    /// <summary>
    /// Fandom / BWIKI 中属于冗余噪音（直接整节丢弃）的标题关键字。
    /// </summary>
    private static readonly string[] DropSectionKeywords =
    [
        "任务剧情", "剧情对话", "对话", "语音", "配音", "角色台词", "画廊", "图集", "更新历史", "版本历史", "参考", "琐事", "彩蛋",
        "dialogue", "soundtrack", "trivia", "gallery", "video guide", "other languages", "change history", "references", "navigation"
    ];

    /// <summary>
    /// 清洗 MediaWiki 原始 Wikitext：剥离对白块、HTML 注释、画廊、分类和冗长模板，
    /// 仅保留对执行任务有价值的步骤、地点与解谜提示。
    /// </summary>
    /// <param name="rawWikitext">从 BWIKI 或 Fandom API 获取的原始 Wikitext。</param>
    /// <param name="maxLength">最大返回字符数。</param>
    /// <returns>精简后的纯文本攻略。</returns>
    public static string StripWikitextBloat(string? rawWikitext, int maxLength = MaxDistilledTextLength)
    {
        if (string.IsNullOrWhiteSpace(rawWikitext))
        {
            return string.Empty;
        }

        var text = rawWikitext.Replace("\r\n", "\n");

        // 1. 剥离 HTML 注释、画廊、ref 标签和 Fandom 对话块
        text = HtmlCommentRegex().Replace(text, string.Empty);
        text = GalleryBlockRegex().Replace(text, string.Empty);
        text = RefBlockRegex().Replace(text, string.Empty);
        text = DialogueTemplateRegex().Replace(text, string.Empty);
        text = CategoryLinkRegex().Replace(text, string.Empty);

        // 2. 按二级/三级标题过滤掉剧情对话、画廊、其他语言等噪音章节
        var lines = text.Split('\n');
        var kept = new List<string>(lines.Length);
        var dropping = false;
        var dropLevel = 0;

        foreach (var rawLine in lines)
        {
            var headingMatch = WikiHeadingRegex().Match(rawLine);
            if (headingMatch.Success)
            {
                var level = headingMatch.Groups[1].Value.Length;
                var title = headingMatch.Groups[2].Value.Trim();

                if (ShouldDropSection(title))
                {
                    dropping = true;
                    dropLevel = level;
                    continue;
                }

                if (dropping && level <= dropLevel)
                {
                    dropping = false;
                }
            }

            if (dropping)
            {
                continue;
            }

            var cleaned = CleanInlineMarkup(rawLine);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                kept.Add(cleaned);
            }
        }

        var result = string.Join("\n", kept).Trim();
        if (maxLength > 0 && result.Length > maxLength)
        {
            return result[..maxLength] + "\n…(已截断)";
        }

        return result;
    }

    /// <summary>
    /// 校验反序列化后的 Playbook 结构完整性（至少 1 步、非空目标文本、合法的 Next 边引用）。
    /// </summary>
    public static IReadOnlyList<string> Validate(QuestPlaybook? playbook)
    {
        var errors = new List<string>();
        if (playbook == null)
        {
            errors.Add("Playbook 不能为空。");
            return errors;
        }

        if (string.IsNullOrWhiteSpace(playbook.Title))
        {
            errors.Add("缺少任务标题 Title。");
        }

        if (playbook.Steps == null || playbook.Steps.Length == 0)
        {
            errors.Add("Playbook 至少需要包含 1 个步骤。");
            return errors;
        }

        var idSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in playbook.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.Id))
            {
                errors.Add("存在空步骤 Id。");
            }
            else if (!idSet.Add(step.Id))
            {
                errors.Add($"步骤 Id 重复：{step.Id}");
            }

            if (string.IsNullOrWhiteSpace(step.ObjectiveText))
            {
                errors.Add($"步骤 {step.Id} 缺少 ObjectiveText。");
            }
        }

        foreach (var step in playbook.Steps)
        {
            if (step.Next == null)
            {
                continue;
            }

            foreach (var nextId in step.Next)
            {
                if (!idSet.Contains(nextId))
                {
                    errors.Add($"步骤 {step.Id} 引用了不存在的后续步骤 Id：{nextId}");
                }
            }
        }

        return errors;
    }

    /// <summary>
    /// 根据游戏 HUD 当前任务追踪文本，在 Playbook 中重新定位最匹配的步骤（处理玩家中途接续或任务重置导致的指针漂移）。
    /// </summary>
    /// <param name="playbook">任务步骤图。</param>
    /// <param name="trackerText">屏幕左侧任务追踪器 OCR 文本。</param>
    /// <param name="completedStepIds">已完成步骤 ID 集合（优先匹配未完成步骤）。</param>
    /// <returns>最匹配的步骤；无足够重合度时返回 null。</returns>
    public static PlaybookStep? MatchStepByTrackerText(
        QuestPlaybook playbook,
        string? trackerText,
        ISet<string>? completedStepIds = null)
    {
        if (playbook?.Steps == null || playbook.Steps.Length == 0 || string.IsNullOrWhiteSpace(trackerText))
        {
            return null;
        }

        var normalizedTracker = NormalizeForMatch(trackerText);
        if (normalizedTracker.Length < 2)
        {
            return null;
        }

        PlaybookStep? best = null;
        var bestScore = 0.0;

        foreach (var step in playbook.Steps)
        {
            if (completedStepIds != null && completedStepIds.Contains(step.Id))
            {
                continue;
            }

            var candidate = NormalizeForMatch(step.ObjectiveText);
            if (candidate.Length < 2)
            {
                continue;
            }

            double score;
            if (normalizedTracker.Contains(candidate, StringComparison.Ordinal)
                || candidate.Contains(normalizedTracker, StringComparison.Ordinal))
            {
                score = 1.0;
            }
            else
            {
                score = ComputeBigramDice(normalizedTracker, candidate);
            }

            if (score > bestScore && score >= 0.35)
            {
                bestScore = score;
                best = step;
            }
        }

        return best;
    }

    private static bool ShouldDropSection(string title)
    {
        var lower = title.Trim().ToLowerInvariant();
        return DropSectionKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
    }

    private static string CleanInlineMarkup(string line)
    {
        var s = line.Trim();
        if (s.Length == 0)
        {
            return string.Empty;
        }

        // [[Target|Display]] -> Display；[[Target]] -> Target
        s = WikiPipedLinkRegex().Replace(s, "$1");
        s = WikiPlainLinkRegex().Replace(s, "$1");
        // 去掉常见音频/文件嵌入 [[File:...]] / [[文件:...]]
        s = FileLinkRegex().Replace(s, string.Empty);
        // 展开 {{Enemy|丘丘人|x=3}} -> 丘丘人
        s = SimpleEntityTemplateRegex().Replace(s, "$1");
        // 移除粗体/斜体标记与残留 HTML 标签
        s = s.Replace("'''", string.Empty).Replace("''", string.Empty);
        s = HtmlTagRegex().Replace(s, string.Empty);
        return MultiSpaceRegex().Replace(s, " ").Trim();
    }

    private static string NormalizeForMatch(string text)
    {
        var chars = text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    private static double ComputeBigramDice(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2)
        {
            return 0.0;
        }

        var setA = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < a.Length - 1; i++)
        {
            setA.Add(a.Substring(i, 2));
        }

        var setB = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < b.Length - 1; i++)
        {
            setB.Add(b.Substring(i, 2));
        }

        var intersection = setA.Count(setB.Contains);
        return (2.0 * intersection) / (setA.Count + setB.Count);
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<gallery[^>]*>.*?</gallery>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex GalleryBlockRegex();

    [GeneratedRegex(@"<ref[^>]*>.*?</ref>|<ref[^/>]*/>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RefBlockRegex();

    [GeneratedRegex(@"\{\{\s*Dialogue\s+Start\s*\}\}.*?\{\{\s*Dialogue\s+End\s*\}\}", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DialogueTemplateRegex();

    [GeneratedRegex(@"\[\[\s*(?:Category|分类):[^\]]+\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex CategoryLinkRegex();

    [GeneratedRegex(@"^(={2,4})\s*([^=]+?)\s*\1\s*$")]
    private static partial Regex WikiHeadingRegex();

    [GeneratedRegex(@"\[\[(?:File|Image|文件|图像):[^\]]+\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex FileLinkRegex();

    [GeneratedRegex(@"\[\[[^|\]]+\|([^\]]+)\]\]")]
    private static partial Regex WikiPipedLinkRegex();

    [GeneratedRegex(@"\[\[([^\]]+)\]\]")]
    private static partial Regex WikiPlainLinkRegex();

    [GeneratedRegex(@"\{\{(?:Enemy|Item|Achievement|Quest|Color)\|([^|}]+)(?:\|[^}]*)?\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex SimpleEntityTemplateRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpaceRegex();
}
