using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 单个每日委托在本地记忆库中沉淀的经验与避坑记录。
/// </summary>
public sealed class CommissionMemoryEntry
{
    /// <summary>
    /// 委托显示名（保留原始中文名便于人工查看与编辑）。
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 经实战验证的 LLM 任务类型（如 combat_high_ground、dialogue_npc 等）。
    /// </summary>
    public string? VerifiedTaskType { get; set; }

    /// <summary>
    /// 本机累计成功完成次数。
    /// </summary>
    public int SuccessCount { get; set; }

    /// <summary>
    /// 本机累计卡滞跳过次数。
    /// </summary>
    public int StuckCount { get; set; }

    /// <summary>
    /// 最近一次更新时间戳（UTC）。
    /// </summary>
    public DateTimeOffset LastUpdatedUtc { get; set; }

    /// <summary>
    /// 各子阶段实测有效的本地路径文件名列表（键为归一化阶段名或 "*"）。
    /// </summary>
    public Dictionary<string, List<string>> EffectivePathsByStage { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 各子阶段实测带偏/失败的本地路径文件名列表（键为归一化阶段名或 "*"），匹配时自动排除。
    /// </summary>
    public Dictionary<string, List<string>> BadPathsByStage { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 已沉淀的成功经验提示（最多 6 条，去重）。
    /// </summary>
    public List<string> SuccessTips { get; set; } = [];

    /// <summary>
    /// 已沉淀的避坑提示（最多 6 条，去重）。
    /// </summary>
    public List<string> PitfallTips { get; set; } = [];
}

/// <summary>
/// 智能任务本地经验记忆库文档根（落盘于 User\SmartTask\memory.json）。
/// </summary>
public sealed class SmartAgentMemoryDocument
{
    /// <summary>
    /// 结构版本号。
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// 跨委托通用的提瓦特高频避坑常识（可自动扩充，也支持用户手动编辑）。
    /// </summary>
    public List<string> GlobalLessons { get; set; } = [];

    /// <summary>
    /// 按归一化委托名索引的经验记录字典。
    /// </summary>
    public Dictionary<string, CommissionMemoryEntry> Commissions { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 智能每日委托本地经验记忆库：
/// 将成功路径、避坑路径、已验证任务类型与实战经验持久化在 <c>User\SmartTask\memory.json</c>，
/// 使 Agent 每天累积经验，不再每次运行都从零踩坑。
/// </summary>
public static class SmartAgentMemoryStore
{
    private const string MemoryFileName = "memory.json";
    private const int MaxEffectivePathsPerStage = 4;
    private const int MaxBadPathsPerStage = 8;
    private const int MaxTipsPerList = 6;
    private const int MaxGlobalLessons = 12;

    private static readonly object FileLock = new();
    private static readonly string[] SeedGlobalLessons =
    [
        "蒙德大教堂室内没有二楼：追踪显示「高处 8~10m」时，目标通常在教堂外的城内广场，先从大门离开教堂。",
        "海崖/烽火台高台残余怪（combat_high_ground）请传 elevated_target=true 原地放脱手技能，严禁在崖边盲冲下海。",
        "限时跑酷类委托先调 teleport_near_objective 检查本地路径；到达起点 0m 仍未触发时结合坐标差判断机关类型再操作。"
    ];

    private static SmartAgentMemoryDocument? _defaultCache;
    private static bool _defaultCorrupted;

    /// <summary>
    /// 默认存储目录（<c>User\SmartTask</c>）。
    /// </summary>
    public static string DefaultDirectory => Global.Absolute(@"User\SmartTask");

    /// <summary>
    /// 加载本地经验记忆文档的深拷贝快照（默认目录命中进程内缓存且同步记录损坏保护标记；自定义目录直读不污染缓存）。
    /// </summary>
    public static SmartAgentMemoryDocument Load(string? directory = null)
    {
        lock (FileLock)
        {
            var (doc, _) = LoadSnapshotUnderLock(directory);
            return CloneDocument(doc);
        }
    }

    /// <summary>
    /// 清空指定目录（或默认目录）的本地经验记忆文件并重置缓存。
    /// </summary>
    public static void Clear(string? directory = null)
    {
        lock (FileLock)
        {
            var dir = ResolveDirectory(directory);
            var filePath = Path.Combine(dir, MemoryFileName);
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                SceneBaseMap.Logger?.LogWarning(ex, "智能记忆库：删除文件失败 {Path}", filePath);
            }

            if (string.IsNullOrWhiteSpace(directory))
            {
                _defaultCache = CreateSeedDocument();
                _defaultCorrupted = false;
            }
        }
    }

    /// <summary>
    /// 记录某委托在某子阶段实测有效的本地路径脚本（零 LLM 成本）。
    /// </summary>
    public static void RecordEffectivePath(
        string? commissionName,
        string? stageText,
        string? pathFileName,
        string? taskType = null,
        string? directory = null)
    {
        var key = SmartSkillSession.NormalizeCommissionName(commissionName);
        var fileName = NormalizePathFileName(pathFileName);
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(fileName))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            var entry = GetOrCreateEntry(doc, key, commissionName!);
            var stageKey = NormalizeStageKey(stageText);
            AddUniqueCapped(GetOrCreateList(entry.EffectivePathsByStage, stageKey), fileName, MaxEffectivePathsPerStage);

            // 曾误记为坏路径但此次验证成功时，从同阶段坏路径中移出
            if (entry.BadPathsByStage.TryGetValue(stageKey, out var badList))
            {
                badList.RemoveAll(p => string.Equals(p, fileName, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(taskType))
            {
                entry.VerifiedTaskType = taskType.Trim().ToLowerInvariant();
            }

            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// 记录某委托在某子阶段带偏/失败的本地路径脚本及避坑说明，下次路径匹配将自动排除。
    /// </summary>
    public static void RecordBadPath(
        string? commissionName,
        string? stageText,
        string? pathFileName,
        string? pitfallTip = null,
        string? directory = null)
    {
        var key = SmartSkillSession.NormalizeCommissionName(commissionName);
        var fileName = NormalizePathFileName(pathFileName);
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(fileName))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            var entry = GetOrCreateEntry(doc, key, commissionName!);
            var stageKey = NormalizeStageKey(stageText);
            AddUniqueCapped(GetOrCreateList(entry.BadPathsByStage, stageKey), fileName, MaxBadPathsPerStage);

            // 曾记为有效路径但此次验证带偏时，对称移出同阶段有效路径，避免同时出现有效与避坑记录
            if (entry.EffectivePathsByStage.TryGetValue(stageKey, out var effectiveList))
            {
                effectiveList.RemoveAll(p => string.Equals(p, fileName, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(pitfallTip))
            {
                AddUniqueCapped(entry.PitfallTips, pitfallTip.Trim(), MaxTipsPerList);
            }

            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// 记录单委托完成或卡滞的结果统计、已验证任务类型及精炼经验提示。
    /// </summary>
    public static void RecordCommissionOutcome(
        string? commissionName,
        bool succeeded,
        string? verifiedTaskType = null,
        string? tip = null,
        string? directory = null)
    {
        var key = SmartSkillSession.NormalizeCommissionName(commissionName);
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            var entry = GetOrCreateEntry(doc, key, commissionName!);
            if (succeeded)
            {
                entry.SuccessCount++;
                if (!string.IsNullOrWhiteSpace(verifiedTaskType))
                {
                    entry.VerifiedTaskType = verifiedTaskType.Trim().ToLowerInvariant();
                }

                if (!string.IsNullOrWhiteSpace(tip))
                {
                    AddUniqueCapped(entry.SuccessTips, tip.Trim(), MaxTipsPerList);
                }
            }
            else
            {
                entry.StuckCount++;
                if (!string.IsNullOrWhiteSpace(tip))
                {
                    AddUniqueCapped(entry.PitfallTips, tip.Trim(), MaxTipsPerList);
                }
            }

            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// 仅补充 LLM 反思提炼的经验提示与任务类型，不递增成功/卡滞战绩计数（避免与 <see cref="RecordCommissionOutcome"/> 重复计数）。
    /// </summary>
    public static void RecordReflectionTip(
        string? commissionName,
        bool succeeded,
        string? verifiedTaskType = null,
        string? tip = null,
        string? directory = null)
    {
        var key = SmartSkillSession.NormalizeCommissionName(commissionName);
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            var entry = GetOrCreateEntry(doc, key, commissionName!);
            if (succeeded && !string.IsNullOrWhiteSpace(verifiedTaskType))
            {
                entry.VerifiedTaskType = verifiedTaskType.Trim().ToLowerInvariant();
            }

            if (!string.IsNullOrWhiteSpace(tip))
            {
                AddUniqueCapped(succeeded ? entry.SuccessTips : entry.PitfallTips, tip.Trim(), MaxTipsPerList);
            }

            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// 获取指定委托与当前阶段的历史避坑路径文件名集合（合并当前阶段键与 "*" 通配键）。
    /// </summary>
    public static HashSet<string> GetBadPathsForStage(
        string? commissionName,
        string? stageText,
        string? directory = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var key = SmartSkillSession.NormalizeCommissionName(commissionName);
        if (string.IsNullOrEmpty(key))
        {
            return result;
        }

        lock (FileLock)
        {
            var (doc, _) = LoadSnapshotUnderLock(directory);
            if (!doc.Commissions.TryGetValue(key, out var entry))
            {
                return result;
            }

            CollectBadPathsUnderLock(entry, stageText, result);
            return result;
        }
    }

    /// <summary>
    /// 为 LLM 提示词生成精简的本地历史经验记忆块（严格控制在 <paramref name="maxChars"/> 字符以内）。
    /// </summary>
    public static string FormatForPrompt(
        string? commissionName,
        string? stageText,
        string? directory = null,
        int maxChars = 600)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【本地历史经验记忆】");

        lock (FileLock)
        {
            var (doc, _) = LoadSnapshotUnderLock(directory);
            var key = SmartSkillSession.NormalizeCommissionName(commissionName);
            CommissionMemoryEntry? entry = null;
            if (!string.IsNullOrEmpty(key))
            {
                doc.Commissions.TryGetValue(key, out entry);
            }

            if (entry != null)
            {
                sb.Append($"- 「{entry.DisplayName}」历史战绩：成功 {entry.SuccessCount} 次，卡滞 {entry.StuckCount} 次");
                if (!string.IsNullOrWhiteSpace(entry.VerifiedTaskType))
                {
                    sb.Append($"；已验证类型={entry.VerifiedTaskType}");
                }

                sb.AppendLine();

                var stageKey = NormalizeStageKey(stageText);
                if (entry.EffectivePathsByStage.TryGetValue(stageKey, out var goodPaths) && goodPaths.Count > 0)
                {
                    sb.AppendLine($"- 当前阶段有效路径：{string.Join("、", goodPaths)}");
                }

                var badPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectBadPathsUnderLock(entry, stageText, badPaths);
                if (badPaths.Count > 0)
                {
                    sb.AppendLine($"- 避坑路径（已自动排除）：{string.Join("、", badPaths)}");
                }

                foreach (var tip in entry.SuccessTips.TakeLast(3))
                {
                    sb.AppendLine($"- 成功经验：{tip}");
                }

                foreach (var pitfall in entry.PitfallTips.TakeLast(3))
                {
                    sb.AppendLine($"- 踩坑警告：{pitfall}");
                }
            }

            if (doc.GlobalLessons.Count > 0)
            {
                foreach (var lesson in doc.GlobalLessons.TakeLast(3))
                {
                    sb.AppendLine($"- 通用常识：{lesson}");
                }
            }
        }

        var text = sb.ToString();
        if (text.Length > maxChars && maxChars > 20)
        {
            return text[..(maxChars - 1)] + "…\n";
        }

        return text;
    }

    /// <summary>
    /// 添加一条跨委托通用避坑常识（去重并受数量上限保护）。
    /// </summary>
    public static void AddGlobalLesson(string lesson, string? directory = null)
    {
        if (string.IsNullOrWhiteSpace(lesson))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            AddUniqueCapped(doc.GlobalLessons, lesson.Trim(), MaxGlobalLessons);
        });
    }

    private static (SmartAgentMemoryDocument Doc, bool Corrupted) LoadSnapshotUnderLock(string? directory)
    {
        var isDefault = string.IsNullOrWhiteSpace(directory);
        if (isDefault && _defaultCache != null)
        {
            return (_defaultCache, _defaultCorrupted);
        }

        var (doc, corrupted) = LoadFromDiskInternal(directory);
        if (isDefault)
        {
            _defaultCache = doc;
            _defaultCorrupted = corrupted;
        }

        return (doc, corrupted);
    }

    private static void CollectBadPathsUnderLock(CommissionMemoryEntry entry, string? stageText, HashSet<string> result)
    {
        var stageKey = NormalizeStageKey(stageText);
        if (entry.BadPathsByStage.TryGetValue(stageKey, out var stageBad))
        {
            foreach (var p in stageBad)
            {
                result.Add(p);
            }
        }

        if (!string.Equals(stageKey, "*", StringComparison.Ordinal)
            && entry.BadPathsByStage.TryGetValue("*", out var wildcardBad))
        {
            foreach (var p in wildcardBad)
            {
                result.Add(p);
            }
        }
    }

    private static SmartAgentMemoryDocument CloneDocument(SmartAgentMemoryDocument source)
    {
        var cloned = new SmartAgentMemoryDocument
        {
            SchemaVersion = source.SchemaVersion,
            GlobalLessons = [.. source.GlobalLessons],
            Commissions = new Dictionary<string, CommissionMemoryEntry>(StringComparer.Ordinal)
        };

        foreach (var (key, entry) in source.Commissions)
        {
            var entryClone = new CommissionMemoryEntry
            {
                DisplayName = entry.DisplayName,
                VerifiedTaskType = entry.VerifiedTaskType,
                SuccessCount = entry.SuccessCount,
                StuckCount = entry.StuckCount,
                LastUpdatedUtc = entry.LastUpdatedUtc,
                EffectivePathsByStage = new Dictionary<string, List<string>>(StringComparer.Ordinal),
                BadPathsByStage = new Dictionary<string, List<string>>(StringComparer.Ordinal),
                SuccessTips = [.. entry.SuccessTips],
                PitfallTips = [.. entry.PitfallTips]
            };

            foreach (var (stage, list) in entry.EffectivePathsByStage)
            {
                entryClone.EffectivePathsByStage[stage] = [.. list];
            }

            foreach (var (stage, list) in entry.BadPathsByStage)
            {
                entryClone.BadPathsByStage[stage] = [.. list];
            }

            cloned.Commissions[key] = entryClone;
        }

        return cloned;
    }

    private static void UpdateDocument(string? directory, Action<SmartAgentMemoryDocument> mutate)
    {
        lock (FileLock)
        {
            var (doc, corrupted) = LoadSnapshotUnderLock(directory);
            if (corrupted)
            {
                // 磁盘上的记忆文件已损坏时，绝不静默覆盖，防止抹掉用户手工维护的历史数据
                return;
            }

            mutate(doc);
            SaveToDiskInternal(directory, doc);
        }
    }

    private static (SmartAgentMemoryDocument Doc, bool Corrupted) LoadFromDiskInternal(string? directory)
    {
        var dir = ResolveDirectory(directory);
        var filePath = Path.Combine(dir, MemoryFileName);
        if (!File.Exists(filePath))
        {
            return (CreateSeedDocument(), false);
        }

        try
        {
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            var parsed = JsonConvert.DeserializeObject<SmartAgentMemoryDocument>(json);
            if (parsed == null)
            {
                SceneBaseMap.Logger?.LogWarning("智能记忆库：文件反序列化为空，已跳过覆盖：{Path}", filePath);
                return (CreateSeedDocument(), true);
            }

            parsed.GlobalLessons ??= [];
            parsed.Commissions ??= new Dictionary<string, CommissionMemoryEntry>(StringComparer.Ordinal);
            return (parsed, false);
        }
        catch (Exception ex)
        {
            SceneBaseMap.Logger?.LogWarning(ex, "智能记忆库：文件损坏无法解析，已保护原文件不予覆盖：{Path}", filePath);
            return (CreateSeedDocument(), true);
        }
    }

    private static void SaveToDiskInternal(string? directory, SmartAgentMemoryDocument doc)
    {
        var dir = ResolveDirectory(directory);
        var filePath = Path.Combine(dir, MemoryFileName);
        var tmpPath = filePath + ".tmp";
        try
        {
            Directory.CreateDirectory(dir);
            var json = JsonConvert.SerializeObject(doc, Formatting.Indented);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            SceneBaseMap.Logger?.LogWarning(ex, "智能记忆库：原子写入失败 {Path}", filePath);
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // 清理临时文件失败忽略
            }
        }
    }

    private static SmartAgentMemoryDocument CreateSeedDocument() => new()
    {
        SchemaVersion = 1,
        GlobalLessons = [.. SeedGlobalLessons],
        Commissions = new Dictionary<string, CommissionMemoryEntry>(StringComparer.Ordinal)
    };

    private static CommissionMemoryEntry GetOrCreateEntry(SmartAgentMemoryDocument doc, string key, string displayName)
    {
        if (!doc.Commissions.TryGetValue(key, out var entry))
        {
            entry = new CommissionMemoryEntry
            {
                DisplayName = displayName.Trim(),
                EffectivePathsByStage = new Dictionary<string, List<string>>(StringComparer.Ordinal),
                BadPathsByStage = new Dictionary<string, List<string>>(StringComparer.Ordinal),
                SuccessTips = [],
                PitfallTips = []
            };
            doc.Commissions[key] = entry;
        }
        else
        {
            entry.EffectivePathsByStage ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            entry.BadPathsByStage ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
            entry.SuccessTips ??= [];
            entry.PitfallTips ??= [];
        }

        return entry;
    }

    private static List<string> GetOrCreateList(Dictionary<string, List<string>> dict, string key)
    {
        if (!dict.TryGetValue(key, out var list))
        {
            list = [];
            dict[key] = list;
        }

        return list;
    }

    private static void AddUniqueCapped(List<string> list, string value, int maxCount)
    {
        list.RemoveAll(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));
        list.Add(value);
        if (list.Count > maxCount)
        {
            list.RemoveRange(0, list.Count - maxCount);
        }
    }

    private static string NormalizeStageKey(string? stageText)
    {
        var core = SmartAgentLoop.NormalizeTrackerObjective(stageText);
        var norm = SmartSkillSession.NormalizeCommissionName(core);
        return string.IsNullOrEmpty(norm) ? "*" : norm;
    }

    private static string NormalizePathFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return Path.GetFileName(path.Trim());
    }

    private static string ResolveDirectory(string? directory)
        => string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory.Trim();
}
