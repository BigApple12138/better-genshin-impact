using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.SmartTask.Skills;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// 单个待解锁地图点位（七天神像或传送锚点）。
/// </summary>
/// <param name="Id">传送点唯一 ID（来自 tp.json）。</param>
/// <param name="Name">点位显示名称。</param>
/// <param name="Country">所属大区名。</param>
/// <param name="Type">点位类型（Goddess / TeleportWaypoint）。</param>
/// <param name="X">提瓦特世界 X 坐标。</param>
/// <param name="Y">提瓦特世界 Y 坐标。</param>
/// <param name="IsStatue">是否为七天神像。</param>
/// <param name="Z">提瓦特世界海拔 Z 坐标（来自 tp.json Position[1]，供识别地下/高空参考）。</param>
public sealed record MapUnlockTarget(
    string Id,
    string Name,
    string Country,
    string Type,
    double X,
    double Y,
    bool IsStatue,
    double Z = 0);

/// <summary>
/// 自动开图点位规划器与探索代理提示词构造器。
/// </summary>
public static class MapUnlockPlanner
{
    /// <summary>
    /// 支持选择的目标大区列表（UI 下拉绑定源）。
    /// </summary>
    public static IReadOnlyList<string> SupportedRegions { get; } = Array.AsReadOnly(new[]
    {
        "纳塔", "挪德卡莱", "枫丹", "须弥", "稻妻", "璃月", "蒙德", "至冬", "全部"
    });

    private static readonly string[] UndergroundAreaKeywords =
    [
        "地下", "洞窟", "地底", "下层", "水下", "暗道", "洞穴", "横裂", "石室",
        "之底", "遗迹·", "试炼遗迹", "漫水的古迹", "隐世修行之处"
    ];

    /// <summary>
    /// 判断指定点位是否明显位于地下洞窟、水下遗迹或深层地底（七天神像均位于地表，始终返回 false）。
    /// </summary>
    internal static bool IsLikelyUndergroundOrCave(GiTpPosition point)
    {
        if (string.Equals(point.Type, "Goddess", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (point.Position is { Length: >= 3 } && (double)point.Position[1] < -30.0)
        {
            return true;
        }

        if (point.Areas is { Length: > 0 })
        {
            foreach (var area in point.Areas)
            {
                if (string.IsNullOrWhiteSpace(area))
                {
                    continue;
                }

                foreach (var keyword in UndergroundAreaKeywords)
                {
                    if (area.Contains(keyword, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 过滤并规划待解锁目标顺序：默认先按最近邻链式串起全部七天神像解开黑雾，再串起普通传送锚点。
    /// </summary>
    public static List<MapUnlockTarget> BuildTargets(
        IEnumerable<GiTpPosition> allPoints,
        string? targetRegion,
        bool unlockStatuesFirst,
        bool includeWaypoints,
        ISet<string>? completedIds = null,
        double? startX = null,
        double? startY = null,
        bool skipUndergroundWaypoints = true)
    {
        ArgumentNullException.ThrowIfNull(allPoints);

        var regionFilter = string.IsNullOrWhiteSpace(targetRegion) ? "纳塔" : targetRegion.Trim();
        var matchAll = string.Equals(regionFilter, "全部", StringComparison.Ordinal);

        var statues = new List<MapUnlockTarget>();
        var waypoints = new List<MapUnlockTarget>();

        foreach (var p in allPoints)
        {
            if (p.Position is not { Length: >= 3 } || string.IsNullOrWhiteSpace(p.Id))
            {
                continue;
            }

            if (completedIds != null && completedIds.Contains(p.Id))
            {
                continue;
            }

            var isStatue = string.Equals(p.Type, "Goddess", StringComparison.OrdinalIgnoreCase);
            var isWaypoint = string.Equals(p.Type, "TeleportWaypoint", StringComparison.OrdinalIgnoreCase);
            if (!isStatue && !(includeWaypoints && isWaypoint))
            {
                continue;
            }

            if (skipUndergroundWaypoints && !isStatue && IsLikelyUndergroundOrCave(p))
            {
                continue;
            }

            if (!matchAll && !string.Equals(p.Country, regionFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var displayName = string.IsNullOrWhiteSpace(p.Name)
                ? (isStatue ? "七天神像" : "传送锚点")
                : p.Name;
            var item = new MapUnlockTarget(
                p.Id,
                displayName,
                p.Country ?? string.Empty,
                p.Type ?? string.Empty,
                p.X,
                p.Y,
                isStatue,
                (double)p.Position[1]);

            if (isStatue)
            {
                statues.Add(item);
            }
            else
            {
                waypoints.Add(item);
            }
        }

        var result = new List<MapUnlockTarget>(statues.Count + waypoints.Count);
        if (unlockStatuesFirst)
        {
            var orderedStatues = OrderByNearestNeighbor(statues, startX, startY);
            result.AddRange(orderedStatues);

            var nextX = orderedStatues.Count > 0 ? orderedStatues[^1].X : startX;
            var nextY = orderedStatues.Count > 0 ? orderedStatues[^1].Y : startY;
            result.AddRange(OrderByNearestNeighbor(waypoints, nextX, nextY));
        }
        else
        {
            var merged = new List<MapUnlockTarget>(statues.Count + waypoints.Count);
            merged.AddRange(statues);
            merged.AddRange(waypoints);
            result.AddRange(OrderByNearestNeighbor(merged, startX, startY));
        }

        return result;
    }

    /// <summary>
    /// 构造单点开图与顺路开箱的代理系统提示词。
    /// </summary>
    public static string BuildSystemPrompt(
        IEnumerable<ISmartSkill> skills,
        bool openChestsAlongWay,
        bool enableHumanTakeover)
    {
        ArgumentNullException.ThrowIfNull(skills);

        var sb = new StringBuilder();
        sb.AppendLine("你是 AgentGI 开图探索代理，负责前往指定坐标点亮七天神像或传送锚点，并按策略处理沿途宝箱与战斗。");
        sb.AppendLine("每次只能输出一个合法 JSON 对象，禁止输出任何 Markdown 代码块或多余文字：");
        sb.AppendLine("{\"tool\":\"工具名\",\"args\":{...},\"reason\":\"简短中文理由\"}");
        sb.AppendLine();
        sb.AppendLine("【核心执行流程】");
        if (openChestsAlongWay)
        {
            sb.AppendLine("1. 若观察提示「黑雾区无坐标」，请勿调用 walk_to_coordinate！直接结合 3D 画面中的神像红色光柱、神像轮廓与道路走向，用 move_character 转向直奔。正常可定位时优先用 walk_to_coordinate(seconds=6, sprint=true, stop_on_f=true, stop_on_enemy=true) 短步推进以兼顾发现路边宝箱与神瞳。");
        }
        else
        {
            sb.AppendLine("1. 若观察提示「黑雾区无坐标」，请勿调用 walk_to_coordinate！直接结合 3D 画面中的神像红色光柱、神像轮廓与道路走向，用 move_character 转向直奔。正常可定位时优先用 walk_to_coordinate(seconds=10, sprint=true, stop_on_f=true, stop_on_enemy=true) 朝目标坐标直线靠近。");
        }

        sb.AppendLine("2. 屏幕出现 F 交互提示时：若是「七天神像」「解锁传送锚点」「供奉」，立刻 interact 点亮；若触发解锁动画或黑屏转场，用 wait(wait_cutscene=true, seconds=15) 等待结束。");
        if (openChestsAlongWay)
        {
            sb.AppendLine("3. 【顺路开箱与神瞳】途中若看到发光宝箱（含精致/珍贵/华丽/奇馈），直接走近按 interact 开启，开箱后务必调用 wait(seconds=2) 让自动拾取吸完掉落物再离开；若宝箱带红圈锁住或遇到敌人拦截（enemy_nearby），先调用 auto_fight 清怪再开箱拾取；顺路见到神瞳也顺手靠近拾取。");
        }
        else
        {
            sb.AppendLine("3. 途中遇到敌人拦截时可调用 auto_fight 清怪或侧移绕开，专注快速抵达目标神像/锚点。");
        }

        sb.AppendLine("4. 遇到山崖、深水或建筑阻挡（terrain_blocked）时，用 move_character 左右绕路、跳跃或寻找坡道/楼梯；攀爬岩壁时严禁直接按 X 撒手坠落，应优先侧移或绕行坡道；连续尝试仍无法到达（例如明显位于地下洞穴入口未开或被主线屏障锁死），请果断调用 finish_task(status=\"failed\", summary=\"原因说明\") 跳过当前点位。");
        sb.AppendLine("5. 【严禁仅凭距离误判完成】绝不能仅因为平面距离 < 12m 就调用 finish_task(completed)！必须真正完成目标神像/锚点的 F 点亮交互，或在画面中亲眼看到已点亮蓝光的神像/锚点后才可 completed；若平面距离 < 15m 却完全看不到神像/锚点，说明目标位于地下洞穴或高空浮岛，必须立刻调用 finish_task(status=\"failed\", summary=\"疑似地下/高空点位，跳过\")。");
        if (enableHumanTakeover)
        {
            sb.AppendLine("6. 若目标明显需要复杂解谜或附身特殊龙魂机关，可调用 request_human_takeover(reason=\"中文说明\") 请求玩家协助。");
        }

        sb.AppendLine();
        sb.AppendLine("【可用技能工具】");
        foreach (var skill in skills)
        {
            sb.Append("- ").Append(skill.Name).Append("：").AppendLine(skill.Description);
        }

        sb.AppendLine("- update_plan：更新当前探索步骤笔记（参数：plan 文本）。");
        sb.AppendLine("- finish_task：结束当前点位并汇报（参数：status=completed/partial/failed，summary 中文总结）。");
        return sb.ToString();
    }

    public static bool ReorderRemainingTargetsByAnchor(
        List<MapUnlockTarget> targets,
        int startIndex,
        double anchorX,
        double anchorY,
        bool unlockStatuesFirst)
    {
        if (targets == null || startIndex < 0 || startIndex >= targets.Count - 1)
        {
            return false;
        }

        var beforeId = targets[startIndex].Id;
        var tail = targets.GetRange(startIndex, targets.Count - startIndex);
        tail.Sort((a, b) =>
        {
            if (unlockStatuesFirst && a.IsStatue != b.IsStatue)
            {
                return a.IsStatue ? -1 : 1;
            }

            var da = (a.X - anchorX) * (a.X - anchorX) + (a.Y - anchorY) * (a.Y - anchorY);
            var db = (b.X - anchorX) * (b.X - anchorX) + (b.Y - anchorY) * (b.Y - anchorY);
            return da.CompareTo(db);
        });
        for (var i = 0; i < tail.Count; i++)
        {
            targets[startIndex + i] = tail[i];
        }

        return !string.Equals(beforeId, targets[startIndex].Id, StringComparison.Ordinal);
    }

    private static List<MapUnlockTarget> OrderByNearestNeighbor(
        List<MapUnlockTarget> pool,
        double? startX,
        double? startY)
    {
        if (pool.Count <= 1)
        {
            return [.. pool];
        }

        var remaining = new List<MapUnlockTarget>(pool);
        var ordered = new List<MapUnlockTarget>(pool.Count);

        double curX;
        double curY;
        if (startX.HasValue && startY.HasValue)
        {
            curX = startX.Value;
            curY = startY.Value;
        }
        else
        {
            // 无起点时按提瓦特 X 最小（通常最靠近既有大区东侧入口，如须弥→纳塔边界）起步
            var first = remaining.OrderBy(t => t.X).ThenBy(t => t.Y).First();
            ordered.Add(first);
            remaining.Remove(first);
            curX = first.X;
            curY = first.Y;
        }

        while (remaining.Count > 0)
        {
            var bestIdx = 0;
            var bestDistSq = double.MaxValue;
            for (var i = 0; i < remaining.Count; i++)
            {
                var dx = remaining[i].X - curX;
                var dy = remaining[i].Y - curY;
                var distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIdx = i;
                }
            }

            var next = remaining[bestIdx];
            remaining.RemoveAt(bestIdx);
            ordered.Add(next);
            curX = next.X;
            curY = next.Y;
        }

        return ordered;
    }
}
