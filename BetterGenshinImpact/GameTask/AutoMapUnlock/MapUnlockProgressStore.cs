using System;
using System.Collections.Generic;
using System.IO;
using BetterGenshinImpact.Core.Config;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 自动开图已解锁点位本地持久化存储：记录已成功解锁/跳过确认的神像与锚点 ID，
/// 支持断点续开并避免每次重启重复跑已点亮的点位。
/// </summary>
public static class MapUnlockProgressStore
{
    private static readonly object FileLock = new();

    /// <summary>
    /// 默认存储目录（位于 User\AutoMapUnlock）。
    /// </summary>
    public static string DefaultDirectory => Global.Absolute(@"User\AutoMapUnlock");

    /// <summary>
    /// 持久化进度文件模型。
    /// </summary>
    private sealed class ProgressDocument
    {
        public HashSet<string> UnlockedIds { get; set; } = new(StringComparer.Ordinal);
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    }

    /// <summary>
    /// 读取已记录解锁的点位 ID 集合（文件缺失或损坏时安全返回空集合）。
    /// </summary>
    public static HashSet<string> LoadUnlockedIds(string? directory = null, ILogger? logger = null)
    {
        TryLoadUnlockedIds(directory, out var ids, logger);
        return ids;
    }

    /// <summary>
    /// 尝试读取进度文件；区分“文件不存在（返回 true + 空集合）”与“读取/解析失败（返回 false）”，
    /// 防止写入路径把瞬时读失败误判为空集合并覆盖掉历史全部进度。
    /// </summary>
    public static bool TryLoadUnlockedIds(string? directory, out HashSet<string> ids, ILogger? logger = null)
    {
        var filePath = GetFilePath(directory);
        lock (FileLock)
        {
            if (!File.Exists(filePath))
            {
                ids = new HashSet<string>(StringComparer.Ordinal);
                return true;
            }

            try
            {
                var json = File.ReadAllText(filePath);
                var doc = JsonConvert.DeserializeObject<ProgressDocument>(json);
                if (doc == null)
                {
                    ids = new HashSet<string>(StringComparer.Ordinal);
                    return false;
                }

                ids = doc.UnlockedIds != null
                    ? new HashSet<string>(doc.UnlockedIds, StringComparer.Ordinal)
                    : new HashSet<string>(StringComparer.Ordinal);
                return true;
            }
            catch (Exception e)
            {
                logger?.LogWarning(e, "自动开图：读取进度文件失败（{Path}），已中止覆盖以保护历史记录", filePath);
                ids = new HashSet<string>(StringComparer.Ordinal);
                return false;
            }
        }
    }

    /// <summary>
    /// 将指定点位 ID 记为已解锁并原子写盘；若读取现有进度失败则放弃写回以保护历史数据。
    /// </summary>
    /// <returns>成功落盘或已存在返回 true；因读取/写入失败中止返回 false。</returns>
    public static bool MarkUnlocked(string pointId, string? directory = null, ILogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(pointId))
        {
            return false;
        }

        var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
        var filePath = GetFilePath(dir);
        lock (FileLock)
        {
            if (!TryLoadUnlockedIds(dir, out var ids, logger))
            {
                return false;
            }

            if (!ids.Add(pointId.Trim()))
            {
                return true;
            }

            Directory.CreateDirectory(dir);
            var doc = new ProgressDocument
            {
                UnlockedIds = ids,
                UpdatedAt = DateTimeOffset.Now
            };
            var json = JsonConvert.SerializeObject(doc, Formatting.Indented);
            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, filePath, overwrite: true);
                return true;
            }
            catch (Exception e)
            {
                logger?.LogWarning(e, "自动开图：保存进度文件失败（{Path}）", filePath);
                return false;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// 清空已解锁记录文件（用于重新开图或切换账号）。
    /// </summary>
    public static void Clear(string? directory = null)
    {
        var filePath = GetFilePath(directory);
        lock (FileLock)
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
    }

    private static string GetFilePath(string? directory)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory;
        return Path.Combine(dir, "progress.json");
    }
}
