using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// walk_toward_objective：实时闭环识别紫色追踪标记并调整视角向前行走，定时读取追踪距离与对话界面判断是否到达；
/// 支持按需冲刺（sprint）与近距离见 F 提示提前停止（stop_on_f），避免远距离路过薄荷/晶蝶/掉落物时误停；
/// 丢标记时先旋转视角扫视一圈，距离停滞时尝试跳跃脱困。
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
    /// 未找到紫色追踪标记的累计次数上限（约 600ms），降低冲刺/跳跃/受击瞬间的误判。
    /// </summary>
    private const int LostMarkerThreshold = 5;

    /// <summary>
    /// 丢标记时水平扫视一圈的分段步数与单步鼠标水平移动量。
    /// </summary>
    private const int ScanSweepSteps = 8;
    private const int ScanSweepMoveX = 360;

    /// <summary>
    /// 两次读取追踪距离之间的间隔（毫秒）。
    /// </summary>
    private const int DistanceCheckIntervalMs = 500;

    /// <summary>
    /// 判定到达目标的追踪距离阈值（米）。
    /// </summary>
    private const double ArriveDistanceMeters = 5.0;

    /// <summary>
    /// 启用 stop_on_f 时，允许因 F 提示提前停下的最大追踪距离（米）；超过该距离视为路边薄荷/晶蝶并忽略。
    /// </summary>
    private const double StopOnFMaxDistanceMeters = 15.0;

    /// <summary>
    /// 行走中判定距离停滞触发跳跃脱困的间隔（毫秒）。
    /// </summary>
    private const double JumpUnstuckIntervalMs = 2200;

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
    public string Description => "朝当前追踪标记调整视角并向前行走，进入对话或距离 ≤5m 提前结束，丢标记时会环视寻找；参数 seconds（1~15，默认 8）、sprint（可选布尔，是否冲刺，默认 false）、stop_on_f（可选布尔，仅对话/交互类近距离 ≤15m 见 F 停止，默认 false）。结果码：arrived / progressed / lost_marker / timeout。";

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
        var sprint = SmartArgumentReader.Bool(args, "sprint", false);
        var stopOnF = SmartArgumentReader.Bool(args, "stop_on_f", false);
        var tracker = new TrackerReader();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 看不到紫色追踪标记时先按 V 重新开启任务追踪
            if (!HasBlueTrackPoint(runtime))
            {
                InputHub.Foreground.SimulateAction(GIActions.QuestNavigation);
                await runtime.Delay(NavigationWaitMs, ct);
            }

            var stopwatch = Stopwatch.StartNew();
            var totalMs = seconds * 1000;
            var wDown = false;
            var shiftDown = false;
            var lostCount = 0;
            var scannedForMarker = false;
            double? initialDistance = null;
            double? lastDistance = null;
            double? lastProgressDistance = null;
            var lastProgressMs = 0d;
            var lastJumpMs = 0d;
            var unstuckAttempts = 0;
            var nextDistanceCheckMs = 0d;

            try
            {
                // 2. 限时闭环：先检对话/距离/可选 F 提示 → 找标记 → 调整视角 → 趋于对齐时按住 W（与可选 Shift）前进
                while (stopwatch.Elapsed.TotalMilliseconds < totalMs)
                {
                    ct.ThrowIfCancellationRequested();
                    using var ra = runtime.CaptureToRectArea();

                    // 2.1 已进入对话界面：无条件立即停止前进
                    if (Bv.IsInTalkUi(ra))
                    {
                        return new SmartToolResult(true, "arrived", "行走过程中已进入对话界面，停止前进");
                    }

                    // 2.2 每 500ms（含首帧 0ms）读取一次追踪距离：≤5m 判定到达，并检测距离停滞尝试跳跃脱困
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

                            if (lastProgressDistance == null || distance < lastProgressDistance.Value - 1.0)
                            {
                                lastProgressDistance = distance;
                                lastProgressMs = elapsedMs;
                                unstuckAttempts = 0;
                            }
                            else if (wDown && elapsedMs - lastProgressMs >= JumpUnstuckIntervalMs
                                     && elapsedMs - lastJumpMs >= JumpUnstuckIntervalMs)
                            {
                                // 距离长时间未缩短：交替跳跃与左右侧移绕障，避免被路上怪物或地形顶住后原地干跳
                                unstuckAttempts++;
                                lastJumpMs = elapsedMs;
                                if (unstuckAttempts % 2 == 1)
                                {
                                    InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_SPACE);
                                }
                                else
                                {
                                    var strafeKey = (unstuckAttempts / 2) % 2 == 1 ? User32.VK.VK_D : User32.VK.VK_A;
                                    InputHub.Foreground.Keyboard.KeyDown(strafeKey);
                                    try
                                    {
                                        await runtime.Delay(450, ct).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        InputHub.Foreground.Keyboard.KeyUp(strafeKey);
                                    }
                                }
                            }
                        }
                    }

                    // 2.3 仅在显式启用 stop_on_f 且距离 ≤15m（或距离未知）时才因 F 提示提前停止，
                    //     避免在 40~90m 外路过薄荷、晶蝶或掉落物时 1 秒内误停
                    if (ShouldStopOnF(stopOnF, lastDistance) && Bv.FindF(ra))
                    {
                        return new SmartToolResult(true, "arrived", "目标附近已检测到 F 交互提示，停止前进");
                    }

                    var centerX = FindBlueTrackPointCenterX(ra);

                    if (centerX == null)
                    {
                        // 标记不存在：先松开前进/冲刺键，达到阈值时先水平扫视一圈寻找背后目标，仍找不到再判丢失
                        lostCount++;
                        ReleaseMovementKeys(ref wDown, ref shiftDown);

                        if (lostCount >= LostMarkerThreshold)
                        {
                            if (!scannedForMarker)
                            {
                                scannedForMarker = true;
                                var sweep = await SweepForMarkerAsync(runtime, stopOnF, lastDistance, ct).ConfigureAwait(false);
                                if (sweep == SweepResult.Arrived)
                                {
                                    return new SmartToolResult(true, "arrived", "环视寻找目标时已进入对话界面或检测到目标附近 F 交互提示，停止前进");
                                }
                                if (sweep == SweepResult.MarkerFound)
                                {
                                    lostCount = 0;
                                    continue;
                                }
                            }

                            return new SmartToolResult(false, "lost_marker", $"累计 {lostCount} 次且环视一周后仍未找到紫色追踪标记，停止前进");
                        }
                    }
                    else
                    {
                        lostCount = 0;
                        // 按标记与画面中心的水平偏差调整视角，趋于对齐时按住 W（与可选 Shift 冲刺）前进
                        var (moveX, aligned) = ComputeSteering(centerX.Value, ra.Width);
                        if (moveX != 0)
                        {
                            InputHub.Foreground.Mouse.MoveMouseBy(moveX, 0);
                        }

                        if (aligned)
                        {
                            if (!wDown)
                            {
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                                wDown = true;
                            }
                            if (sprint && !shiftDown)
                            {
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_LSHIFT);
                                shiftDown = true;
                            }
                        }
                        else
                        {
                            ReleaseMovementKeys(ref wDown, ref shiftDown);
                        }
                    }

                    await runtime.Delay(LoopDelayMs, ct);
                }
            }
            finally
            {
                // 无论正常返回、超时、异常还是取消都必须松开已使用的前进与冲刺键，避免卡键或发送多余抬起事件
                if (shiftDown || sprint)
                {
                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                }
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
    /// 判断当前条件下是否允许因为检测到 F 交互提示而提前停止行走。
    /// </summary>
    /// <param name="stopOnF">是否启用见 F 停止。</param>
    /// <param name="lastDistanceMeters">最近读取到的追踪距离（米）。</param>
    /// <returns>允许提前停止返回 true。</returns>
    public static bool ShouldStopOnF(bool stopOnF, double? lastDistanceMeters)
    {
        return stopOnF && (lastDistanceMeters == null || lastDistanceMeters.Value <= StopOnFMaxDistanceMeters);
    }

    /// <summary>
    /// 根据追踪标记中心与画面中心的水平偏差计算鼠标转动量与是否趋于对齐。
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
    /// 统一释放前进键与冲刺键并同步本地状态标志。
    /// </summary>
    /// <param name="wDown">W 键按下标志。</param>
    /// <param name="shiftDown">左 Shift 键按下标志。</param>
    private static void ReleaseMovementKeys(ref bool wDown, ref bool shiftDown)
    {
        if (shiftDown)
        {
            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
            shiftDown = false;
        }
        if (wDown)
        {
            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            wDown = false;
        }
    }

    /// <summary>
    /// 当前截图是否能看到紫色追踪标记。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <returns>可见返回 true。</returns>
    private static bool HasBlueTrackPoint(GameRuntime runtime)
    {
        using var ra = runtime.CaptureToRectArea();
        return FindBlueTrackPointCenterX(ra) != null;
    }

    /// <summary>
    /// 在当前截图中查找紫色追踪目标标记并返回其中心横坐标。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>标记中心横坐标；未找到时返回 null。</returns>
    private static double? FindBlueTrackPointCenterX(ImageRegion ra)
    {
        return QuestMarkerDetector.FindPixelCenter(ra)?.X;
    }

    /// <summary>
    /// 丢失追踪标记时水平旋转视角扫视一周，寻找视野外（如角色背后）的紫色追踪标记、对话界面或近距离 F 提示。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="stopOnF">是否允许因 F 提示提前结束。</param>
    /// <param name="lastDistance">最近读取到的追踪距离（米）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>环视结果：命中对话或近距离 F 提示返回 Arrived，重新找到标记返回 MarkerFound，否则返回 NotFound。</returns>
    private static async Task<SweepResult> SweepForMarkerAsync(
        GameRuntime runtime,
        bool stopOnF,
        double? lastDistance,
        CancellationToken ct)
    {
        for (var i = 0; i < ScanSweepSteps; i++)
        {
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.Mouse.MoveMouseBy(ScanSweepMoveX, 0);
            await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
            using var scanRa = runtime.CaptureToRectArea();
            if (Bv.IsInTalkUi(scanRa) || (ShouldStopOnF(stopOnF, lastDistance) && Bv.FindF(scanRa)))
            {
                return SweepResult.Arrived;
            }
            if (FindBlueTrackPointCenterX(scanRa) != null)
            {
                return SweepResult.MarkerFound;
            }
        }

        return SweepResult.NotFound;
    }

    /// <summary>
    /// 环视寻找追踪目标的结果。
    /// </summary>
    private enum SweepResult
    {
        NotFound,
        MarkerFound,
        Arrived
    }
}
