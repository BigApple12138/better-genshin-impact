using System;
using System.Collections.Generic;
using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 自动开图 A* 规划出的多段世界坐标路径结果。
/// </summary>
/// <param name="Waypoints">不含起点的有序中继与终点路点列表。</param>
/// <param name="DirectDistanceMeters">起点到终点的直线距离（米）。</param>
/// <param name="RouteLengthMeters">规划折线总长度（米）。</param>
/// <param name="HighwayPointCount">落在 AutoPathing 实测可通行路网上的路点数量。</param>
/// <param name="UsedTerrainCostmap">本次规划是否成功叠加了 Teyvat_0_256 地形代价图。</param>
public sealed record PlannedMapRoute(
    IReadOnlyList<Point2d> Waypoints,
    double DirectDistanceMeters,
    double RouteLengthMeters,
    int HighwayPointCount,
    bool UsedTerrainCostmap);

/// <summary>
/// 融合「AutoPathing 实测路网」与「Teyvat_0_256 底图地形代价栅格」的 8 邻域 A* 路径规划器。
/// 优先沿人类实测路线或官方大路/缓坡绕过绝壁与深水，避免开图时直线撞山卡死。
/// </summary>
public static class TeyvatRoadAStarPlanner
{
    /// <summary>
    /// Teyvat_0_256 底图原点像素 X（严格对齐 <see cref="TeyvatMap"/> 坐标系）。
    /// </summary>
    internal const double DefaultOriginPxX = 4096.0;

    /// <summary>
    /// Teyvat_0_256 底图原点像素 Y（严格对齐 <see cref="TeyvatMap"/> 坐标系）。
    /// </summary>
    internal const double DefaultOriginPxY = 3072.0;

    /// <summary>
    /// Teyvat_0_256 每个像素对应的提瓦特世界米数（1024 / 256 = 4.0）。
    /// </summary>
    internal const double MetersPerPixel = 4.0;

    private const double RoiPaddingMeters = 260.0;
    private const double MinDirectMetersForAStar = 35.0;
    private const double MaxDirectMetersForAStar = 2400.0;
    private const int MaxExpandedNodes = 250_000;
    private const double SimplifyEpsilonMeters = 12.0;
    private const double MinSpacingMeters = 22.0;
    private const float HighwayCoreCost = 0.35f;
    private const float HighwayShoulderCost = 0.70f;
    private const float PlainCost = 1.6f;
    private const float RoadCost = 0.85f;
    private const float WaterCost = 28f;
    private const float CliffCost = 30f;
    private const float CliffMarginCost = 8f;
    private const float OutOfBoundsCost = 1000f;
    private const float TurnPenalty = 0.05f;

    private static readonly int[] Dx = [1, -1, 0, 0, 1, 1, -1, -1];
    private static readonly int[] Dy = [0, 0, 1, -1, 1, -1, 1, -1];
    private static readonly float[] StepLen = [1f, 1f, 1f, 1f, 1.4142135f, 1.4142135f, 1.4142135f, 1.4142135f];

    private static readonly object MapLock = new();
    private static bool _mapLoadAttempted;
    private static Mat? _terrainGrayMap;

    private static double OriginPxX => (TeyvatMap.GameMapLeftCols + 1) * 256.0;
    private static double OriginPxY => (TeyvatMap.GameMapUpRows + 1) * 256.0;

    /// <summary>
    /// 将提瓦特世界坐标转换为 Teyvat_0_256 底图像素坐标。
    /// </summary>
    internal static Point2d WorldToPixel256(double worldX, double worldY)
        => WorldToPixel256(worldX, worldY, OriginPxX, OriginPxY);

    /// <summary>
    /// 将提瓦特世界坐标按指定原点转换为底图像素坐标（便于单元测试使用合成小图）。
    /// </summary>
    internal static Point2d WorldToPixel256(double worldX, double worldY, double originPxX, double originPxY)
        => new(originPxX - worldX / MetersPerPixel, originPxY - worldY / MetersPerPixel);

    /// <summary>
    /// 将 Teyvat_0_256 底图像素坐标转换为提瓦特世界坐标。
    /// </summary>
    internal static Point2d Pixel256ToWorld(double px, double py)
        => Pixel256ToWorld(px, py, OriginPxX, OriginPxY);

    /// <summary>
    /// 将底图像素坐标按指定原点转换为提瓦特世界坐标（便于单元测试使用合成小图）。
    /// </summary>
    internal static Point2d Pixel256ToWorld(double px, double py, double originPxX, double originPxY)
        => new((originPxX - px) * MetersPerPixel, (originPxY - py) * MetersPerPixel);

    /// <summary>
    /// 使用全局缓存的 Teyvat_0_256 底图与本地 AutoPathing 路网规划从起点到终点的避障路径。
    /// </summary>
    public static PlannedMapRoute PlanRoute(Point2d startWorld, Point2d targetWorld, double maxLegMeters = 100.0)
    {
        var direct = Distance(startWorld, targetWorld);
        if (!double.IsFinite(direct) || direct <= MinDirectMetersForAStar || direct > MaxDirectMetersForAStar)
        {
            return BuildDirectFallback(startWorld, targetWorld, direct, maxLegMeters, usedTerrain: false);
        }

        var originX = OriginPxX;
        var originY = OriginPxY;
        var segments = AutoPathingRoadIndex.GetDefaultSegments();

        var startPx = WorldToPixel256(startWorld.X, startWorld.Y, originX, originY);
        var targetPx = WorldToPixel256(targetWorld.X, targetWorld.Y, originX, originY);
        var padPx = (int)Math.Ceiling(RoiPaddingMeters / MetersPerPixel);

        var roiMinX = (int)Math.Floor(Math.Min(startPx.X, targetPx.X)) - padPx;
        var roiMinY = (int)Math.Floor(Math.Min(startPx.Y, targetPx.Y)) - padPx;
        var roiMaxX = (int)Math.Ceiling(Math.Max(startPx.X, targetPx.X)) + padPx;
        var roiMaxY = (int)Math.Ceiling(Math.Max(startPx.Y, targetPx.Y)) + padPx;

        using var roiClone = CloneTerrainRoi(roiMinX, roiMinY, roiMaxX - roiMinX + 1, roiMaxY - roiMinY + 1, out var actualOriginX, out var actualOriginY);
        if (roiClone != null)
        {
            return PlanOnCostmap(roiClone, startWorld, targetWorld, segments, maxLegMeters, actualOriginX, actualOriginY);
        }

        return PlanOnCostmap(null, startWorld, targetWorld, segments, maxLegMeters, originX, originY);
    }

    /// <summary>
    /// 在指定灰度地形图（可为 null）与实测路段集合上执行 A* 路径规划与后处理。
    /// </summary>
    internal static PlannedMapRoute PlanOnCostmap(
        Mat? terrainGray,
        Point2d startWorld,
        Point2d targetWorld,
        IReadOnlyList<RoadSegment> segments,
        double maxLegMeters = 100.0,
        double originPxX = DefaultOriginPxX,
        double originPxY = DefaultOriginPxY)
    {
        var direct = Distance(startWorld, targetWorld);
        if (!double.IsFinite(direct) || direct <= MinDirectMetersForAStar || direct > MaxDirectMetersForAStar)
        {
            return BuildDirectFallback(startWorld, targetWorld, direct, maxLegMeters, terrainGray != null && !terrainGray.Empty());
        }

        var useTerrain = terrainGray != null && !terrainGray.Empty();
        var startPx = WorldToPixel256(startWorld.X, startWorld.Y, originPxX, originPxY);
        var targetPx = WorldToPixel256(targetWorld.X, targetWorld.Y, originPxX, originPxY);
        var padPx = (int)Math.Ceiling(RoiPaddingMeters / MetersPerPixel);

        var minPxX = (int)Math.Floor(Math.Min(startPx.X, targetPx.X)) - padPx;
        var minPxY = (int)Math.Floor(Math.Min(startPx.Y, targetPx.Y)) - padPx;
        var maxPxX = (int)Math.Ceiling(Math.Max(startPx.X, targetPx.X)) + padPx;
        var maxPxY = (int)Math.Ceiling(Math.Max(startPx.Y, targetPx.Y)) + padPx;

        if (useTerrain)
        {
            minPxX = Math.Clamp(minPxX, 0, terrainGray!.Cols - 1);
            minPxY = Math.Clamp(minPxY, 0, terrainGray.Rows - 1);
            maxPxX = Math.Clamp(maxPxX, 0, terrainGray.Cols - 1);
            maxPxY = Math.Clamp(maxPxY, 0, terrainGray.Rows - 1);
        }

        var width = maxPxX - minPxX + 1;
        var height = maxPxY - minPxY + 1;
        if (width < 2 || height < 2 || (long)width * height > 2_000_000)
        {
            return BuildDirectFallback(startWorld, targetWorld, direct, maxLegMeters, useTerrain);
        }

        var sx = Math.Clamp((int)Math.Round(startPx.X) - minPxX, 0, width - 1);
        var sy = Math.Clamp((int)Math.Round(startPx.Y) - minPxY, 0, height - 1);
        var gx = Math.Clamp((int)Math.Round(targetPx.X) - minPxX, 0, width - 1);
        var gy = Math.Clamp((int)Math.Round(targetPx.Y) - minPxY, 0, height - 1);

        var totalCells = width * height;
        var cost = new float[totalCells];

        if (useTerrain)
        {
            using var subMat = new Mat(terrainGray!, new Rect(minPxX, minPxY, width, height));
            FillTerrainCosts(subMat, cost, width, height, sx, sy, gx, gy);
        }
        else
        {
            Array.Fill(cost, PlainCost);
        }

        // 将 ROI 内的实测 AutoPathing 路段栅格化为高速路掩码（肩部 4px / 主干 2px）
        var minWorldX = Math.Min(startWorld.X, targetWorld.X) - RoiPaddingMeters;
        var maxWorldX = Math.Max(startWorld.X, targetWorld.X) + RoiPaddingMeters;
        var minWorldY = Math.Min(startWorld.Y, targetWorld.Y) - RoiPaddingMeters;
        var maxWorldY = Math.Max(startWorld.Y, targetWorld.Y) + RoiPaddingMeters;
        var roiSegments = segments.Count > 0
            ? AutoPathingRoadIndex.QueryInBounds(segments, minWorldX, maxWorldX, minWorldY, maxWorldY)
            : [];

        using var highwayMask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(0));
        if (roiSegments.Count > 0)
        {
            foreach (var seg in roiSegments)
            {
                var p1 = WorldToPixel256(seg.X1, seg.Y1, originPxX, originPxY);
                var p2 = WorldToPixel256(seg.X2, seg.Y2, originPxX, originPxY);
                var pt1 = new Point((int)Math.Round(p1.X) - minPxX, (int)Math.Round(p1.Y) - minPxY);
                var pt2 = new Point((int)Math.Round(p2.X) - minPxX, (int)Math.Round(p2.Y) - minPxY);
                Cv2.Line(highwayMask, pt1, pt2, Scalar.All(1), 4, LineTypes.Link8);
            }

            foreach (var seg in roiSegments)
            {
                var p1 = WorldToPixel256(seg.X1, seg.Y1, originPxX, originPxY);
                var p2 = WorldToPixel256(seg.X2, seg.Y2, originPxX, originPxY);
                var pt1 = new Point((int)Math.Round(p1.X) - minPxX, (int)Math.Round(p1.Y) - minPxY);
                var pt2 = new Point((int)Math.Round(p2.X) - minPxX, (int)Math.Round(p2.Y) - minPxY);
                Cv2.Line(highwayMask, pt1, pt2, Scalar.All(2), 2, LineTypes.Link8);
            }

            var maskIdx = highwayMask.GetGenericIndexer<byte>();
            for (var y = 0; y < height; y++)
            {
                var rowOffset = y * width;
                for (var x = 0; x < width; x++)
                {
                    var m = maskIdx[y, x];
                    if (m == 2 && cost[rowOffset + x] > HighwayCoreCost)
                    {
                        cost[rowOffset + x] = HighwayCoreCost;
                    }
                    else if (m == 1 && cost[rowOffset + x] > HighwayShoulderCost)
                    {
                        cost[rowOffset + x] = HighwayShoulderCost;
                    }
                }
            }
        }

        // 8 邻域 A* 搜索
        var rawPathCells = RunAStar(cost, width, height, sx, sy, gx, gy);
        if (rawPathCells == null || rawPathCells.Count < 2)
        {
            return BuildDirectFallback(startWorld, targetWorld, direct, maxLegMeters, useTerrain);
        }

        var worldRaw = new List<Point2d>(rawPathCells.Count);
        for (var i = 0; i < rawPathCells.Count; i++)
        {
            var cell = rawPathCells[i];
            var cy = cell / width;
            var cx = cell - cy * width;
            worldRaw.Add(Pixel256ToWorld(cx + minPxX, cy + minPxY, originPxX, originPxY));
        }

        // 将首尾对齐到精确世界坐标
        worldRaw[0] = startWorld;
        worldRaw[^1] = targetWorld;

        var simplified = SimplifyRdp(worldRaw, SimplifyEpsilonMeters);
        var refined = SubdivideAndPrune(simplified, Math.Max(MinSpacingMeters + 5.0, maxLegMeters));

        // 统计落在实测路网掩码上的最终路点数（不含起点）
        var highwayPoints = 0;
        if (roiSegments.Count > 0)
        {
            var maskIdx = highwayMask.GetGenericIndexer<byte>();
            foreach (var wp in refined)
            {
                var p = WorldToPixel256(wp.X, wp.Y, originPxX, originPxY);
                var rx = (int)Math.Round(p.X) - minPxX;
                var ry = (int)Math.Round(p.Y) - minPxY;
                if (rx >= 0 && rx < width && ry >= 0 && ry < height && maskIdx[ry, rx] > 0)
                {
                    highwayPoints++;
                }
            }
        }

        var totalLength = ComputePolylineLength(startWorld, refined);
        return new PlannedMapRoute(refined, direct, totalLength, highwayPoints, useTerrain);
    }

    private static Mat? CloneTerrainRoi(
        int roiMinX,
        int roiMinY,
        int roiWidth,
        int roiHeight,
        out double actualOriginX,
        out double actualOriginY)
    {
        actualOriginX = OriginPxX;
        actualOriginY = OriginPxY;

        lock (MapLock)
        {
            if (!_mapLoadAttempted)
            {
                _mapLoadAttempted = true;
                var path = Global.Absolute(@"Assets\Map\Teyvat\Teyvat_0_256.png");
                if (File.Exists(path))
                {
                    try
                    {
                        var loaded = Cv2.ImRead(path, ImreadModes.Grayscale);
                        if (!loaded.Empty())
                        {
                            _terrainGrayMap = loaded;
                            SceneBaseMap.Logger?.LogInformation("自动开图地形图：已加载 {Path} ({W}x{H})", path, loaded.Cols, loaded.Rows);
                        }
                        else
                        {
                            loaded.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        SceneBaseMap.Logger?.LogWarning(ex, "自动开图地形图：读取底图失败 {Path}", path);
                    }
                }
                else
                {
                    SceneBaseMap.Logger?.LogWarning("自动开图地形图：未找到 {Path}，仅使用 AutoPathing 实测路网规划", path);
                }
            }

            if (_terrainGrayMap == null || _terrainGrayMap.Empty())
            {
                return null;
            }

            var x0 = Math.Clamp(roiMinX, 0, _terrainGrayMap.Cols - 1);
            var y0 = Math.Clamp(roiMinY, 0, _terrainGrayMap.Rows - 1);
            var x1 = Math.Clamp(roiMinX + roiWidth - 1, 0, _terrainGrayMap.Cols - 1);
            var y1 = Math.Clamp(roiMinY + roiHeight - 1, 0, _terrainGrayMap.Rows - 1);
            var w = x1 - x0 + 1;
            var h = y1 - y0 + 1;
            if (w < 2 || h < 2)
            {
                return null;
            }

            // ROI 子图的左上角对应原图 (x0, y0)，同步平移原点使世界↔像素换算完全一致
            actualOriginX = OriginPxX - x0;
            actualOriginY = OriginPxY - y0;
            using var view = new Mat(_terrainGrayMap, new Rect(x0, y0, w, h));
            return view.Clone();
        }
    }

    private static void FillTerrainCosts(Mat gray, float[] cost, int width, int height, int sx, int sy, int gx, int gy)
    {
        var idx = gray.GetGenericIndexer<byte>();
        var rawCliff = new bool[width * height];

        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * width;
            for (var x = 0; x < width; x++)
            {
                int v = idx[y, x];
                var grad = 0;
                if (x > 0 && x < width - 1)
                {
                    grad += Math.Abs(idx[y, x + 1] - idx[y, x - 1]);
                }

                if (y > 0 && y < height - 1)
                {
                    grad += Math.Abs(idx[y + 1, x] - idx[y - 1, x]);
                }

                float cellCost;
                if (v <= 5)
                {
                    // 图外黑边，起终点 2 格内放宽防止卡死
                    var nearEnd = (Math.Abs(x - sx) <= 2 && Math.Abs(y - sy) <= 2)
                                  || (Math.Abs(x - gx) <= 2 && Math.Abs(y - gy) <= 2);
                    cellCost = nearEnd ? 2f : OutOfBoundsCost;
                }
                else if (v <= 72 && grad <= 12)
                {
                    cellCost = WaterCost;
                }
                else if (grad >= 48 || (v < 92 && grad >= 24))
                {
                    cellCost = CliffCost;
                    rawCliff[rowOffset + x] = true;
                }
                else if (grad >= 24)
                {
                    cellCost = 6f + (grad - 24f) * 0.4f;
                }
                else if (v >= 142 && grad <= 14)
                {
                    cellCost = RoadCost;
                }
                else
                {
                    cellCost = PlainCost;
                }

                cost[rowOffset + x] = cellCost;
            }
        }

        // 对绝壁格做 1 格 8 邻域安全裕度膨胀，减少贴悬崖走的路径
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * width;
            for (var x = 0; x < width; x++)
            {
                if (!rawCliff[rowOffset + x])
                {
                    continue;
                }

                for (var dir = 0; dir < 8; dir++)
                {
                    var nx = x + Dx[dir];
                    var ny = y + Dy[dir];
                    if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                    {
                        continue;
                    }

                    var nIdx = ny * width + nx;
                    if (cost[nIdx] < CliffMarginCost)
                    {
                        cost[nIdx] = CliffMarginCost;
                    }
                }
            }
        }
    }

    private static List<int>? RunAStar(float[] cost, int width, int height, int sx, int sy, int gx, int gy)
    {
        var total = width * height;
        var startIdx = sy * width + sx;
        var goalIdx = gy * width + gx;
        if (startIdx == goalIdx)
        {
            return [startIdx];
        }

        var gScore = new float[total];
        Array.Fill(gScore, float.PositiveInfinity);
        var parent = new int[total];
        Array.Fill(parent, -1);
        var parentDir = new sbyte[total];
        Array.Fill(parentDir, (sbyte)-1);
        var closed = new bool[total];

        var open = new PriorityQueue<int, float>(Math.Min(total, 8192));
        gScore[startIdx] = 0f;
        open.Enqueue(startIdx, Heuristic(sx, sy, gx, gy));

        var expanded = 0;
        while (open.Count > 0 && expanded < MaxExpandedNodes)
        {
            var current = open.Dequeue();
            if (closed[current])
            {
                continue;
            }

            if (current == goalIdx)
            {
                var path = new List<int>();
                for (var cur = goalIdx; cur != -1; cur = parent[cur])
                {
                    path.Add(cur);
                }

                path.Reverse();
                return path;
            }

            closed[current] = true;
            expanded++;

            var cy = current / width;
            var cx = current - cy * width;
            var curG = gScore[current];
            var curDir = parentDir[current];

            for (var dir = 0; dir < 8; dir++)
            {
                var nx = cx + Dx[dir];
                var ny = cy + Dy[dir];
                if (nx < 0 || nx >= width || ny < 0 || ny >= height)
                {
                    continue;
                }

                var next = ny * width + nx;
                if (closed[next])
                {
                    continue;
                }

                var stepCost = StepLen[dir] * cost[next];
                if (curDir >= 0 && curDir != dir)
                {
                    stepCost += TurnPenalty;
                }

                var tentativeG = curG + stepCost;
                if (tentativeG < gScore[next])
                {
                    gScore[next] = tentativeG;
                    parent[next] = current;
                    parentDir[next] = (sbyte)dir;
                    open.Enqueue(next, tentativeG + Heuristic(nx, ny, gx, gy));
                }
            }
        }

        return null;
    }

    private static float Heuristic(int x, int y, int gx, int gy)
    {
        var dx = Math.Abs(gx - x);
        var dy = Math.Abs(gy - y);
        var diag = Math.Min(dx, dy);
        var straight = Math.Max(dx, dy) - diag;
        // 乘以最低格代价 0.35f，保证启发函数可采纳
        return (straight + 1.4142135f * diag) * HighwayCoreCost;
    }

    private static PlannedMapRoute BuildDirectFallback(
        Point2d startWorld,
        Point2d targetWorld,
        double directMeters,
        double maxLegMeters,
        bool usedTerrain)
    {
        var waypoints = SubdivideAndPrune([startWorld, targetWorld], Math.Max(MinSpacingMeters + 5.0, maxLegMeters));
        return new PlannedMapRoute(waypoints, directMeters, directMeters, 0, usedTerrain);
    }

    private static List<Point2d> SimplifyRdp(List<Point2d> points, double epsilon)
    {
        if (points.Count <= 2)
        {
            return [.. points];
        }

        var keep = new bool[points.Count];
        keep[0] = true;
        keep[^1] = true;
        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, points.Count - 1));

        while (stack.Count > 0)
        {
            var (start, end) = stack.Pop();
            if (end - start <= 1)
            {
                continue;
            }

            var maxDist = -1.0;
            var maxIdx = start;
            var a = points[start];
            var b = points[end];
            for (var i = start + 1; i < end; i++)
            {
                var d = PerpendicularDistance(points[i], a, b);
                if (d > maxDist)
                {
                    maxDist = d;
                    maxIdx = i;
                }
            }

            if (maxDist > epsilon)
            {
                keep[maxIdx] = true;
                stack.Push((start, maxIdx));
                stack.Push((maxIdx, end));
            }
        }

        var result = new List<Point2d>();
        for (var i = 0; i < points.Count; i++)
        {
            if (keep[i])
            {
                result.Add(points[i]);
            }
        }

        return result;
    }

    private static List<Point2d> SubdivideAndPrune(IReadOnlyList<Point2d> simplified, double maxLegMeters)
    {
        if (simplified.Count == 0)
        {
            return [];
        }

        if (simplified.Count == 1)
        {
            return [simplified[0]];
        }

        var start = simplified[0];
        var target = simplified[^1];
        var result = new List<Point2d>();
        var lastKept = start;

        for (var i = 1; i < simplified.Count; i++)
        {
            var cur = simplified[i];
            var dx = cur.X - lastKept.X;
            var dy = cur.Y - lastKept.Y;
            var segLen = Math.Sqrt(dx * dx + dy * dy);

            if (segLen > maxLegMeters)
            {
                var steps = (int)Math.Ceiling(segLen / maxLegMeters);
                for (var s = 1; s < steps; s++)
                {
                    var t = s / (double)steps;
                    var mid = new Point2d(lastKept.X + dx * t, lastKept.Y + dy * t);
                    result.Add(mid);
                }
                result.Add(cur);
                lastKept = cur;
            }
            else if (i == simplified.Count - 1 || segLen >= MinSpacingMeters)
            {
                result.Add(cur);
                lastKept = cur;
            }
        }

        if (result.Count == 0)
        {
            result.Add(target);
        }
        else if (Distance(result[^1], target) > 0.5)
        {
            result.Add(target);
        }

        // 显式剔除终点前距目标过近（< 22m）的碎步中继点，避免尾部无效短跳
        while (result.Count >= 2 && Distance(result[^2], target) < MinSpacingMeters)
        {
            result.RemoveAt(result.Count - 2);
        }

        // 若首个输出点与起点重合，移除冗余
        if (result.Count >= 2 && Distance(result[0], start) < 1.0)
        {
            result.RemoveAt(0);
        }

        return result;
    }

    private static double PerpendicularDistance(Point2d p, Point2d a, Point2d b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6)
        {
            return Distance(p, a);
        }

        var cross = Math.Abs((p.X - a.X) * dy - (p.Y - a.Y) * dx);
        return cross / Math.Sqrt(lenSq);
    }

    private static double ComputePolylineLength(Point2d start, IReadOnlyList<Point2d> waypoints)
    {
        var total = 0.0;
        var prev = start;
        for (var i = 0; i < waypoints.Count; i++)
        {
            total += Distance(prev, waypoints[i]);
            prev = waypoints[i];
        }

        return total;
    }

    private static double Distance(Point2d a, Point2d b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
