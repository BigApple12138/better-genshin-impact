using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.AutoWonderland;

/// <summary>
/// 单个奇域活动在本地记忆库中沉淀的游玩记录与避坑黑名单。
/// </summary>
public sealed class WonderlandActivityMemory
{
    /// <summary>
    /// 活动显示标题。
    /// </summary>
    public string DisplayTitle { get; set; } = string.Empty;

    /// <summary>
    /// 已成功游玩过且核验涨进度的奇域名称（用于「游玩 N 个不同活动奇域」去重）。
    /// </summary>
    public List<string> PlayedStages { get; set; } = [];

    /// <summary>
    /// 已验证「单人创建房间」可稳涨进度的奇域名称列表。
    /// </summary>
    public List<string> VerifiedSoloRoomStages { get; set; } = [];

    /// <summary>
    /// 已验证「单人游玩」可稳涨进度的奇域名称列表。
    /// </summary>
    public List<string> VerifiedSoloStages { get; set; } = [];

    /// <summary>
    /// 各奇域累计失败次数（键为归一化名称）。
    /// </summary>
    public Dictionary<string, int> FailureCounts { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 已自动拉黑的奇域名称（如必须多人、挂机退出不涨进度等）。
    /// </summary>
    public List<string> BlockedStages { get; set; } = [];

    /// <summary>
    /// 最近一次更新时间戳（UTC）。
    /// </summary>
    public DateTimeOffset LastUpdatedUtc { get; set; }
}

/// <summary>
/// 智能奇域本地记忆文档根（落盘于 <c>User\SmartTask\wonderland_memory.json</c>）。
/// </summary>
public sealed class WonderlandMemoryDocument
{
    /// <summary>
    /// 结构版本号。
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// 按归一化活动名索引的奇域记忆记录。
    /// </summary>
    public Dictionary<string, WonderlandActivityMemory> Activities { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// 智能奇域本地避坑记忆库：线程安全、损坏文件绝不覆写、返回防御性深拷贝、原子落盘。
/// 与智能委托共享 <c>User\SmartTask</c> 目录，统一受 <c>SmartTaskMemoryStorageAreaProvider</c> 管理。
/// </summary>
public static class WonderlandMemoryStore
{
    private const string MemoryFileName = "wonderland_memory.json";
    private const int FailureBlockThreshold = 2;
    private const int MaxStagesPerList = 64;

    private static readonly object FileLock = new();
    private static WonderlandMemoryDocument? _defaultCache;
    private static bool _defaultCorrupted;

    /// <summary>
    /// 默认存储目录（<c>User\SmartTask</c>）。
    /// </summary>
    public static string DefaultDirectory => Global.Absolute(@"User\SmartTask");

    /// <summary>
    /// 加载奇域记忆文档的深拷贝快照（默认目录命中缓存并同步维护损坏保护标记）。
    /// </summary>
    public static WonderlandMemoryDocument Load(string? directory = null)
    {
        lock (FileLock)
        {
            var (doc, _) = LoadSnapshotUnderLock(directory);
            return CloneDocument(doc);
        }
    }

    /// <summary>
    /// 获取指定活动的深拷贝记忆快照；尚无记录时返回 null。
    /// </summary>
    public static WonderlandActivityMemory? GetActivity(string? activityTitle, string? directory = null)
    {
        var key = NormalizeActivityKey(activityTitle);
        if (string.IsNullOrEmpty(key))
        {
            return null;
        }

        lock (FileLock)
        {
            var (doc, _) = LoadSnapshotUnderLock(directory);
            return doc.Activities.TryGetValue(key, out var entry) ? CloneActivity(entry) : null;
        }
    }

    /// <summary>
    /// 记录某奇域挑战成功并确实推进了活动进度（自动将其移出失败计数与黑名单）。
    /// </summary>
    public static void RecordStageSuccess(string? activityTitle, string? stageName, bool viaRoom, string? directory = null)
    {
        var activityKey = NormalizeActivityKey(activityTitle);
        var cleanStage = stageName?.Trim();
        var stageKey = WonderlandEventParser.NormalizeName(cleanStage);
        if (string.IsNullOrEmpty(activityKey) || string.IsNullOrEmpty(stageKey))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            var entry = GetOrCreateActivity(doc, activityKey, activityTitle ?? "默认奇域活动");
            AddUniqueCapped(entry.PlayedStages, cleanStage!, MaxStagesPerList);
            AddUniqueCapped(viaRoom ? entry.VerifiedSoloRoomStages : entry.VerifiedSoloStages, cleanStage!, MaxStagesPerList);
            entry.FailureCounts.Remove(stageKey);
            entry.BlockedStages.RemoveAll(s => string.Equals(WonderlandEventParser.NormalizeName(s), stageKey, StringComparison.Ordinal));
            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    /// <summary>
    /// 记录某奇域挑战失败或未涨进度；立即拉黑或累计失败达到阈值时自动写入黑名单。
    /// </summary>
    public static void RecordStageFailure(
        string? activityTitle,
        string? stageName,
        bool immediateBlock = false,
        string? directory = null)
    {
        var activityKey = NormalizeActivityKey(activityTitle);
        var cleanStage = stageName?.Trim();
        var stageKey = WonderlandEventParser.NormalizeName(cleanStage);
        if (string.IsNullOrEmpty(activityKey) || string.IsNullOrEmpty(stageKey))
        {
            return;
        }

        UpdateDocument(directory, doc =>
        {
            var entry = GetOrCreateActivity(doc, activityKey, activityTitle ?? "默认奇域活动");
            entry.FailureCounts.TryGetValue(stageKey, out var count);
            count++;
            entry.FailureCounts[stageKey] = count;

            if (immediateBlock || count >= FailureBlockThreshold)
            {
                AddUniqueCapped(entry.BlockedStages, cleanStage!, MaxStagesPerList);
                entry.VerifiedSoloRoomStages.RemoveAll(s => string.Equals(WonderlandEventParser.NormalizeName(s), stageKey, StringComparison.Ordinal));
                entry.VerifiedSoloStages.RemoveAll(s => string.Equals(WonderlandEventParser.NormalizeName(s), stageKey, StringComparison.Ordinal));
            }

            entry.LastUpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    private static void UpdateDocument(string? directory, Action<WonderlandMemoryDocument> mutate)
    {
        lock (FileLock)
        {
            var (doc, corrupted) = LoadSnapshotUnderLock(directory);
            if (corrupted)
            {
                // 磁盘上的记忆文件已损坏时，绝不静默覆盖
                return;
            }

            mutate(doc);
            SaveToDiskInternal(directory, doc);
        }
    }

    private static (WonderlandMemoryDocument Doc, bool Corrupted) LoadSnapshotUnderLock(string? directory)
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

    private static (WonderlandMemoryDocument Doc, bool Corrupted) LoadFromDiskInternal(string? directory)
    {
        var filePath = Path.Combine(ResolveDirectory(directory), MemoryFileName);
        if (!File.Exists(filePath))
        {
            return (new WonderlandMemoryDocument(), false);
        }

        try
        {
            var json = File.ReadAllText(filePath, Encoding.UTF8);
            var parsed = JsonConvert.DeserializeObject<WonderlandMemoryDocument>(json);
            if (parsed == null)
            {
                SceneBaseMap.Logger?.LogWarning("智能奇域记忆库：文件反序列化为空，已跳过覆盖：{Path}", filePath);
                return (new WonderlandMemoryDocument(), true);
            }

            parsed.Activities ??= new Dictionary<string, WonderlandActivityMemory>(StringComparer.Ordinal);
            return (parsed, false);
        }
        catch (Exception ex)
        {
            SceneBaseMap.Logger?.LogWarning(ex, "智能奇域记忆库：文件损坏无法解析，已保护原文件不予覆盖：{Path}", filePath);
            return (new WonderlandMemoryDocument(), true);
        }
    }

    private static void SaveToDiskInternal(string? directory, WonderlandMemoryDocument doc)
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
            SceneBaseMap.Logger?.LogWarning(ex, "智能奇域记忆库：原子写入失败 {Path}", filePath);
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

    private static WonderlandMemoryDocument CloneDocument(WonderlandMemoryDocument source)
    {
        var cloned = new WonderlandMemoryDocument
        {
            SchemaVersion = source.SchemaVersion,
            Activities = new Dictionary<string, WonderlandActivityMemory>(StringComparer.Ordinal)
        };

        foreach (var (k, v) in source.Activities)
        {
            cloned.Activities[k] = CloneActivity(v);
        }

        return cloned;
    }

    private static WonderlandActivityMemory CloneActivity(WonderlandActivityMemory source) => new()
    {
        DisplayTitle = source.DisplayTitle,
        PlayedStages = [.. source.PlayedStages],
        VerifiedSoloRoomStages = [.. source.VerifiedSoloRoomStages],
        VerifiedSoloStages = [.. source.VerifiedSoloStages],
        FailureCounts = new Dictionary<string, int>(source.FailureCounts, StringComparer.Ordinal),
        BlockedStages = [.. source.BlockedStages],
        LastUpdatedUtc = source.LastUpdatedUtc
    };

    private static WonderlandActivityMemory GetOrCreateActivity(WonderlandMemoryDocument doc, string key, string displayTitle)
    {
        if (!doc.Activities.TryGetValue(key, out var entry))
        {
            entry = new WonderlandActivityMemory
            {
                DisplayTitle = displayTitle.Trim()
            };
            doc.Activities[key] = entry;
        }
        else
        {
            entry.PlayedStages ??= [];
            entry.VerifiedSoloRoomStages ??= [];
            entry.VerifiedSoloStages ??= [];
            entry.FailureCounts ??= new Dictionary<string, int>(StringComparer.Ordinal);
            entry.BlockedStages ??= [];
        }

        return entry;
    }

    private static void AddUniqueCapped(List<string> list, string value, int maxCount)
    {
        var norm = WonderlandEventParser.NormalizeName(value);
        list.RemoveAll(item => string.Equals(WonderlandEventParser.NormalizeName(item), norm, StringComparison.Ordinal));
        list.Add(value);
        if (list.Count > maxCount)
        {
            list.RemoveRange(0, list.Count - maxCount);
        }
    }

    private static string NormalizeActivityKey(string? activityTitle)
    {
        var norm = WonderlandEventParser.NormalizeName(activityTitle);
        return string.IsNullOrEmpty(norm) ? "default" : norm;
    }

    private static string ResolveDirectory(string? directory)
        => string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory.Trim();
}
