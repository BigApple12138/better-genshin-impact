using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 冒险之证委托页 OCR 文本的纯逻辑解析器。
/// 负责识别“每日委托奖励 n/4”“今日奖励已领取”进度，并提取候选委托名。
/// </summary>
public static class CommissionListParser
{
    /// <summary>
    /// 委托名中需要排除的奖励/提示/冒险之证界面干扰类关键词。
    /// </summary>
    private static readonly Regex NoiseKeywords = new(
        "原石|摩拉|冒险阅历|好感|奖励|委托|完成|领取|限时|剩余|本周|砺行|进度|追踪|前往|见闻|讨伐|秘境|指南|原粹树脂|树脂消耗|历练点|长效历练|查看详情|凯瑟琳|冒险家协会",
        RegexOptions.Compiled);

    /// <summary>
    /// 冒险之证委托页顶部的地区下拉框文本（整行精确匹配，避免误伤包含地区字的真实委托名）。
    /// </summary>
    private static readonly Regex RegionHeaderNames = new(
        "^(蒙德|璃月|稻妻|须弥|枫丹|纳塔|至冬|随机)$",
        RegexOptions.Compiled);

    /// <summary>
    /// 委托进度匹配：提取“已完成/总数”。
    /// </summary>
    private static readonly Regex ProgressPattern = new(@"(\d+)\s*/\s*(\d+)", RegexOptions.Compiled);

    /// <summary>
    /// 独立成行的进度匹配（标题标签未识别时兜底）。
    /// </summary>
    private static readonly Regex StandaloneProgressPattern = new(@"^\s*(\d+)\s*/\s*(\d+)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// 委托名最小有效长度（去空白后）。
    /// </summary>
    private const int MinNameLength = 2;

    /// <summary>
    /// 委托名最大有效长度（去空白后）。
    /// </summary>
    private const int MaxNameLength = 20;

    /// <summary>
    /// 最多提取的候选委托数量。
    /// </summary>
    private const int MaxEntries = 4;

    /// <summary>
    /// 当天每日委托总数（游戏固定 4 条，未读到进度时作为默认总数）。
    /// </summary>
    private const int DefaultTotal = 4;

    /// <summary>
    /// 解析委托页 OCR 行文本。
    /// </summary>
    /// <param name="lines">OCR 分行文本。</param>
    /// <param name="rawOcr">页面完整原始 OCR 文本，原样透传用于日志。</param>
    /// <param name="dailyRewardsLabel">进度标题标签，如“每日委托奖励”。</param>
    /// <param name="dailyClaimedLabel">已领取提示标签，如“今日奖励已领取”。</param>
    /// <returns>解析结果；无法识别任何进度或委托名时 <c>Recognized</c> 为 false。</returns>
    public static CommissionList Parse(
        IReadOnlyList<string> lines,
        string rawOcr,
        string dailyRewardsLabel,
        string dailyClaimedLabel)
    {
        // 第一优先：任一命中“今日奖励已领取”即视为当天 4/4 完成，不再提取候选委托
        if (!string.IsNullOrEmpty(dailyClaimedLabel)
            && lines.Any(line => ContainsLabel(line, dailyClaimedLabel)))
        {
            return new CommissionList(true, DefaultTotal, DefaultTotal, [], rawOcr);
        }

        // 第二优先：进度提取。先在标题行里找 x/y，再退化为全量行中首个独立进度行
        var progressFound = TryParseProgress(lines, dailyRewardsLabel, out var doneCount, out var total);

        // 第三优先：提取候选委托名（按出现顺序去重，最多 4 条）
        var entries = ExtractEntries(lines, dailyRewardsLabel, dailyClaimedLabel);

        // 进度或候选任一命中即认为成功识别
        var recognized = progressFound || entries.Count > 0;
        return new CommissionList(
            recognized,
            progressFound ? doneCount : 0,
            progressFound ? total : DefaultTotal,
            entries,
            rawOcr);
    }

    /// <summary>
    /// 提取委托进度：优先在含标题标签的行里匹配，否则找独立成行的 x/y。
    /// 委托页同时存在“本周砺行进度 0/5”等其它计数，因此优先采用分母为当日委托总数（4）的结果；
    /// 没有 x/4 时才退回首个可用计数，避免把周进度误当成每日委托进度。
    /// </summary>
    private static bool TryParseProgress(IReadOnlyList<string> lines, string dailyRewardsLabel, out int done, out int total)
    {
        done = 0;
        total = 0;
        var hasFallback = false;
        var fallbackDone = 0;
        var fallbackTotal = 0;

        // 1. 标题行（含“每日委托奖励”标签）优先
        if (!string.IsNullOrEmpty(dailyRewardsLabel))
        {
            foreach (var line in lines)
            {
                if (!ContainsLabel(line, dailyRewardsLabel))
                {
                    continue;
                }
                var titled = ProgressPattern.Match(line);
                if (!titled.Success || !TrySet(titled, out var d, out var t))
                {
                    continue;
                }
                if (t == DefaultTotal)
                {
                    done = d;
                    total = t;
                    return true;
                }
                if (!hasFallback)
                {
                    hasFallback = true;
                    fallbackDone = d;
                    fallbackTotal = t;
                }
            }
        }

        // 2. 标题行未命中分母 4 时，扫描独立进度行（同样优先分母 4，并排除“本周”周进度行）
        foreach (var line in lines)
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }
            var standalone = StandaloneProgressPattern.Match(line);
            if (!standalone.Success || !TrySet(standalone, out var d, out var t))
            {
                continue;
            }
            if (t == DefaultTotal)
            {
                done = d;
                total = t;
                return true;
            }
            if (!hasFallback && !IsWeeklyProgressLine(line))
            {
                hasFallback = true;
                fallbackDone = d;
                fallbackTotal = t;
            }
        }

        if (hasFallback)
        {
            done = fallbackDone;
            total = fallbackTotal;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 判断独立进度行是否属于周进度（如“本周砺行进度 0/5”），避免误当每日委托进度。
    /// </summary>
    /// <param name="line">OCR 行文本。</param>
    /// <returns>是周进度行返回 true。</returns>
    private static bool IsWeeklyProgressLine(string line)
    {
        return line.Contains("本周", StringComparison.Ordinal)
               || line.Contains("周", StringComparison.Ordinal)
               || line.Contains("weekly", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把正则匹配结果转换为进度数值，数字非法时返回 false。
    /// </summary>
    private static bool TrySet(Match match, out int done, out int total)
    {
        done = 0;
        total = 0;
        if (!int.TryParse(match.Groups[1].Value, out var d) || !int.TryParse(match.Groups[2].Value, out var t))
        {
            return false;
        }
        done = d;
        total = t;
        return true;
    }

    /// <summary>
    /// 从 OCR 行中提取候选委托名。
    /// </summary>
    private static List<CommissionEntry> ExtractEntries(
        IReadOnlyList<string> lines,
        string dailyRewardsLabel,
        string dailyClaimedLabel)
    {
        var entries = new List<CommissionEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            // 去掉全部空白后的名称用于长度校验与去重
            var name = new string(line.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (name.Length < MinNameLength || name.Length > MaxNameLength)
            {
                continue;
            }

            // 排除包含数字、标题/领取标签以及奖励提示关键词的行
            if (name.Any(char.IsDigit))
            {
                continue;
            }
            if (ContainsLabel(line, dailyRewardsLabel))
            {
                continue;
            }
            if (ContainsLabel(line, dailyClaimedLabel))
            {
                continue;
            }
            if (NoiseKeywords.IsMatch(name) || RegionHeaderNames.IsMatch(name))
            {
                continue;
            }

            // 排除纯符号行（至少需要一个字母或文字）
            if (!name.Any(char.IsLetter))
            {
                continue;
            }

            // 去重后按出现顺序加入，最多 4 条
            if (!seen.Add(name))
            {
                continue;
            }

            entries.Add(new CommissionEntry(entries.Count, name, line));
            if (entries.Count >= MaxEntries)
            {
                break;
            }
        }

        return entries;
    }

    /// <summary>
    /// 去掉文本中的全部空白字符，消除 OCR 空格/换行差异。
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <returns>去空白后的文本；输入为空时返回空字符串。</returns>
    private static string CompactText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
    }

    /// <summary>
    /// 判断 OCR 行是否包含标签：双方去掉全部空白后按忽略大小写比较，兼容各语言无空格或小写的标签文本。
    /// </summary>
    /// <param name="line">OCR 行文本。</param>
    /// <param name="label">游戏语言对应的标签文本。</param>
    /// <returns>命中标签返回 true。</returns>
    private static bool ContainsLabel(string? line, string? label)
    {
        if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(label))
        {
            return false;
        }

        var compactLabel = CompactText(label);
        return compactLabel.Length > 0
            && CompactText(line).Contains(compactLabel, StringComparison.OrdinalIgnoreCase);
    }
}
