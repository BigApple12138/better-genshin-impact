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
                if (file.EndsWith(".backup.json", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".bak.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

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
    /// 后续串联阶段的执行模式。
    /// </summary>
    public enum SequentialStageKind
    {
        /// <summary>先速清当前波次怪，再执行本段寻路脚本。</summary>
        CombatThenMove,
        /// <summary>直接执行本段寻路脚本（无需先开战）。</summary>
        MoveOnly
    }

    /// <summary>
    /// 单个自动串联的后续阶段描述。
    /// </summary>
    public sealed record SequentialStage(string FilePath, SequentialStageKind Kind);

    /// <summary>
    /// 通用多段路径发现引擎：兼容社区 <c>User\AutoPathing\Commissions</c> 全部 4 大命名家族（160+ 个多段文件）：
    /// 家族 A：<c>__二次/三次/四次/五次战斗寻路.json</c>；
    /// 家族 B：<c>__&lt;委托名&gt;-2..5.json</c>（如固若金汤、安全运输法则、内燃奔进，仅在 <paramref name="includeNumberedCombatStages"/> 为 true 时启用，防止对话类误串联）；
    /// 家族 C：<c>-战斗段1..6.json</c>（如此路不通、语言交流、鸽子习惯一去不回）；
    /// 家族 D：<c>-战斗前.json → -战斗后.json</c> 以及末尾 <c>__战斗后寻路.json</c>。
    /// 自动跳过 <c>.backup.json</c> / <c>.bak.json</c> 脏文件，且若传入文件本身已是续段则返回空列表避免递归。
    /// </summary>
    /// <param name="primaryPathFilePath">第 1 段主路径文件完整路径。</param>
    /// <param name="includeNumberedCombatStages">是否启用家族 B（编号续段），应仅对战斗/限时类启用。</param>
    /// <returns>按执行顺序排列的后续阶段列表。</returns>
    public static IReadOnlyList<SequentialStage> DiscoverSequentialStages(
        string? primaryPathFilePath,
        bool includeNumberedCombatStages = true)
    {
        if (string.IsNullOrWhiteSpace(primaryPathFilePath)
            || primaryPathFilePath.EndsWith(".backup.json", StringComparison.OrdinalIgnoreCase)
            || primaryPathFilePath.EndsWith(".bak.json", StringComparison.OrdinalIgnoreCase))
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

        var stages = new List<SequentialStage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddIfExists(string candidate, SequentialStageKind kind)
        {
            if (!candidate.EndsWith(".backup.json", StringComparison.OrdinalIgnoreCase)
                && !candidate.EndsWith(".bak.json", StringComparison.OrdinalIgnoreCase)
                && File.Exists(candidate)
                && seen.Add(candidate))
            {
                stages.Add(new SequentialStage(candidate, kind));
            }
        }

        // 家族 C：*-战斗段1.json → *-战斗段2..6.json
        const string battleSeg1 = "-战斗段1";
        if (stem.EndsWith(battleSeg1, StringComparison.Ordinal))
        {
            var basePrefix = stem[..^1];
            for (var n = 2; n <= 6; n++)
            {
                AddIfExists(Path.Combine(dir, $"{basePrefix}{n}.json"), SequentialStageKind.CombatThenMove);
            }

            return stages;
        }

        // 家族 D1：*-战斗前.json → *-战斗后.json
        const string beforeBattle = "-战斗前";
        if (stem.EndsWith(beforeBattle, StringComparison.Ordinal))
        {
            var basePrefix = stem[..^beforeBattle.Length];
            AddIfExists(Path.Combine(dir, $"{basePrefix}-战斗后.json"), SequentialStageKind.CombatThenMove);
            return stages;
        }

        var rawParentDir = Path.GetFileName(dir);
        var parentDir = rawParentDir is "Commissions" or "每日委托" or "委托"
            ? string.Empty
            : rawParentDir;

        // 防止对已是续段的文件（如 __二次战斗寻路、__固若金汤-2、-战斗段2）再次递归串联
        var isRawPathStart = stem.EndsWith("___path", StringComparison.OrdinalIgnoreCase);
        var isNumberedStart = !string.IsNullOrEmpty(parentDir)
                              && stem.EndsWith($"__{parentDir}-1", StringComparison.OrdinalIgnoreCase);
        if (stem.Contains("__", StringComparison.Ordinal) && !isRawPathStart && !isNumberedStart)
        {
            return [];
        }

        var prefixes = new List<string>();
        void AddPrefix(string? value)
        {
            var trimmed = value?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && !prefixes.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                prefixes.Add(trimmed);
            }
        }

        if (isRawPathStart)
        {
            AddPrefix(stem[..^"___path".Length]);
        }
        else if (isNumberedStart)
        {
            var doubleIdx = stem.IndexOf("__", StringComparison.Ordinal);
            if (doubleIdx > 0)
            {
                AddPrefix(stem[..doubleIdx]);
            }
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

        // 家族 A：__二次/三次/四次/五次战斗寻路.json
        string[] combatSuffixes = ["二次战斗寻路", "三次战斗寻路", "四次战斗寻路", "五次战斗寻路"];
        var foundFamilyA = false;
        foreach (var suffix in combatSuffixes)
        {
            foreach (var prefix in prefixes)
            {
                var candidate = Path.Combine(dir, $"{prefix}__{suffix}.json");
                if (File.Exists(candidate) && seen.Add(candidate))
                {
                    stages.Add(new SequentialStage(candidate, SequentialStageKind.CombatThenMove));
                    foundFamilyA = true;
                    break;
                }
            }
        }

        // 家族 B：__<委托名>-2..5.json（仅对战斗/限时类启用，避免误串对话/送餐类任务；同时兼容目录去标点而文件名带标点）
        if (includeNumberedCombatStages && !foundFamilyA && !string.IsNullOrEmpty(parentDir))
        {
            var normParent = Normalize(parentDir);
            for (var n = 2; n <= 5; n++)
            {
                var foundStageN = false;
                foreach (var prefix in prefixes)
                {
                    var candidate = Path.Combine(dir, $"{prefix}__{parentDir}-{n}.json");
                    if (!candidate.EndsWith(".backup.json", StringComparison.OrdinalIgnoreCase)
                        && !candidate.EndsWith(".bak.json", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(candidate)
                        && seen.Add(candidate))
                    {
                        stages.Add(new SequentialStage(candidate, SequentialStageKind.CombatThenMove));
                        foundStageN = true;
                        break;
                    }
                }

                if (foundStageN || normParent.Length < 2)
                {
                    continue;
                }

                var suffix = $"-{n}.json";
                foreach (var prefix in prefixes)
                {
                    var patternPrefix = $"{prefix}__";
                    string[] matches;
                    try
                    {
                        matches = Directory.GetFiles(dir, $"{patternPrefix}*-{n}.json");
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    var matchedFile = matches.FirstOrDefault(m =>
                    {
                        if (m.EndsWith(".backup.json", StringComparison.OrdinalIgnoreCase)
                            || m.EndsWith(".bak.json", StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }

                        var fileName = Path.GetFileName(m);
                        if (!fileName.StartsWith(patternPrefix, StringComparison.OrdinalIgnoreCase)
                            || !fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }

                        var middle = fileName[patternPrefix.Length..^suffix.Length];
                        return string.Equals(Normalize(middle), normParent, StringComparison.Ordinal);
                    });

                    if (matchedFile != null && seen.Add(matchedFile))
                    {
                        stages.Add(new SequentialStage(matchedFile, SequentialStageKind.CombatThenMove));
                        break;
                    }
                }
            }
        }

        // 家族 D2：末尾追加 __战斗后寻路.json
        foreach (var prefix in prefixes)
        {
            AddIfExists(Path.Combine(dir, $"{prefix}__战斗后寻路.json"), SequentialStageKind.CombatThenMove);
        }

        return stages;
    }

    /// <summary>
    /// 按顺序发现与主路径同目录、同点位前缀的后续多段战斗寻路脚本（兼容旧签名）。
    /// </summary>
    /// <param name="primaryPathFilePath">第 1 段主路径文件完整路径。</param>
    /// <returns>按阶段顺序排列的后续续段文件完整路径列表。</returns>
    public static IReadOnlyList<string> DiscoverSequentialCombatStages(string? primaryPathFilePath)
        => DiscoverSequentialStages(primaryPathFilePath, includeNumberedCombatStages: true)
            .Select(s => s.FilePath)
            .ToList();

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
