using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 委托路径匹配器：检索本地 <c>User\AutoPathing</c> 下的委托路径 JSON（兼容 BetterGI / 社区 AutoCommission 路径），
/// 按「委托名 + 目标提瓦特坐标 (x, y)」匹配最合适的现成路径，供 <c>PathExecutor</c> 沿桥、大路与地形安全抵达。
/// </summary>
public static class CommissionPathMatcher
{
    /// <summary>
    /// 标题已匹配时，允许路径终点与大地图目标坐标的最大误差（提瓦特坐标系单位）。
    /// 大地图中心常为委托区域圈中心，与路径终点（怪物落点）偏差可达百米，故标题命中时放宽。
    /// </summary>
    public const double MaxDistanceWhenTitleMatched = 250.0;

    /// <summary>
    /// 仅靠纯坐标匹配时（无标题命中），允许路径终点与大地图目标坐标的最大误差。
    /// </summary>
    public const double MaxDistanceByCoordinateOnly = 35.0;

    /// <summary>
    /// 多阶段串联委托续段路径（首点非 teleport）允许匹配的最大起跑距离（米）。
    /// </summary>
    public const double MaxContinuationStartDistance = 65.0;

    /// <summary>
    /// 默认扫描的委托路径根目录列表（均位于 BetterGI 程序目录 <c>User\AutoPathing</c> 下）。
    /// </summary>
    public static IReadOnlyList<string> DefaultSearchRoots =>
    [
        Global.Absolute(@"User\AutoPathing\Commissions"),
        Global.Absolute(@"User\AutoPathing\每日委托"),
        Global.Absolute(@"User\AutoPathing\委托")
    ];

    /// <summary>
    /// 单个已加载路径候选的轻量描述（便于纯函数匹配与单元测试）。
    /// </summary>
    public sealed record PathCandidate(
        string FilePath,
        string Name,
        string MapName,
        double TargetX,
        double TargetY,
        bool HasTeleportStart = false,
        double? StartTargetX = null,
        double? StartTargetY = null,
        double? StartX = null,
        double? StartY = null);

    /// <summary>
    /// 在默认目录中查找最匹配当前委托名与目标坐标的 <see cref="PathingTask"/>。
    /// </summary>
    public static PathingTask? FindMatchingTask(
        string? commissionTitle,
        Point2f objectivePosition,
        string mapName = nameof(MapTypes.Teyvat),
        IEnumerable<string>? customSearchRoots = null,
        ISet<string>? excludeFilePaths = null,
        double? playerX = null,
        double? playerY = null)
    {
        var roots = customSearchRoots ?? DefaultSearchRoots;
        var candidates = new List<PathCandidate>();
        var loadFailures = 0;

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            List<string> files;
            try
            {
                // 立即物化，避免惰性迭代在 try 外抛拒绝访问炸穿整个匹配
                files = Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).ToList();
            }
            catch (Exception e)
            {
                TaskControl.Logger.LogWarning(e, "委托路径扫描目录失败：{Root}", root);
                continue;
            }

            foreach (var file in files)
            {
                if (excludeFilePaths != null
                    && (excludeFilePaths.Contains(file) || excludeFilePaths.Contains(Path.GetFileName(file))))
                {
                    continue;
                }

                try
                {
                    var task = PathingTask.BuildFromFilePath(file);
                    if (task?.Positions == null || task.Positions.Count == 0)
                    {
                        continue;
                    }

                    // 取最后一个非传送点作为目标落点（若全为传送点则取末点）
                    var targetWp = task.Positions.LastOrDefault(p =>
                                       !string.Equals(p.Type, "teleport", StringComparison.OrdinalIgnoreCase))
                                   ?? task.Positions[^1];
                    // 跑酷/限时类路径的大地图图标常标在起点（首个 target 点），而非终点；一并记录供匹配取近值
                    var startTargetWp = task.Positions.FirstOrDefault(p =>
                                            string.Equals(p.Type, "target", StringComparison.OrdinalIgnoreCase))
                                        ?? task.Positions.FirstOrDefault(p =>
                                            !string.Equals(p.Type, "teleport", StringComparison.OrdinalIgnoreCase));
                    double? startTargetX = null;
                    double? startTargetY = null;
                    if (startTargetWp != null
                        && (Math.Abs(startTargetWp.X - targetWp.X) > 0.01
                            || Math.Abs(startTargetWp.Y - targetWp.Y) > 0.01))
                    {
                        startTargetX = startTargetWp.X;
                        startTargetY = startTargetWp.Y;
                    }
                    var taskMap = string.IsNullOrWhiteSpace(task.Info?.MapName)
                        ? nameof(MapTypes.Teyvat)
                        : task.Info.MapName;
                    var displayName = !string.IsNullOrWhiteSpace(task.Info?.Name)
                        ? task.Info.Name
                        : Path.GetFileNameWithoutExtension(file);

                    candidates.Add(new PathCandidate(
                        file,
                        displayName,
                        taskMap,
                        targetWp.X,
                        targetWp.Y,
                        HasTeleportStart: string.Equals(task.Positions[0].Type, "teleport", StringComparison.OrdinalIgnoreCase),
                        StartTargetX: startTargetX,
                        StartTargetY: startTargetY,
                        StartX: task.Positions[0].X,
                        StartY: task.Positions[0].Y));
                }
                catch (Exception e)
                {
                    // 损坏/不兼容文件跳过但必须留痕，避免静默丢数据不可审计
                    loadFailures++;
                    TaskControl.Logger.LogDebug(e, "委托路径文件加载失败（跳过）：{File}", file);
                }
            }
        }

        if (loadFailures > 0)
        {
            TaskControl.Logger.LogWarning("委托路径匹配：{Count} 个文件加载失败被跳过（成功 {Ok}），请检查数据完整性",
                loadFailures, candidates.Count);
        }

        var best = MatchBestCandidate(candidates, commissionTitle, objectivePosition.X, objectivePosition.Y, mapName, playerX, playerY);
        if (best == null)
        {
            return null;
        }

        try
        {
            return PathingTask.BuildFromFilePath(best.FilePath);
        }
        catch (Exception e)
        {
            TaskControl.Logger.LogWarning(e, "委托路径命中后二次加载失败，降级传送：{File}", best.FilePath);
            return null;
        }
    }

    /// <summary>
    /// 纯函数匹配最佳路径候选：同地图前提下，优先标题命中且终点距离 ≤ 250，其次纯坐标终点距离 ≤ 35。
    /// </summary>
    public static PathCandidate? MatchBestCandidate(
        IReadOnlyList<PathCandidate> candidates,
        string? commissionTitle,
        double objectiveX,
        double objectiveY,
        string mapName = nameof(MapTypes.Teyvat),
        double? playerX = null,
        double? playerY = null)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var normTitle = Normalize(commissionTitle);
        PathCandidate? bestTitleContinuation = null;
        var bestTitleContinuationStartDist = double.MaxValue;
        var bestTitleContinuationEndDist = double.MaxValue;
        PathCandidate? bestTitleTp = null;
        var bestTitleTpDist = double.MaxValue;
        PathCandidate? bestTitleAny = null;
        var bestTitleAnyDist = double.MaxValue;
        PathCandidate? bestCoordTp = null;
        var bestCoordTpDist = double.MaxValue;
        PathCandidate? bestCoordAny = null;
        var bestCoordAnyDist = double.MaxValue;

        foreach (var c in candidates)
        {
            if (!string.Equals(c.MapName, mapName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var endDist = Math.Sqrt((c.TargetX - objectiveX) * (c.TargetX - objectiveX) + (c.TargetY - objectiveY) * (c.TargetY - objectiveY));
            var dist = endDist;
            if (c.HasTeleportStart && c.StartTargetX is { } sx && c.StartTargetY is { } sy)
            {
                var startDist = Math.Sqrt((sx - objectiveX) * (sx - objectiveX) + (sy - objectiveY) * (sy - objectiveY));
                dist = Math.Min(dist, startDist);
            }
            var normName = Normalize(c.Name);
            var normFile = Normalize(Path.GetFileNameWithoutExtension(c.FilePath));
            var parentDir = Path.GetFileName(Path.GetDirectoryName(c.FilePath) ?? string.Empty);
            var normDir = parentDir is "Commissions" or "每日委托" or "委托"
                ? string.Empty
                : Normalize(parentDir);
            var titleMatched = normTitle.Length >= 2
                               && (normName.Contains(normTitle, StringComparison.Ordinal)
                                   || normTitle.Contains(normName, StringComparison.Ordinal)
                                   || normFile.Contains(normTitle, StringComparison.Ordinal)
                                   || (normDir.Length >= 2
                                       && (normDir.Contains(normTitle, StringComparison.Ordinal)
                                           || normTitle.Contains(normDir, StringComparison.Ordinal))));

            if (titleMatched && dist <= MaxDistanceWhenTitleMatched)
            {
                if (!c.HasTeleportStart && playerX.HasValue && playerY.HasValue)
                {
                    var contStartX = c.StartX ?? c.StartTargetX;
                    var contStartY = c.StartY ?? c.StartTargetY;
                    if (contStartX.HasValue && contStartY.HasValue)
                    {
                        var playerStartDist = Math.Sqrt(
                            (contStartX.Value - playerX.Value) * (contStartX.Value - playerX.Value)
                            + (contStartY.Value - playerY.Value) * (contStartY.Value - playerY.Value));
                        if (playerStartDist <= MaxContinuationStartDistance)
                        {
                            // 多分支续段竞选：先比终点是否更接近真实目标，再比起跑距离，最后按文件名打破平局
                            var isEndCloser = endDist < bestTitleContinuationEndDist - 15.0;
                            var isEndTie = Math.Abs(endDist - bestTitleContinuationEndDist) <= 15.0;
                            var isStartCloser = playerStartDist < bestTitleContinuationStartDist - 5.0;
                            var isTieEarlier = bestTitleContinuation != null
                                               && Math.Abs(playerStartDist - bestTitleContinuationStartDist) <= 5.0
                                               && string.Compare(
                                                   Path.GetFileName(c.FilePath),
                                                   Path.GetFileName(bestTitleContinuation.FilePath),
                                                   StringComparison.OrdinalIgnoreCase) < 0;
                            if (bestTitleContinuation == null
                                || isEndCloser
                                || (isEndTie && (isStartCloser || isTieEarlier)))
                            {
                                bestTitleContinuationEndDist = endDist;
                                bestTitleContinuationStartDist = playerStartDist;
                                bestTitleContinuation = c;
                            }
                        }
                    }
                }

                if (c.HasTeleportStart)
                {
                    if (dist < bestTitleTpDist)
                    {
                        bestTitleTpDist = dist;
                        bestTitleTp = c;
                    }
                }
                else if (dist < bestTitleAnyDist)
                {
                    bestTitleAnyDist = dist;
                    bestTitleAny = c;
                }
            }
            else if (dist <= MaxDistanceByCoordinateOnly)
            {
                if (c.HasTeleportStart)
                {
                    if (dist < bestCoordTpDist)
                    {
                        bestCoordTpDist = dist;
                        bestCoordTp = c;
                    }
                }
                else if (dist < bestCoordAnyDist)
                {
                    bestCoordAnyDist = dist;
                    bestCoordAny = c;
                }
            }
        }

        return bestTitleContinuation ?? bestTitleTp ?? bestTitleAny ?? bestCoordTp ?? bestCoordAny;
    }

    /// <summary>
    /// 按顺序发现与主路径同目录、同点位前缀的后续多段战斗寻路脚本（如 <c>苍风高地-1__二次战斗寻路.json</c>）。
    /// 若传入路径本身已是续段（含 <c>__</c> 且不以 <c>___path</c> 结尾），返回空列表。
    /// </summary>
    /// <param name="primaryPathFilePath">第 1 段主路径文件完整路径。</param>
    /// <returns>按阶段顺序排列的后续续段文件完整路径列表。</returns>
    public static IReadOnlyList<string> DiscoverSequentialCombatStages(string? primaryPathFilePath)
    {
        if (string.IsNullOrWhiteSpace(primaryPathFilePath))
        {
            return [];
        }

        var dir = Path.GetDirectoryName(primaryPathFilePath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            return [];
        }

        var stem = Path.GetFileNameWithoutExtension(primaryPathFilePath);
        if (string.IsNullOrEmpty(stem))
        {
            return [];
        }

        if (stem.Contains("__", StringComparison.Ordinal)
            && !stem.EndsWith("___path", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var parentDir = Path.GetFileName(dir);
        var prefixes = new List<string>();
        void AddPrefix(string? value)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !prefixes.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                prefixes.Add(trimmed);
            }
        }

        if (stem.EndsWith("___path", StringComparison.OrdinalIgnoreCase))
        {
            AddPrefix(stem[..^"___path".Length]);
        }
        else if (!string.IsNullOrEmpty(parentDir)
                 && stem.StartsWith(parentDir + "-", StringComparison.OrdinalIgnoreCase))
        {
            AddPrefix(stem[(parentDir.Length + 1)..]);
        }
        else
        {
            var dashIdx = stem.IndexOf('-');
            if (dashIdx > 0 && dashIdx + 1 < stem.Length)
            {
                AddPrefix(stem[(dashIdx + 1)..]);
            }
        }

        AddPrefix(stem);

        string[] suffixes = ["二次战斗寻路", "三次战斗寻路", "四次战斗寻路", "五次战斗寻路"];
        var stages = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var suffix in suffixes)
        {
            foreach (var prefix in prefixes)
            {
                var candidate = Path.Combine(dir, $"{prefix}__{suffix}.json");
                if (File.Exists(candidate) && seen.Add(candidate))
                {
                    stages.Add(candidate);
                    break;
                }
            }
        }

        return stages;
    }

    private static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var chars = text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray();
        return new string(chars);
    }
}
