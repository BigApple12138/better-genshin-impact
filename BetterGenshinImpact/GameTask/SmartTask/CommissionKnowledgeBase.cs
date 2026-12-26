using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 每日委托的细粒度玩法类别，用于指导导航、战斗贴近策略与 LLM 决策。
/// </summary>
[JsonConverter(typeof(StringEnumConverter))]
public enum CommissionCategory
{
    Unknown,
    Combat,
    DestroyStructure,
    Escort,
    TimedChallenge,
    Dialogue,
    Interact,
    ElementalPuzzle
}

/// <summary>
/// 每日委托结构化知识条目：记录固定委托池中每条委托的核心目标、阶段流程与关键坑点。
/// </summary>
public sealed record CommissionKnowledgeEntry(
    string Title,
    CommissionCategory Category,
    string Goal,
    string[] Steps,
    string Tips,
    string[]? Aliases = null,
    bool NeedsCloseApproach = false,
    string Source = "builtin");

/// <summary>
/// 每日委托固定池知识库：
/// 1. 优先查本地持久化池（<c>User\CommissionKnowledge\commissions.json</c>）；
/// 2. 其次查内置高频委托固定池（覆盖蒙德/璃月/稻妻/须弥/枫丹/纳塔常见委托）；
/// 3. 未命中时可选自动调用 <see cref="FetchQuestPlaybookSkill"/> 从 BWIKI 拉取并提炼精简条目后落盘保存，
///    后续再刷到同一委托零联网、零延迟直接命中。
/// </summary>
public sealed class CommissionKnowledgeBase
{
    private const string RelativeStorePath = @"User\CommissionKnowledge\commissions.json";
    private static readonly object FileLock = new();

    private readonly string _storePath;
    private readonly Func<string, CancellationToken, Task<string?>>? _onlineFetcher;

    /// <summary>
    /// 创建委托知识库实例。
    /// </summary>
    /// <param name="storePath">可选自定义本地存储路径（默认落在 <c>User\CommissionKnowledge\commissions.json</c>）。</param>
    /// <param name="onlineFetcher">可选联网攻略拉取回调（传入委托名，返回清洗后的攻略文本）；默认使用 <see cref="FetchQuestPlaybookSkill"/>。</param>
    public CommissionKnowledgeBase(
        string? storePath = null,
        Func<string, CancellationToken, Task<string?>>? onlineFetcher = null)
    {
        _storePath = string.IsNullOrWhiteSpace(storePath)
            ? Global.Absolute(RelativeStorePath)
            : storePath;
        _onlineFetcher = onlineFetcher;
    }

    /// <summary>
    /// 仅查本地持久化池、内置固定池与追踪文本兜底（零网络、零阻塞，供单帧观察器同步调用）。
    /// </summary>
    public CommissionKnowledgeEntry? ResolveLocalOrFallback(string? commissionTitle, string? trackerText)
    {
        var cleanTitle = CleanTitle(commissionTitle);
        var cleanTracker = CleanTitle(trackerText);
        var localEntries = LoadLocalEntries();
        return FindBestMatch(localEntries, cleanTitle)
               ?? FindBestMatch(localEntries, cleanTracker)
               ?? FindBestMatch(BuiltinEntries, cleanTitle)
               ?? FindBestMatch(BuiltinEntries, cleanTracker)
               ?? InferFallbackFromTracker(cleanTitle, cleanTracker);
    }

    /// <summary>
    /// 解析当前委托的知识条目：优先按委托名匹配本地持久化池与内置池，未命中则按追踪文本关键词兜底或自动联网拉取并缓存。
    /// </summary>
    public async Task<CommissionKnowledgeEntry?> ResolveAsync(
        string? commissionTitle,
        string? trackerText,
        GameRuntime? runtime,
        AllConfig? config,
        SmartSkillSession? session,
        ILogger? logger,
        CancellationToken ct)
    {
        var cleanTitle = CleanTitle(commissionTitle);
        var cleanTracker = CleanTitle(trackerText);

        // 1. 先查本地持久化池（支持用户自定义覆盖与历史联网蒸馏缓存）
        var localEntries = LoadLocalEntries();
        var hit = FindBestMatch(localEntries, cleanTitle) ?? FindBestMatch(localEntries, cleanTracker);
        if (hit != null)
        {
            return hit;
        }

        // 2. 再查内置高频委托固定池
        hit = FindBestMatch(BuiltinEntries, cleanTitle) ?? FindBestMatch(BuiltinEntries, cleanTracker);
        if (hit != null)
        {
            return hit;
        }

        // 3. 若有明确委托名（非纯“消灭所有魔物”类子目标），尝试联网查 BWIKI 并提炼落盘
        if (!string.IsNullOrWhiteSpace(cleanTitle) && !IsGenericSubObjective(cleanTitle))
        {
            try
            {
                string? rawGuide = null;
                if (_onlineFetcher != null)
                {
                    rawGuide = await _onlineFetcher(cleanTitle, ct).ConfigureAwait(false);
                }
                else if (runtime != null && config != null && session != null)
                {
                    var fetchSkill = new FetchQuestPlaybookSkill();
                    var fetchResult = await fetchSkill.ExecuteAsync(
                        runtime,
                        config,
                        session,
                        new JObject { ["quest_title"] = cleanTitle },
                        ct).ConfigureAwait(false);
                    if (fetchResult.Success && !string.IsNullOrWhiteSpace(fetchResult.Message))
                    {
                        rawGuide = fetchResult.Message;
                    }
                }

                if (!string.IsNullOrWhiteSpace(rawGuide))
                {
                    var distilled = DistillFromGuideText(cleanTitle, rawGuide);
                    SaveLocalEntry(distilled);
                    logger?.LogInformation("委托知识库：已从攻略提炼并本地缓存「{Title}」（类别={Category}）",
                        distilled.Title, distilled.Category);
                    return distilled;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                logger?.LogDebug(e, "委托知识库：联网拉取「{Title}」失败，降级为按追踪文本分类", cleanTitle);
            }
        }

        // 4. 仍未命中时，根据追踪文本生成通用的结构化指引，避免上下文完全空白
        return InferFallbackFromTracker(cleanTitle, cleanTracker);
    }

    /// <summary>
    /// 在候选条目中按精确名、别名或包含关系查找最匹配的委托知识条目。
    /// </summary>
    public static CommissionKnowledgeEntry? FindBestMatch(
        IReadOnlyList<CommissionKnowledgeEntry> entries,
        string? query)
    {
        if (entries.Count == 0 || string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var normQuery = NormalizeKey(query);
        if (normQuery.Length < 2)
        {
            return null;
        }

        // a. 精确匹配主标题或别名
        foreach (var entry in entries)
        {
            if (NormalizeKey(entry.Title) == normQuery)
            {
                return entry;
            }

            if (entry.Aliases != null && entry.Aliases.Any(a => NormalizeKey(a) == normQuery))
            {
                return entry;
            }
        }

        // b. 包含匹配（处理 OCR 带标点、前缀或地区后缀的情况，优先匹配标题更长的精确条目）
        CommissionKnowledgeEntry? best = null;
        var bestLen = 0;
        foreach (var entry in entries)
        {
            var keys = entry.Aliases == null
                ? new[] { entry.Title }
                : entry.Aliases.Prepend(entry.Title);
            foreach (var key in keys)
            {
                var normKey = NormalizeKey(key);
                if (normKey.Length < 2)
                {
                    continue;
                }

                if ((normQuery.Contains(normKey, StringComparison.Ordinal)
                     || normKey.Contains(normQuery, StringComparison.Ordinal))
                    && normKey.Length > bestLen)
                {
                    best = entry;
                    bestLen = normKey.Length;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// 从清洗后的 BWIKI 攻略文本中确定性提炼出精简结构化委托条目，避免把数千字攻略直接塞进 Prompt。
    /// </summary>
    public static CommissionKnowledgeEntry DistillFromGuideText(string title, string guideText)
    {
        var lines = guideText
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("[本地缓存", StringComparison.Ordinal)
                        && !l.StartsWith("[已拉取", StringComparison.Ordinal)
                        && !l.StartsWith("==", StringComparison.Ordinal))
            .ToList();

        var combined = string.Join(" ", lines);
        var category = ClassifyCategory(title, combined);
        var steps = lines
            .Where(l => l.Length >= 4)
            .Take(4)
            .Select(l => l.Length > 80 ? l[..80] + "…" : l)
            .ToArray();

        if (steps.Length == 0)
        {
            steps = ["传送到目标附近并沿指引前往", "按追踪提示完成对话/交互/战斗"];
        }

        var goal = steps[0];
        var tips = category switch
        {
            CommissionCategory.DestroyStructure => "必须贴近每座哨塔/路障再输出，拆完一座后继续朝下一座追踪标移动。",
            CommissionCategory.Escort => "目标会持续移动，需要跟随护送或拦截气球，切勿原地站桩。",
            CommissionCategory.TimedChallenge => "开启挑战后全程疾跑赶往终点，倒计时期间严禁传送。",
            CommissionCategory.ElementalPuzzle => "注意是否需要对应元素技能吹散/浇灭/激活机关。",
            CommissionCategory.Dialogue => "近距离（≤15m）开启 stop_on_f 寻找 NPC 对话，对话后留意是否需要跑下一处。",
            _ => "先传送到同侧/高处可达传送点，接近目标后再开打或交互。"
        };

        return new CommissionKnowledgeEntry(
            Title: title,
            Category: category,
            Goal: goal,
            Steps: steps,
            Tips: tips,
            NeedsCloseApproach: category is CommissionCategory.DestroyStructure or CommissionCategory.Escort,
            Source: "bwiki_cached");
    }

    /// <summary>
    /// 格式化成紧凑的 Prompt 注入文本，方便 LLM 一眼掌握目标与注意点。
    /// </summary>
    public static string FormatForPrompt(CommissionKnowledgeEntry entry)
    {
        var sb = new StringBuilder();
        sb.Append("【当前委托知识库】名称=").Append(entry.Title)
            .Append("；类型=").Append(entry.Category)
            .Append("；来源=").Append(entry.Source).Append('\n');
        sb.Append("核心目标：").Append(entry.Goal).Append('\n');
        if (entry.Steps.Length > 0)
        {
            sb.Append("参考流程：").AppendJoin(" → ", entry.Steps).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(entry.Tips))
        {
            sb.Append("关键提示：").Append(entry.Tips).Append('\n');
        }
        return sb.ToString();
    }

    private List<CommissionKnowledgeEntry> LoadLocalEntries()
    {
        lock (FileLock)
        {
            try
            {
                if (!File.Exists(_storePath))
                {
                    return [];
                }

                var json = File.ReadAllText(_storePath, Encoding.UTF8);
                return JsonConvert.DeserializeObject<List<CommissionKnowledgeEntry>>(json) ?? [];
            }
            catch (Exception e)
            {
                TaskControl.Logger.LogWarning(e, "本地委托知识库读取失败（返回空表）：{Path}", _storePath);
                return [];
            }
        }
    }

    /// <summary>
    /// 将新提炼的委托条目原子落盘到本地持久化池（同标题覆盖更新）。
    /// </summary>
    public void SaveLocalEntry(CommissionKnowledgeEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (FileLock)
        {
            var dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var list = LoadLocalEntries();
            // 文件存在却读出空表=损坏/被占用：先备份旧文件再写，避免单条新条目静默覆盖整个缓存池
            if (File.Exists(_storePath) && list.Count == 0)
            {
                var backup = _storePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                try
                {
                    File.Copy(_storePath, backup, overwrite: true);
                    TaskControl.Logger.LogWarning("本地委托知识库疑似损坏，已备份到 {Backup} 后重建", backup);
                }
                catch (Exception e)
                {
                    TaskControl.Logger.LogWarning(e, "本地委托知识库备份失败");
                }
            }

            var normTitle = NormalizeKey(entry.Title);
            list.RemoveAll(e => NormalizeKey(e.Title) == normTitle);
            list.Add(entry);

            var tmpPath = _storePath + ".tmp";
            File.WriteAllText(tmpPath, JsonConvert.SerializeObject(list, Formatting.Indented), Encoding.UTF8);
            File.Move(tmpPath, _storePath, overwrite: true);
        }
    }

    private static CommissionKnowledgeEntry? InferFallbackFromTracker(string title, string tracker)
    {
        var basis = !string.IsNullOrWhiteSpace(tracker) ? tracker : title;
        if (string.IsNullOrWhiteSpace(basis))
        {
            return null;
        }

        var category = ClassifyCategory(title, tracker);
        if (category == CommissionCategory.Unknown)
        {
            return null;
        }

        return category switch
        {
            CommissionCategory.DestroyStructure => new CommissionKnowledgeEntry(
                string.IsNullOrWhiteSpace(title) ? basis : title,
                category,
                "贴近并摧毁所有目标设施（如丘丘人哨塔/路障/运输气球）",
                ["传送到目标同侧传送点", "贴近第一座目标（≤8m）后开打", "拆完后继续朝下一座追踪标移动"],
                "目标可能不主动靠近玩家，切勿 20m 外原地空放技能。",
                NeedsCloseApproach: true,
                Source: "inferred"),
            CommissionCategory.Combat => new CommissionKnowledgeEntry(
                string.IsNullOrWhiteSpace(title) ? basis : title,
                category,
                "前往目标区域消灭全部魔物",
                ["传送到同侧可达传送点", "走近怪堆（≤12m）触发战斗", "清完一波后注意远处弓箭手/新增波次"],
                "如果原地战斗长时间无进度，说明剩余怪物较远，先朝追踪标靠近再打。",
                Source: "inferred"),
            CommissionCategory.TimedChallenge => new CommissionKnowledgeEntry(
                string.IsNullOrWhiteSpace(title) ? basis : title,
                category,
                "开启限时挑战并在倒计时内抵达终点或完成目标",
                ["靠近起点机关：柱状机关按 F，地面圆纹压力石盘无 F 提示，需用 walk_toward_objective(exact_reach=true) 精确走到 0m 并站稳触发", "倒计时期间全程 sprint=true 疾跑", "严禁传送"],
                "限时挑战期间传送会直接失败；遇到挡路魔物可绕过或极短时间清场。",
                Source: "inferred"),
            CommissionCategory.Dialogue => new CommissionKnowledgeEntry(
                string.IsNullOrWhiteSpace(title) ? basis : title,
                category,
                "前往目标位置与指定 NPC 对话并推进后续阶段",
                ["传送到最近城镇/同侧传送点", "接近目标时用 stop_on_f=true", "按 F 对话并用 auto_dialogue 推进"],
                "部分对话委托包含多阶段（如先对话→取物/清怪→回去回报），对话后重新看追踪文本。",
                Source: "inferred"),
            _ => new CommissionKnowledgeEntry(
                string.IsNullOrWhiteSpace(title) ? basis : title,
                category,
                "前往目标位置交互机关或调查目标点",
                ["传送到附近可达传送点", "接近目标（≤15m）开启 stop_on_f=true", "按 F 交互"],
                "路边薄荷/晶蝶不要按 F，确认距离接近目标再交互。",
                Source: "inferred")
        };
    }

    private static CommissionCategory ClassifyCategory(string title, string text)
    {
        var combined = $"{title} {text}";
        if (combined.Contains("哨塔") || combined.Contains("攀高危险") || combined.Contains("路障"))
        {
            return CommissionCategory.DestroyStructure;
        }
        if (combined.Contains("运输") || combined.Contains("气球") || combined.Contains("护送") || combined.Contains("固若金汤"))
        {
            return CommissionCategory.Escort;
        }
        if (combined.Contains("极速前进") || combined.Contains("限时") || combined.Contains("抵达终点") || combined.Contains("奔跑") || combined.Contains("竞速") || combined.Contains("蹦蹦蘑菇"))
        {
            return CommissionCategory.TimedChallenge;
        }
        if (combined.Contains("吹散") || combined.Contains("落叶") || combined.Contains("清扫") || combined.Contains("元素") || combined.Contains("浇灭"))
        {
            return CommissionCategory.ElementalPuzzle;
        }
        if (combined.Contains("消灭") || combined.Contains("魔物") || combined.Contains("击败") || combined.Contains("清理") || combined.Contains("丘丘人") || combined.Contains("深渊") || combined.Contains("愚人众") || combined.Contains("史莱姆"))
        {
            return CommissionCategory.Combat;
        }
        if (combined.Contains("交谈") || combined.Contains("对话") || combined.Contains("汇报") || combined.Contains("询问") || combined.Contains("转交"))
        {
            return CommissionCategory.Dialogue;
        }
        if (combined.Contains("调查") || combined.Contains("机关") || combined.Contains("收集") || combined.Contains("提交") || combined.Contains("寻找"))
        {
            return CommissionCategory.Interact;
        }
        return CommissionCategory.Unknown;
    }

    private static bool IsGenericSubObjective(string text)
    {
        return text.StartsWith("消灭所有魔物", StringComparison.Ordinal)
               || text.StartsWith("击败", StringComparison.Ordinal)
               || text.StartsWith("前往", StringComparison.Ordinal)
               || text.StartsWith("与", StringComparison.Ordinal);
    }

    private static string CleanTitle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // 去掉进度后缀（如 "0/10"）和首尾符号
        var s = raw.Trim();
        var slashIdx = s.IndexOf('/');
        if (slashIdx > 0)
        {
            var spaceIdx = s.LastIndexOf(' ', slashIdx);
            if (spaceIdx > 0)
            {
                s = s[..spaceIdx].Trim();
            }
        }
        return s.Trim('「', '」', '《', '》', '·', '…', '.', ' ');
    }

    private static string NormalizeKey(string text)
    {
        var chars = text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }

    /// <summary>
    /// 内置高频每日委托固定池（零联网直接命中，覆盖战斗/拆塔/护送/限时挑战/对话/元素清理等典型机制）。
    /// </summary>
    public static IReadOnlyList<CommissionKnowledgeEntry> BuiltinEntries { get; } =
    [
        new(
            "攀高危险",
            CommissionCategory.DestroyStructure,
            "摧毁区域内的 2 座丘丘人哨塔（无需清完所有杂兵）",
            ["传送到同侧传送点并靠近第一座哨塔（≤8m）", "开自动战斗或普攻拆毁第一座哨塔", "立刻朝第二座哨塔移动并拆毁"],
            "哨塔不会走过来找你，必须贴脸拆；拆完第一座后如果原地空放技能要马上停下跑去第二座。",
            Aliases: ["摧毁丘丘人哨塔"],
            NeedsCloseApproach: true),
        new(
            "危险运输情况",
            CommissionCategory.Escort,
            "追击并摧毁正在移动的史莱姆气球（无需纠缠沿途小怪）",
            ["传送到起点附近并快速贴近史莱姆气球", "贴身输出并在气球移动时持续跟进", "打爆气球即刻完成"],
            "气球会沿道路持续前进，必须短时间爆发 + 连续追赶，严禁原地站桩跟小怪缠斗。",
            Aliases: ["危险运输现象", "摧毁史莱姆气球"],
            NeedsCloseApproach: true),
        new(
            "安全运输情况",
            CommissionCategory.Escort,
            "护送货车抵达终点，沿途清除路障并击败阻拦魔物",
            ["传送到起点附近开始护送", "抢先冲到货车前方拆掉路障并清理挡路魔物", "跟随货车抵达终点"],
            "优先拆前方木质路障，货车血量有余量，不要落后货车太远。",
            NeedsCloseApproach: true),
        new(
            "固若金汤",
            CommissionCategory.Combat,
            "守护地脉镇石直到所有波次魔物被消灭",
            ["靠近地脉镇石触发守卫战斗", "在镇石附近持续自动战斗清怪", "注意优先清理围攻镇石的魔物"],
            "多波刷怪，保持在镇石周边战斗即可。",
            Aliases: ["保护地脉镇石"]),
        new(
            "丘丘人的一小步",
            CommissionCategory.Combat,
            "消灭营地内的全部丘丘人魔物",
            ["传送到同侧可达传送点", "走进营地（≤12m）开自动战斗", "清完近战怪后注意清理外围弓箭手"],
            "常见有多名远程丘丘人射手站在高台或角落，原地打完没结束时要靠近残余目标。",
            Aliases: ["邪恶的扩张", "临危受命", "冰冷的钢铁", "圆滚滚的大团骚乱", "圆滚滚的易爆品", "此路不通", "雷霆的威光", "魔物来袭"]),
        new(
            "极速前进",
            CommissionCategory.TimedChallenge,
            "与机关交互开启限时跑酷挑战，在倒计时内抵达终点",
            ["起点分两种：柱状机关靠近按 F；地面圆纹压力石盘（无 F 提示）必须用 walk_toward_objective(exact_reach=true) 精确走到 0m 并站稳触发，严禁用 500ms+ press_key 横跨石盘", "倒计时开始后全程 walk_toward_objective(sprint=true, stop_on_f=false) 冲向终点", "遇到微粒或风场沿标记前进"],
            "倒计时期间严禁传送！路上小怪尽量无视直接冲刺过去。",
            Aliases: ["限时挑战", "奔跑吧，丘丘人", "全速前进", "蹦蹦蘑菇", "追光", "水上竞速"]),
        new(
            "应急补给",
            CommissionCategory.Dialogue,
            "与 NPC 对话并提交所需补给品（如火腿/禽肉等）",
            ["传送到目标附近并走向 NPC（stop_on_f=true）", "按 F 对话并自动推进", "如弹出提交物品界面用 click_point 选中并点击交付"],
            "涉及背包提交弹窗时，需要用 click_point 选物品并点确认交付。",
            Aliases: ["餐品订单", "紧急修理"]),
        new(
            "语言交流",
            CommissionCategory.Dialogue,
            "与艾拉·马斯克对话，随后悄悄靠近丘丘人并与之交流",
            ["先找艾拉·马斯克对话", "缓慢靠近目标丘丘人（不要攻击！）", "与丘丘人对话完成交流"],
            "千万不要主动攻击丘丘人，直接靠近按 F 对话。",
            Aliases: ["诗歌交流"]),
        new(
            "惊喜大礼",
            CommissionCategory.Dialogue,
            "蒙德城内向鲁道夫对话，再找玛乔丽挑选礼物后回报鲁道夫（NPC 在教堂/城内高台）",
            ["传送到蒙德城锚点并沿社区路径进入大教堂", "与鲁道夫对话选择去找玛乔丽", "到玛乔丽处对话选礼物后回报鲁道夫"],
            "NPC 在城内高台/教堂内，优先用社区城市路径；靠近后按 F 对话，不要攻击。",
            Aliases: ["与鲁道夫对话", "鲁道夫", "玛乔丽"]),
        new(
            "风的指引",
            CommissionCategory.ElementalPuzzle,
            "清理落叶堆或完成元素交互后向 NPC 汇报",
            ["前往目标点确认是否需要风/火/水元素清理", "清理完成后与 NPC 对话汇报"],
            "若当前队伍缺少风/火元素无法吹散落叶，可结合水元素或提示切人处理。",
            Aliases: ["吹散落叶", "清扫"]),
        new(
            "无人注意的宝箱",
            CommissionCategory.Combat,
            "靠近宝箱触发埋伏魔物并将其全部消灭",
            ["走到宝箱附近触发埋伏", "开自动战斗消灭全部伏兵"],
            "未走近宝箱前不会刷怪，必须先贴近目标点。"),
        new(
            "鸽子、鸭子、小孩子",
            CommissionCategory.Dialogue,
            "与提米对话、喂鸭子并回报",
            ["传送到蒙德城门桥头找提米对话", "前往桥下指定位置洒小麦喂鸭子", "撒完小麦追踪变为「与提米对话（高处约67m）」时直接调用 teleport_near_objective 走本地路径秒回桥面提米身边，切勿涉水游回"],
            "不要打死桥头鸽子或水里鸭子，以免触发额外分支。",
            Aliases: ["与提米对话", "喂鸭子"]),
        new(
            "吞金和蓄财",
            CommissionCategory.Dialogue,
            "与望舒客栈/璃月港 NPC 对话并按追踪推进多段跑腿",
            ["传送到最近传送点找 NPC 对话", "对话结束后立即重看左侧追踪目标并前往下一阶段"],
            "纯对话跑腿类，接近 NPC 时务必带 stop_on_f=true。",
            Aliases: ["大生意", "岩游记", "诸事顺遂", "这本小说…厉害吗？", "神明啊，我做的对吗", "全能美食队", "冒险家测验"])
    ];
}
