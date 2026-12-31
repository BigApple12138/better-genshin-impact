using System;
using System.Collections.Generic;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 一条来自社区/用户 AutoPathing JSON 的实测可通行路段（提瓦特世界坐标）。
/// </summary>
/// <param name="X1">起点世界 X 坐标。</param>
/// <param name="Y1">起点世界 Y 坐标。</param>
/// <param name="X2">终点世界 X 坐标。</param>
/// <param name="Y2">终点世界 Y 坐标。</param>
public readonly record struct RoadSegment(double X1, double Y1, double X2, double Y2);

/// <summary>
/// 从本地 AutoPathing 路线库构建提瓦特实测路网索引，为自动开图 A* 规划提供高置信可通行路段。
/// </summary>
public static class AutoPathingRoadIndex
{
    private const double MinSegmentMeters = 2.0;
    private const double MaxSegmentMeters = 120.0;

    private static readonly Lazy<IReadOnlyList<RoadSegment>> DefaultSegments = new(LoadDefaultSegments, isThreadSafe: true);

    /// <summary>
    /// 获取进程内缓存的默认提瓦特实测路段列表（扫描 User\AutoPathing 及 Repos\*\repo\pathing）。
    /// </summary>
    public static IReadOnlyList<RoadSegment> GetDefaultSegments() => DefaultSegments.Value;

    /// <summary>
    /// 从指定目录集合递归加载所有合法的提瓦特路段（忽略 teleport、swim、非 Teyvat 地图及异常文件）。
    /// </summary>
    internal static IReadOnlyList<RoadSegment> LoadFromDirectories(IEnumerable<string> directories)
    {
        ArgumentNullException.ThrowIfNull(directories);

        var result = new List<RoadSegment>(4096);
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in directories)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                SceneBaseMap.Logger?.LogDebug(ex, "自动开图路网：枚举目录失败 {Dir}", dir);
                continue;
            }

            foreach (var file in files)
            {
                if (!seenFiles.Add(file))
                {
                    continue;
                }

                LoadFileInto(file, result);
            }
        }

        return result;
    }

    /// <summary>
    /// 按世界坐标 AABB 包围盒快速筛选与目标区域相交的实测路段。
    /// </summary>
    public static List<RoadSegment> QueryInBounds(
        IReadOnlyList<RoadSegment> segments,
        double minX,
        double maxX,
        double minY,
        double maxY)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var matched = new List<RoadSegment>();
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            var segMinX = Math.Min(seg.X1, seg.X2);
            var segMaxX = Math.Max(seg.X1, seg.X2);
            if (segMaxX < minX || segMinX > maxX)
            {
                continue;
            }

            var segMinY = Math.Min(seg.Y1, seg.Y2);
            var segMaxY = Math.Max(seg.Y1, seg.Y2);
            if (segMaxY < minY || segMinY > maxY)
            {
                continue;
            }

            matched.Add(seg);
        }

        return matched;
    }

    private static IReadOnlyList<RoadSegment> LoadDefaultSegments()
    {
        var dirs = new List<string>
        {
            Global.Absolute(@"User\AutoPathing")
        };

        try
        {
            var reposRoot = Global.Absolute("Repos");
            if (Directory.Exists(reposRoot))
            {
                foreach (var repoDir in Directory.EnumerateDirectories(reposRoot))
                {
                    var pathingDir = Path.Combine(repoDir, "repo", "pathing");
                    if (Directory.Exists(pathingDir))
                    {
                        dirs.Add(pathingDir);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            SceneBaseMap.Logger?.LogDebug(ex, "自动开图路网：扫描 Repos 路线目录异常");
        }

        var segments = LoadFromDirectories(dirs);
        SceneBaseMap.Logger?.LogInformation("自动开图路网：已加载 {Count} 条提瓦特实测可通行路段", segments.Count);
        return segments;
    }

    private static void LoadFileInto(string filePath, List<RoadSegment> target)
    {
        try
        {
            var text = File.ReadAllText(filePath);
            var root = JObject.Parse(text);

            // 仅采纳提瓦特主世界或未显式标注地图名的路线
            var mapName = root["info"]?["map_name"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(mapName)
                && !string.Equals(mapName, "Teyvat", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (root["positions"] is not JArray positions || positions.Count < 2)
            {
                return;
            }

            double prevX = 0;
            double prevY = 0;
            var hasPrev = false;

            foreach (var token in positions)
            {
                if (token is not JObject wp)
                {
                    hasPrev = false;
                    continue;
                }

                if (!TryReadFiniteDouble(wp, "x", out var curX) || !TryReadFiniteDouble(wp, "y", out var curY))
                {
                    hasPrev = false;
                    continue;
                }

                var wpType = wp["type"]?.Value<string>();
                var moveMode = wp["move_mode"]?.Value<string>();
                var isTeleport = string.Equals(wpType, "teleport", StringComparison.OrdinalIgnoreCase);
                var isSwim = string.Equals(moveMode, "swim", StringComparison.OrdinalIgnoreCase);

                if (hasPrev && !isTeleport && !isSwim)
                {
                    var dx = curX - prevX;
                    var dy = curY - prevY;
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist >= MinSegmentMeters && dist <= MaxSegmentMeters)
                    {
                        target.Add(new RoadSegment(prevX, prevY, curX, curY));
                    }
                }

                prevX = curX;
                prevY = curY;
                hasPrev = true;
            }
        }
        catch (Exception)
        {
            // 跳过格式损坏或非路线结构的 JSON 文件，不影响整体路网构建
        }
    }

    private static bool TryReadFiniteDouble(JObject obj, string propertyName, out double value)
    {
        value = 0;
        var token = obj[propertyName];
        if (token == null || token.Type is JTokenType.Null or JTokenType.Undefined)
        {
            return false;
        }

        try
        {
            var v = token.Value<double>();
            if (!double.IsFinite(v))
            {
                return false;
            }

            value = v;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
