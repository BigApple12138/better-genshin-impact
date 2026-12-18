using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// walk_toward_objective：实时闭环识别蓝色追踪标记并调整视角向前行走，定时读取追踪距离判断是否到达。
/// 视角调整与前进逻辑移植自旧自动追踪任务（AutoTrackTask）的标记跟随思路，但改用运行环境超时与延时。
/// </summary>
public sealed class WalkTowardObjectiveSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短行走秒数。
    /// </summary>
    private const int MinSeconds = 1;

    /// <summary>
    /// 允许的最长行走秒数。
    /// </summary>
    private const int MaxSeconds = 15;

    /// <summary>
    /// 未提供 seconds 参数时的默认行走秒数。
    /// </summary>
    private const int DefaultSeconds = 8;

    /// <summary>
    /// 每轮截屏与转向后等待画面刷新的延时（毫秒）。
    /// </summary>
    private const int LoopDelayMs = 120;

    /// <summary>
    /// 未找到蓝色追踪标记的累计次数上限，达到后判定标记丢失。
    /// </summary>
    private const int LostMarkerThreshold = 3;

    /// <summary>
    /// 两次读取追踪距离之间的间隔（毫秒）。
    /// </summary>
    private const int DistanceCheckIntervalMs = 500;

    /// <summary>
    /// 判定到达目标的追踪距离阈值（米）。
    /// </summary>
    private const double ArriveDistanceMeters = 5.0;

    /// <summary>
    /// 按 V 重新开启任务追踪后等待标记出现的延时（毫秒）。
    /// </summary>
    private const int NavigationWaitMs = 1500;

    /// <summary>
    /// 判定“趋于对齐”的转动量绝对值上限：小于该值才按住 W 前进。
    /// </summary>
    private const int AlignedMoveThreshold = 50;

    /// <summary>
    /// 偏差较小时的最小转动量（与旧自动追踪一致，避免微调无响应）。
    /// </summary>
    private const int MinMoveStep = 10;

    /// <inheritdoc />
    public string Name => "walk_toward_objective";

    /// <inheritdoc />
    public string Description => "朝当前追踪标记调整视角并向前行走；参数 seconds 为持续时间（1~15，默认 8）。结果码：arrived / progressed / lost_marker / timeout。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        JObject args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        // seconds 由代码截断到 1~15，避免模型传入过大数值
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        var tracker = new TrackerReader();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 看不到蓝色追踪标记时先按 V 重新开启任务追踪
            if (!HasBlueTrackPoint(runtime))
            {
                InputHub.Foreground.SimulateAction(GIActions.QuestNavigation);
                await runtime.Delay(NavigationWaitMs, ct);
            }

            var stopwatch = Stopwatch.StartNew();
            var totalMs = seconds * 1000;
            var wDown = false;
            var lostCount = 0;
            double? initialDistance = null;
            double? lastDistance = null;
            var nextDistanceCheckMs = 0d;

            try
            {
                // 2. 限时闭环：截屏找标记 → 调整视角 → 趋于对齐时按住 W 前进
                while (stopwatch.Elapsed.TotalMilliseconds < totalMs)
                {
                    ct.ThrowIfCancellationRequested();
                    using var ra = runtime.CaptureToRectArea();
                    var centerX = FindBlueTrackPointCenterX(ra);

                    if (centerX == null)
                    {
                        // 标记不存在累计达到上限即判定丢失，停止前进
                        lostCount++;
                        if (wDown)
                        {
                            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
                            wDown = false;
                        }

                        if (lostCount >= LostMarkerThreshold)
                        {
                            return new SmartToolResult(false, "lost_marker", $"累计 {lostCount} 次未找到蓝色追踪标记，停止前进");
                        }
                    }
                    else
                    {
                        // 按标记与画面中心的水平偏差调整视角，趋于对齐时按住 W 前进
                        var (moveX, aligned) = ComputeSteering(centerX.Value, ra.Width);
                        if (moveX != 0)
                        {
                            InputHub.Foreground.Mouse.MoveMouseBy(moveX, 0);
                        }

                        if (aligned && !wDown)
                        {
                            InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                            wDown = true;
                        }
                        else if (!aligned && wDown)
                        {
                            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
                            wDown = false;
                        }
                    }

                    // 3. 每 500ms 读取一次追踪距离：≤5m 判定到达，并记录初始/最终距离用于判断是否有推进
                    var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
                    if (elapsedMs >= nextDistanceCheckMs)
                    {
                        nextDistanceCheckMs = elapsedMs + DistanceCheckIntervalMs;
                        var observation = tracker.Read(ra);
                        if (observation?.DistanceMeters is { } distance)
                        {
                            lastDistance = distance;
                            initialDistance ??= distance;
                            if (distance <= ArriveDistanceMeters)
                            {
                                return new SmartToolResult(true, "arrived", $"已到达目标附近（追踪距离 {distance:0.#}m）");
                            }
                        }
                    }

                    await runtime.Delay(LoopDelayMs, ct);
                }
            }
            finally
            {
                // 无论正常返回、超时、异常还是取消都必须松开前进键，避免卡键
                InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            }

            // 4. 限时结束：最终距离小于初始距离视为有推进，否则判定超时
            if (initialDistance is { } start && lastDistance is { } end && end < start)
            {
                return new SmartToolResult(true, "progressed", $"未到达目标，但距离由 {start:0.#}m 缩短到 {end:0.#}m");
            }

            return new SmartToolResult(false, "timeout", $"在 {seconds} 秒内未到达追踪目标");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：walk_toward_objective 执行失败");
            return new SmartToolResult(false, "exception", $"行走异常：{e.Message}");
        }
    }

    /// <summary>
    /// 根据蓝色追踪标记中心与画面中心的水平偏差计算鼠标转动量与是否趋于对齐。
    /// </summary>
    /// <param name="markerCenterX">追踪标记中心横坐标。</param>
    /// <param name="frameWidth">截图宽度。</param>
    /// <returns>鼠标水平移动量（像素）与是否已趋于对齐（趋于对齐时才按住前进键）。</returns>
    public static (int MoveX, bool Aligned) ComputeSteering(double markerCenterX, int frameWidth)
    {
        var dx = markerCenterX - frameWidth / 2.0;
        var moveX = (int)(dx / 8.0);

        // 与旧自动追踪一致：偏差较小时仍给最小转动量，避免微调无响应
        moveX = moveX switch
        {
            > 0 and < MinMoveStep => MinMoveStep,
            < 0 and > -MinMoveStep => -MinMoveStep,
            _ => moveX
        };

        return (moveX, Math.Abs(moveX) < AlignedMoveThreshold);
    }

    /// <summary>
    /// 当前截图是否能看到蓝色追踪标记。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <returns>可见返回 true。</returns>
    private static bool HasBlueTrackPoint(GameRuntime runtime)
    {
        using var ra = runtime.CaptureToRectArea();
        return FindBlueTrackPointCenterX(ra) != null;
    }

    /// <summary>
    /// 在当前截图中查找蓝色追踪标记并返回其中心横坐标。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>标记中心横坐标；未找到时返回 null。</returns>
    private static double? FindBlueTrackPointCenterX(ImageRegion ra)
    {
        using var markerRa = ra.Find(ElementRecognition.Get("BlueTrackPoint", ra));
        return markerRa.IsExist() ? markerRa.X + markerRa.Width / 2.0 : null;
    }
}
