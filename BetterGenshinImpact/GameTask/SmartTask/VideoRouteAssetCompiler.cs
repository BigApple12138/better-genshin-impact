using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GuideRoute.Files;
using BetterGenshinImpact.Service;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 离线视频路线编译固化后的标准 <see cref="PathingTask"/> 资产摘要。
/// </summary>
public sealed record CompiledVideoAsset(
    int SegmentIndex,
    string FilePath,
    int PointCount,
    string MapName,
    string? SnappedAnchorName);

/// <summary>
/// 离线视频路线 → 固定标准 <see cref="PathingTask"/> 资产编译器：
/// 1. 使用迭代版 Douglas-Peucker 算法平滑去锯齿（避免长路线栈溢出），同时保留首末点、停留点（≥1.5s）与断点的精确位置；
/// 2. 自动吸附官方 <c>tp.json</c> 中的大世界锚点/七天神像（优先使用实际落点 <see cref="GiTpPosition.TranX"/>/<see cref="GiTpPosition.TranY"/>）；
/// 3. 通过原子替换写入标准 JSON 资产，直接供一条龙、地图追踪与智能主线零成本反复复用。
/// </summary>
public static class VideoRouteAssetCompiler
{
    /// <summary>
    /// 默认轨迹抽稀容差（游戏坐标单位）。
    /// </summary>
    public const double DefaultSimplifyEpsilon = 2.5;

    /// <summary>
    /// 段首自动吸附官方大世界传送锚点的最大距离（游戏坐标单位）。
    /// </summary>
    public const double DefaultAnchorSnapMaxDistance = 120.0;

    /// <summary>
    /// 段内断点自动吸附官方锚点的最大距离（严格小于断点跳变阈值，避免误传远点）。
    /// </summary>
    public const double DefaultGapAnchorSnapMaxDistance = 80.0;

    /// <summary>
    /// 认为首点“已经在锚点旁”的距离阈值（游戏坐标单位），低于该值直接替换首点类型而非额外插点。
    /// </summary>
    private const double AnchorCoincideDistance = 1.5;

    /// <summary>
    /// 固化后的标准视频路线资产默认保存目录。
    /// </summary>
    public static string DefaultAssetsDirectory =>
        Global.Absolute(Path.Combine("User", "AutoPathing", "VideoAssets"));

    /// <summary>
    /// 将指定分段编译为平滑且支持锚点吸附的标准 <see cref="PathingTask"/>。
    /// </summary>
    public static (PathingTask Task, string? SnappedAnchorName) BuildSmoothedPathingTask(
        VideoRouteFile routeFile,
        int segmentIndex,
        bool snapAnchorAtStart = true,
        double simplifyEpsilon = DefaultSimplifyEpsilon,
        double gapSplitDistance = VideoRoutePathingBridge.DefaultGapSplitDistance,
        IReadOnlyList<GiTpPosition>? anchorsOverride = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routeFile);
        var segments = routeFile.Route?.Segments
            ?? throw new InvalidOperationException("视频路线文件缺少 Route.Segments 字段。");
        if (segmentIndex < 0 || segmentIndex >= segments.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentIndex), $"分段序号 {segmentIndex} 超出范围 0..{segments.Count - 1}。");
        }

        var segment = segments[segmentIndex];
        if (segment.Points is not { Count: > 0 } points)
        {
            throw new InvalidOperationException($"视频路线分段 {segmentIndex} 不包含任何坐标点。");
        }

        ct.ThrowIfCancellationRequested();
        var mapName = string.IsNullOrWhiteSpace(segment.Map) ? nameof(MapTypes.Teyvat) : segment.Map;
        var title = string.IsNullOrWhiteSpace(routeFile.Video?.Title) ? (routeFile.Video?.Bvid ?? "video") : routeFile.Video.Title;

        // 1. 收集必须保留的关键点索引（首末点、停留点、Gap 标记或大跳变断点两侧）
        var pinned = new HashSet<int> { 0, points.Count - 1 };
        var gapBreakIndices = new HashSet<int>();
        for (var i = 1; i < points.Count; i++)
        {
            var pt = points[i];
            var prev = points[i - 1];
            var isStay = pt.EndTime is { } end && (end - pt.Time) >= VideoRoutePathingBridge.StaySpotThresholdSeconds;
            if (isStay)
            {
                pinned.Add(i);
            }

            if (pt.Gap || Distance(prev.X, prev.Y, pt.X, pt.Y) > gapSplitDistance)
            {
                pinned.Add(i - 1);
                pinned.Add(i);
                gapBreakIndices.Add(i);
            }
        }

        // 2. 分段执行迭代版 Douglas-Peucker 平滑抽稀，去除 SIFT 抖动锯齿并保留关键拐点与所有停留/断点
        var keptIndices = SimplifyIndices(points, pinned, simplifyEpsilon, ct);

        var task = new PathingTask
        {
            FileName = $"{routeFile.Video?.Bvid}_p{routeFile.Video?.Page}_seg{segmentIndex}.json",
            Info = new PathingTaskInfo
            {
                Name = $"{title} [段{segmentIndex + 1}/{segments.Count}]",
                Description = $"由 B 站攻略视频 {routeFile.Video?.Bvid} (P{routeFile.Video?.Page}) 离线编译固化的标准路线资产",
                Author = routeFile.Video?.Author,
                Type = "collect",
                MapName = mapName,
                MapMatchMethod = ConfigService.Config?.PathingConditionConfig.MapMatchingMethod ?? "TemplateMatch"
            }
        };

        string? startAnchorName = null;
        if (snapAnchorAtStart)
        {
            var firstPt = points[keptIndices[0]];
            var nearest = FindNearestOverworldAnchor(firstPt.X, firstPt.Y, mapName, DefaultAnchorSnapMaxDistance, anchorsOverride);
            if (nearest != null)
            {
                startAnchorName = nearest.Name ?? nearest.Id;
                var (anchorX, anchorY) = ResolveLandingPosition(nearest);
                if (Distance(firstPt.X, firstPt.Y, anchorX, anchorY) > AnchorCoincideDistance || keptIndices.Count == 1)
                {
                    task.Positions.Add(new Waypoint
                    {
                        X = anchorX,
                        Y = anchorY,
                        Type = WaypointType.Teleport.Code,
                        MoveMode = MoveModeEnum.Walk.Code
                    });
                }
            }
        }

        // 3. 写入抽稀后的路径点并标记锚点断点与停留目标点
        for (var pos = 0; pos < keptIndices.Count; pos++)
        {
            ct.ThrowIfCancellationRequested();
            var idx = keptIndices[pos];
            var pt = points[idx];
            var isFirstRaw = pos == 0;
            var isLastRaw = pos == keptIndices.Count - 1;
            var isStay = pt.EndTime is { } end && (end - pt.Time) >= VideoRoutePathingBridge.StaySpotThresholdSeconds;
            var isGap = gapBreakIndices.Contains(idx);

            if (isGap)
            {
                var gapAnchor = FindNearestOverworldAnchor(pt.X, pt.Y, mapName, DefaultGapAnchorSnapMaxDistance, anchorsOverride);
                if (gapAnchor != null)
                {
                    var (gapX, gapY) = ResolveLandingPosition(gapAnchor);
                    if (Distance(pt.X, pt.Y, gapX, gapY) > AnchorCoincideDistance)
                    {
                        task.Positions.Add(new Waypoint
                        {
                            X = gapX,
                            Y = gapY,
                            Type = WaypointType.Teleport.Code,
                            MoveMode = MoveModeEnum.Walk.Code
                        });
                        isGap = false;
                    }
                }
            }

            string wpType;
            if (isFirstRaw && !isLastRaw && startAnchorName != null && task.Positions.Count == 0)
            {
                wpType = WaypointType.Teleport.Code;
            }
            else if (isGap)
            {
                wpType = WaypointType.Teleport.Code;
            }
            else if (isStay || isLastRaw)
            {
                wpType = WaypointType.Target.Code;
            }
            else
            {
                wpType = WaypointType.Path.Code;
            }

            task.Positions.Add(new Waypoint
            {
                X = pt.X,
                Y = pt.Y,
                Type = wpType,
                MoveMode = MoveModeEnum.Walk.Code
            });
        }

        return (task, startAnchorName);
    }

    /// <summary>
    /// 将离线视频路线全部分段原子编译并永久固化为标准 <see cref="PathingTask"/> JSON 资产文件。
    /// </summary>
    public static IReadOnlyList<CompiledVideoAsset> CompileAndSaveAssets(
        VideoRouteFile routeFile,
        string? outputDirectory = null,
        IReadOnlyList<GiTpPosition>? anchorsOverride = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routeFile);
        var segments = routeFile.Route?.Segments;
        if (segments is not { Count: > 0 })
        {
            return [];
        }

        var dir = string.IsNullOrWhiteSpace(outputDirectory) ? DefaultAssetsDirectory : Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(dir);

        var safeTitle = SanitizeFileName(string.IsNullOrWhiteSpace(routeFile.Video?.Title)
            ? (routeFile.Video?.Bvid ?? "video")
            : routeFile.Video.Title);
        var safeBvid = SanitizeFileName(string.IsNullOrWhiteSpace(routeFile.Video?.Bvid)
            ? "video"
            : routeFile.Video.Bvid);

        var assets = new List<CompiledVideoAsset>();
        for (var i = 0; i < segments.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (segments[i].Points is not { Count: > 0 })
            {
                continue;
            }

            var (task, anchorName) = BuildSmoothedPathingTask(routeFile, i, snapAnchorAtStart: true, anchorsOverride: anchorsOverride, ct: ct);
            var fileName = $"{safeTitle}_{safeBvid}_P{routeFile.Video?.Page ?? 1}_段{i + 1}.json";
            var fullPath = Path.Combine(dir, fileName);
            var tempPath = fullPath + $".{Guid.NewGuid():N}.tmp";

            try
            {
                var json = JsonSerializer.Serialize(task, PathRecorder.JsonOptions);
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, fullPath, overwrite: true);
                assets.Add(new CompiledVideoAsset(i, fullPath, task.Positions.Count, task.Info.MapName, anchorName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                TaskControl.Logger.LogWarning(ex, "视频资产编译：写入第 {Seg} 段失败：{Path}", i + 1, fullPath);
            }
        }

        return assets;
    }

    /// <summary>
    /// 在指定地图上查找距离目标坐标严格小于 <paramref name="maxDistance"/> 的最近大世界传送锚点或七天神像。
    /// </summary>
    public static GiTpPosition? FindNearestOverworldAnchor(
        double x,
        double y,
        string mapName,
        double maxDistance = DefaultAnchorSnapMaxDistance,
        IReadOnlyList<GiTpPosition>? anchorsOverride = null)
    {
        GiTpPosition[] candidates;
        if (anchorsOverride != null)
        {
            candidates = anchorsOverride.ToArray();
        }
        else
        {
            try
            {
                if (!MapLazyAssets.Get().ScenesDic.TryGetValue(mapName, out var scene))
                {
                    return null;
                }

                candidates = scene.Points.ToArray();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                TaskControl.Logger.LogDebug(ex, "视频资产编译：读取地图 {Map} 锚点失败，跳过吸附", mapName);
                return null;
            }
        }

        GiTpPosition? best = null;
        var bestDist = double.MaxValue;
        foreach (var tp in candidates)
        {
            if (!string.Equals(tp.Type, "TeleportWaypoint", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(tp.Type, "Goddess", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var dist = Distance(x, y, tp.X, tp.Y);
            if (dist >= maxDistance || dist > bestDist)
            {
                continue;
            }

            if (Math.Abs(dist - bestDist) < 1e-9 && best != null
                && string.CompareOrdinal(tp.Id, best.Id) >= 0)
            {
                continue;
            }

            bestDist = dist;
            best = tp;
        }

        return best;
    }

    /// <summary>
    /// 对必须保留的关键点切分后的各连续区间运行迭代版 Douglas-Peucker 抽稀，返回有序保留索引列表。
    /// </summary>
    public static List<int> SimplifyIndices(
        IReadOnlyList<VideoRouteFilePoint> points,
        IReadOnlySet<int> pinnedIndices,
        double epsilon,
        CancellationToken ct = default)
    {
        if (points.Count <= 2 || epsilon <= 0)
        {
            return Enumerable.Range(0, points.Count).ToList();
        }

        var orderedPins = pinnedIndices
            .Where(i => i >= 0 && i < points.Count)
            .OrderBy(i => i)
            .ToList();
        if (orderedPins.Count == 0 || orderedPins[0] != 0)
        {
            orderedPins.Insert(0, 0);
        }

        if (orderedPins[^1] != points.Count - 1)
        {
            orderedPins.Add(points.Count - 1);
        }

        var kept = new HashSet<int>(orderedPins);
        for (var i = 0; i < orderedPins.Count - 1; i++)
        {
            ct.ThrowIfCancellationRequested();
            var start = orderedPins[i];
            var end = orderedPins[i + 1];
            if (end - start > 1)
            {
                DouglasPeuckerIterative(points, start, end, epsilon, kept, ct);
            }
        }

        return kept.OrderBy(i => i).ToList();
    }

    private static void DouglasPeuckerIterative(
        IReadOnlyList<VideoRouteFilePoint> points,
        int initialStart,
        int initialEnd,
        double epsilon,
        HashSet<int> kept,
        CancellationToken ct)
    {
        var stack = new Stack<(int Start, int End)>();
        stack.Push((initialStart, initialEnd));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (start, end) = stack.Pop();
            if (end - start <= 1)
            {
                continue;
            }

            var maxDist = -1.0;
            var splitIndex = -1;
            var a = points[start];
            var b = points[end];

            for (var i = start + 1; i < end; i++)
            {
                var d = PerpendicularDistance(points[i], a, b);
                if (d > maxDist)
                {
                    maxDist = d;
                    splitIndex = i;
                }
            }

            if (splitIndex > start && splitIndex < end && maxDist > epsilon)
            {
                kept.Add(splitIndex);
                stack.Push((start, splitIndex));
                stack.Push((splitIndex, end));
            }
        }
    }

    /// <summary>
    /// 优先使用传送点实际落点坐标（TranX/TranY），未配置落点时回退至地图标记坐标。
    /// </summary>
    private static (double X, double Y) ResolveLandingPosition(GiTpPosition tp)
    {
        if (tp.TranPosition is { Length: >= 3 }
            && (Math.Abs(tp.TranX) > 0.01 || Math.Abs(tp.TranY) > 0.01))
        {
            return (tp.TranX, tp.TranY);
        }

        return (tp.X, tp.Y);
    }

    private static double PerpendicularDistance(VideoRouteFilePoint p, VideoRouteFilePoint a, VideoRouteFilePoint b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-9)
        {
            return Distance(p.X, p.Y, a.X, a.Y);
        }

        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        var projX = a.X + t * dx;
        var projY = a.Y + t * dy;
        return Distance(p.X, p.Y, projX, projY);
    }

    private static double Distance(double x1, double y1, double x2, double y2)
    {
        var dx = x1 - x2;
        var dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return cleaned.Length > 40 ? cleaned[..40] : cleaned;
    }
}
