using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.GameTask.AutoCrystalFly;

/// <summary>
/// 自动采晶蝶路线发现、稳定性优先排序与库存门控纯逻辑规划器。
/// </summary>
public static class CrystalFlyRoutePlanner
{
    /// <summary>
    /// 背包库存检测目标物品名。
    /// </summary>
    public const string CrystalCoreItemName = "晶核";

    /// <summary>
    /// 默认晶蝶专用路线目录。
    /// </summary>
    public static string DefaultRouteDirectory =>
        Global.Absolute(Path.Combine("User", "AutoPathing", "CrystalFly"));

    /// <summary>
    /// 默认地图追踪路线根目录。
    /// </summary>
    public static string DefaultAutoPathingRoot =>
        Global.Absolute(Path.Combine("User", "AutoPathing"));

    /// <summary>
    /// 明确水下不惊飞晶蝶路线关键词（最高优先级 120 分，优先于枫丹陆地路线）。
    /// </summary>
    private static readonly string[] StrictUnderwaterKeywords =
    [
        "水下", "海底", "水底", "塔拉塔"
    ];

    /// <summary>
    /// 枫丹常规区域晶蝶路线关键词（次高优先级 100 分）。
    /// </summary>
    private static readonly string[] FontaineKeywords =
    [
        "枫丹", "苍晶", "白露", "海露"
    ];

    /// <summary>
    /// 洞穴/封闭区域晶蝶路线关键词（40 分，低于明确水下 120 分与枫丹常规 100 分）。
    /// </summary>
    private static readonly string[] CaveKeywords =
    [
        "洞", "矿洞", "层岩", "须弥"
    ];

    /// <summary>
    /// 常规已解锁经典大区关键词（20 分，低于洞穴 40 分，高于新区域如纳塔/挪德卡莱 0 分）。
    /// </summary>
    private static readonly string[] ClassicLandKeywords =
    [
        "蒙德", "璃月", "稻妻"
    ];

    /// <summary>
    /// 用于从路线名或路径中提取大区名的已知关键词（按长词优先排列，避免子串误命中）。
    /// </summary>
    private static readonly string[] KnownRegionKeywords =
    [
        "层岩巨渊", "旧日之海", "挪德卡莱", "渊下宫",
        "蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔"
    ];

    /// <summary>
    /// 匹配 `TpTask.SwitchArea` 抛出的区域切换失败消息。
    /// </summary>
    private static readonly Regex FailedSwitchRegionRegex =
        new(@"切换区域\[([^\[\]]+)\]失败", RegexOptions.Compiled);

    /// <summary>
    /// 在通用 AutoPathing 目录中识别晶蝶/晶核路线的关键词。
    /// </summary>
    private static readonly string[] RouteNameKeywords =
    [
        "晶蝶", "晶核", "CrystalFly"
    ];

    /// <summary>
    /// 判断是否已达到安全库存并应跳过本次采集（OCR 识别失败值 -2 或 null 均不跳过，避免漏采）。
    /// </summary>
    /// <param name="checkInventory">是否启用库存门控。</param>
    /// <param name="targetCount">安全下限数量；非正数表示每次强制采集。</param>
    /// <param name="observedCount">背包识别到的晶核数量。</param>
    /// <returns>应跳过本次采集返回 true。</returns>
    public static bool ShouldSkipForSufficientStock(bool checkInventory, int targetCount, int? observedCount)
    {
        if (!checkInventory || targetCount <= 0)
        {
            return false;
        }

        return observedCount is >= 0 && observedCount.Value >= targetCount;
    }

    /// <summary>
    /// 发现并按稳定性优先排序待执行的晶蝶路线 JSON 列表。
    /// </summary>
    /// <param name="customDirectory">可选自定义目录；指定且存在时优先只扫该目录。</param>
    /// <param name="autoPathingRoot">可选 AutoPathing 根目录；为空时使用默认目录。</param>
    /// <param name="preferUnderwater">是否优先排布枫丹水下不惊飞路线。</param>
    /// <param name="maxRoutes">最多返回的路线条数。</param>
    /// <returns>去重并排序后的路线文件完整路径列表。</returns>
    public static IReadOnlyList<string> DiscoverRoutes(
        string? customDirectory,
        string? autoPathingRoot,
        bool preferUnderwater,
        int maxRoutes)
    {
        var limit = Math.Max(1, maxRoutes);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(customDirectory))
        {
            CollectJsonFiles(customDirectory, includeAll: true, found);
        }
        else
        {
            // 优先扫描专用目录 User\AutoPathing\CrystalFly
            CollectJsonFiles(DefaultRouteDirectory, includeAll: true, found);

            // 若专用目录不足或为空，补充扫描 AutoPathing 下非 Commissions 的晶蝶/晶核路线
            var root = string.IsNullOrWhiteSpace(autoPathingRoot) ? DefaultAutoPathingRoot : autoPathingRoot;
            CollectJsonFiles(root, includeAll: false, found);
        }

        return found
            .OrderByDescending(path => ScoreRoute(path, preferUnderwater))
            .ThenBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToArray();
    }

    /// <summary>
    /// 为候选路线计算稳定性优先级分数（明确水下 120 &gt; 枫丹区域 100 &gt; 洞穴/须弥 40 &gt; 经典大区 20 &gt; 其余/新区域 0）。
    /// </summary>
    /// <param name="filePath">路线完整路径。</param>
    /// <param name="preferUnderwater">是否开启水下路线优先。</param>
    /// <returns>优先级分数。</returns>
    public static int ScoreRoute(string filePath, bool preferUnderwater)
    {
        if (!preferUnderwater || string.IsNullOrWhiteSpace(filePath))
        {
            return 0;
        }

        if (StrictUnderwaterKeywords.Any(k => filePath.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return 120;
        }

        if (FontaineKeywords.Any(k => filePath.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return 100;
        }

        if (CaveKeywords.Any(k => filePath.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return 40;
        }

        if (ClassicLandKeywords.Any(k => filePath.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return 20;
        }

        return 0;
    }

    /// <summary>
    /// 从路线文件路径或文件名中识别所属大区名（长词优先，未识别返回 null）。
    /// </summary>
    /// <param name="filePath">路线文件路径或文件名。</param>
    /// <returns>匹配到的区域名；无法识别时返回 null。</returns>
    public static string? TryExtractRegion(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return null;
        }

        var fileName = Path.GetFileName(filePath);
        foreach (var region in KnownRegionKeywords)
        {
            if (fileName.Contains(region, StringComparison.OrdinalIgnoreCase))
            {
                return region;
            }
        }

        foreach (var region in KnownRegionKeywords)
        {
            if (filePath.Contains(region, StringComparison.OrdinalIgnoreCase))
            {
                return region;
            }
        }

        return null;
    }

    /// <summary>
    /// 从错误消息或异常链中提取 `切换区域[区域名]失败` 的区域名；非区域切换失败返回 null。
    /// </summary>
    /// <param name="errorMessage">路线执行返回的可读错误信息。</param>
    /// <param name="exception">可选的异常对象，会遍历其完整 InnerException 链。</param>
    /// <returns>切换失败的区域名；未命中时返回 null。</returns>
    public static string? TryExtractFailedSwitchRegion(string? errorMessage, Exception? exception = null)
    {
        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            var match = FailedSwitchRegionRegex.Match(errorMessage);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim();
            }
        }

        for (var current = exception; current != null; current = current.InnerException)
        {
            if (string.IsNullOrWhiteSpace(current.Message))
            {
                continue;
            }

            var match = FailedSwitchRegionRegex.Match(current.Message);
            if (match.Success)
            {
                return match.Groups[1].Value.Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// 按层级包含语义检查路线是否命中本轮已失败区域集合（例如失败区域「璃月」同时命中「晶蝶-璃月-层岩巨渊.json」）。
    /// </summary>
    /// <param name="filePath">路线文件路径或文件名。</param>
    /// <param name="failedRegions">本轮已判定跳过的大区/子地图名集合。</param>
    /// <returns>命中的失败区域名；未命中时返回 null。</returns>
    public static string? FindMatchedFailedRegion(string? filePath, IReadOnlyCollection<string>? failedRegions)
    {
        if (string.IsNullOrWhiteSpace(filePath) || failedRegions == null || failedRegions.Count == 0)
        {
            return null;
        }

        var fileName = Path.GetFileName(filePath);
        foreach (var region in failedRegions)
        {
            if (string.IsNullOrWhiteSpace(region))
            {
                continue;
            }

            if (fileName.Contains(region, StringComparison.OrdinalIgnoreCase)
                || filePath.Contains(region, StringComparison.OrdinalIgnoreCase))
            {
                return region;
            }
        }

        return null;
    }

    private static void CollectJsonFiles(string directory, bool includeAll, HashSet<string> target)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            var normalizedDir = Path.GetFullPath(directory);
            var files = Directory.EnumerateFiles(
                normalizedDir,
                "*.json",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = 3
                });

            const int maxDiscoveredFiles = 2000;
            var count = 0;
            foreach (var file in files)
            {
                if (count >= maxDiscoveredFiles)
                {
                    break;
                }

                // 排除每日委托目录（Commissions），避免误把委托战斗路径当晶蝶路线
                if (IsInsideCommissionsDirectory(file))
                {
                    continue;
                }

                if (includeAll)
                {
                    if (target.Add(file))
                    {
                        count++;
                    }
                    continue;
                }

                var fileName = Path.GetFileName(file);
                if (RouteNameKeywords.Any(k => file.Contains(k, StringComparison.OrdinalIgnoreCase)
                                               || fileName.Contains(k, StringComparison.OrdinalIgnoreCase)))
                {
                    if (target.Add(file))
                    {
                        count++;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 目录枚举途中若发生 IO/权限异常，保留已收集到的路线安全返回
        }
    }

    private static bool IsInsideCommissionsDirectory(string filePath)
    {
        var segments = filePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(s => string.Equals(s, "Commissions", StringComparison.OrdinalIgnoreCase));
    }
}
