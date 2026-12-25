using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GuideRoute.Files;
using BetterGenshinImpact.Service;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 本地 B 站离线视频路线的轻量摘要信息，供 Agent 检索与选择。
/// </summary>
public sealed record VideoRouteSummary(
    string FilePath,
    string Bvid,
    int Page,
    string Title,
    string Author,
    int SegmentCount,
    int TotalPoints,
    DateTime LastWriteUtc);

/// <summary>
/// B 站攻略小窗离线视频路线（<see cref="VideoRouteFile"/>）到原生自动跑图（<see cref="PathingTask"/>）的桥接器。
/// 离线文件原生存储的已是提瓦特/独立地图游戏坐标，可经降采样、停留点标记与断点切分后直接交由 <c>PathExecutor</c> 执行。
/// </summary>
public static class VideoRoutePathingBridge
{
    /// <summary>
    /// 停留收集/交互点的判定阈值（秒）。
    /// </summary>
    public const double StaySpotThresholdSeconds = 1.5;

    /// <summary>
    /// 默认相邻路径点最小间距（游戏坐标单位），用于过滤密集抖动点。
    /// </summary>
    public const double DefaultMinPointSpacing = 4.0;

    /// <summary>
    /// 相邻点距离超过该阈值（游戏坐标单位）时自动切为传送断点。
    /// </summary>
    public const double DefaultGapSplitDistance = 120.0;

    /// <summary>
    /// 获取攻略小窗离线视频路线的默认保存目录（与 <see cref="VideoRouteFileStore"/> 一致）。
    /// </summary>
    public static string DefaultRoutesDirectory =>
        Global.Absolute(Path.Combine("User", "GuideWindow", "Routes"));

    /// <summary>
    /// 列出本地已生成的 B 站离线视频路线摘要，按最近修改时间降序排列。
    /// </summary>
    /// <param name="directory">路线目录；为空时使用默认目录。</param>
    /// <param name="query">可选 BV 号或标题关键词（忽略大小写）。</param>
    /// <returns>匹配的路线摘要列表。</returns>
    public static IReadOnlyList<VideoRouteSummary> ListRoutes(string? directory = null, string? query = null)
    {
        var dir = string.IsNullOrWhiteSpace(directory) ? DefaultRoutesDirectory : directory;
        if (!Directory.Exists(dir))
        {
            return [];
        }

        var normalizedQuery = query?.Trim();
        var results = new List<VideoRouteSummary>();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, "*.json", new EnumerationOptions { IgnoreInaccessible = true });
        }
        catch (Exception)
        {
            return [];
        }

        foreach (var filePath in files)
        {
            var routeFile = TryLoadRouteFile(filePath);
            if (routeFile == null || routeFile.Route.Segments.Count == 0)
            {
                continue;
            }

            if (!string.IsNullOrEmpty(normalizedQuery))
            {
                var hitBvid = routeFile.Video.Bvid?.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) == true;
                var hitTitle = routeFile.Video.Title?.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) == true;
                if (!hitBvid && !hitTitle)
                {
                    continue;
                }
            }

            var totalPoints = routeFile.Route.Segments.Sum(s => s.Points.Count);
            if (totalPoints <= 0)
            {
                continue;
            }

            DateTime lastWriteUtc;
            try
            {
                lastWriteUtc = File.GetLastWriteTimeUtc(filePath);
            }
            catch (Exception)
            {
                continue;
            }

            results.Add(new VideoRouteSummary(
                filePath,
                routeFile.Video.Bvid ?? string.Empty,
                routeFile.Video.Page,
                routeFile.Video.Title ?? Path.GetFileNameWithoutExtension(filePath),
                routeFile.Video.Author ?? string.Empty,
                routeFile.Route.Segments.Count,
                totalPoints,
                lastWriteUtc));
        }

        return results.OrderByDescending(r => r.LastWriteUtc).ToArray();
    }

    /// <summary>
    /// 读取并校验单个离线视频路线 JSON；损坏或格式版本过新时返回 null。
    /// </summary>
    /// <param name="filePath">路线文件完整路径。</param>
    /// <returns>解析成功返回 <see cref="VideoRouteFile"/>，否则返回 null。</returns>
    public static VideoRouteFile? TryLoadRouteFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return null;
        }

        try
        {
            var json = JObject.Parse(File.ReadAllText(filePath));
            var formatVersion = json.Value<int?>("formatVersion") ?? 0;
            if (formatVersion <= 0 || formatVersion > VideoRouteFile.CurrentFormatVersion)
            {
                return null;
            }

            var file = json.ToObject<VideoRouteFile>();
            return file?.Route == null ? null : file;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 为当前玩家坐标选择同地图最近的分段序号；未定位或无同图分段时返回 0。
    /// </summary>
    /// <param name="routeFile">离线视频路线。</param>
    /// <param name="playerPos">玩家当前坐标。</param>
    /// <returns>推荐分段序号。</returns>
    public static int FindNearestSegmentIndex(VideoRouteFile routeFile, MapCoordinate? playerPos)
    {
        ArgumentNullException.ThrowIfNull(routeFile);
        var segments = routeFile.Route.Segments;
        if (segments.Count == 0 || playerPos == null)
        {
            return 0;
        }

        var bestIndex = 0;
        var bestDist = double.MaxValue;
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.Points.Count == 0)
            {
                continue;
            }

            var segMap = string.IsNullOrWhiteSpace(seg.Map) ? nameof(MapTypes.Teyvat) : seg.Map;
            var playerMap = string.IsNullOrWhiteSpace(playerPos.MapName) ? nameof(MapTypes.Teyvat) : playerPos.MapName;
            if (!string.Equals(segMap, playerMap, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var pt in seg.Points)
            {
                var d = Distance(pt.X, pt.Y, playerPos.X, playerPos.Y);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIndex = i;
                }
            }
        }

        return bestIndex;
    }

    /// <summary>
    /// 将指定分段转换为可直接交给 <c>PathExecutor</c> 执行的 <see cref="PathingTask"/>。
    /// </summary>
    /// <param name="routeFile">离线视频路线文件。</param>
    /// <param name="segmentIndex">分段序号（0 起始）。</param>
    /// <param name="teleportFirst">首点是否设为传送点。</param>
    /// <param name="minPointSpacing">相邻路径点最小间距（用于降采样）。</param>
    /// <param name="gapSplitDistance">相邻点跳变超过该距离时自动设为传送断点。</param>
    /// <returns>可执行的 <see cref="PathingTask"/>。</returns>
    public static PathingTask BuildPathingTask(
        VideoRouteFile routeFile,
        int segmentIndex,
        bool teleportFirst = true,
        double minPointSpacing = DefaultMinPointSpacing,
        double gapSplitDistance = DefaultGapSplitDistance)
    {
        ArgumentNullException.ThrowIfNull(routeFile);
        var segments = routeFile.Route.Segments;
        if (segmentIndex < 0 || segmentIndex >= segments.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(segmentIndex), $"分段序号 {segmentIndex} 超出范围 0..{segments.Count - 1}。");
        }

        var segment = segments[segmentIndex];
        if (segment.Points.Count == 0)
        {
            throw new InvalidOperationException($"视频路线分段 {segmentIndex} 不包含任何坐标点。");
        }

        var mapName = string.IsNullOrWhiteSpace(segment.Map) ? nameof(MapTypes.Teyvat) : segment.Map;
        var title = string.IsNullOrWhiteSpace(routeFile.Video.Title) ? routeFile.Video.Bvid : routeFile.Video.Title;
        var task = new PathingTask
        {
            FileName = $"{routeFile.Video.Bvid}_p{routeFile.Video.Page}_seg{segmentIndex}.json",
            Info = new PathingTaskInfo
            {
                Name = $"{title} [段{segmentIndex + 1}/{segments.Count}]",
                Description = $"由 B 站攻略视频 {routeFile.Video.Bvid} (P{routeFile.Video.Page}) 离线跟跑路线自动转换",
                Author = routeFile.Video.Author,
                Type = "collect",
                MapName = mapName,
                MapMatchMethod = ConfigService.Config?.PathingConditionConfig.MapMatchingMethod ?? "TemplateMatch"
            }
        };

        var points = segment.Points;
        VideoRouteFilePoint? lastKept = null;
        for (var i = 0; i < points.Count; i++)
        {
            var pt = points[i];
            var isFirst = i == 0;
            var isLast = i == points.Count - 1;
            var isStaySpot = pt.EndTime is { } end && (end - pt.Time) >= StaySpotThresholdSeconds;
            var distFromLast = lastKept == null ? double.MaxValue : Distance(lastKept.X, lastKept.Y, pt.X, pt.Y);
            var isGapBreak = !isFirst && (pt.Gap || distFromLast > gapSplitDistance);

            // 降采样：跳过距上一个保留点过近的非首末、非停留、非断点普通路径点
            if (!isFirst && !isLast && !isStaySpot && !isGapBreak && distFromLast < minPointSpacing)
            {
                continue;
            }

            string wpType;
            if ((isFirst && teleportFirst) || isGapBreak)
            {
                wpType = WaypointType.Teleport.Code;
            }
            else if (isStaySpot || isLast)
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
            lastKept = pt;
        }

        return task;
    }

    private static double Distance(double x1, double y1, double x2, double y2)
    {
        var dx = x1 - x2;
        var dy = y1 - y2;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
